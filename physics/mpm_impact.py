#!/usr/bin/env python3
"""Offline 3D MLS-MPM impact solver for granular ground.

This is the first physics-first prototype for the KSP terrain project. The
solver is deliberately independent from KSP: it runs offline on Taichi and
writes particle state, crater measurements and validation metadata.

Model:
  * 3D MLS-MPM with quadratic B-splines (27 grid nodes per particle).
  * Hencky elasticity plus an associated/non-associated Drucker-Prager return
    mapping in principal strain space (cohesion, friction, dilation).
  * Rigid impactor coupled through grid-node velocity constraints. Ellipsoid
    and box shapes are supported; mass and shape are independent inputs.
  * Gravity, free surface, slip walls and a slip floor.

This is an engineering baseline, not yet a calibrated regolith model. Material
parameters and contact friction need calibration against experiments and a
convergence study before the KSP runtime uses any result.
"""

import argparse
import json
import math
import sys
import time
from dataclasses import asdict, dataclass, field
from pathlib import Path

import numpy as np
import taichi as ti


F32 = ti.f32


@dataclass
class MaterialConfig:
    density: float = 1600.0
    young_modulus: float = 2.0e7
    poisson_ratio: float = 0.3
    friction_angle_deg: float = 32.0
    dilation_angle_deg: float = 5.0
    cohesion: float = 2000.0
    dp_type: str = "Circumscribed"
    # Linear pressure stiffening of the bulk response:
    #   K_eff = K0 * (1 + beta * max(compressive_log_strain, 0)).
    # This is a first pressure-dependent regularization for high-speed
    # compaction and needs calibration against data.
    bulk_stiffening: float = 0.0
    max_log_strain: float = 2.0


@dataclass
class ImpactorConfig:
    shape: str = "ellipsoid"  # ellipsoid | box
    extents: list[float] = field(default_factory=lambda: [0.20, 0.20, 0.20])
    mass: float = 500.0
    speed: float = 100.0
    angle_deg: float = 0.0  # angle from surface normal (vertical)
    azimuth_deg: float = 0.0
    orientation_deg: list[float] = field(default_factory=lambda: [0.0, 0.0, 0.0])
    spin_rad_s: list[float] = field(default_factory=lambda: [0.0, 0.0, 0.0])


@dataclass
class SimConfig:
    name: str = "debug"
    dx: float = 0.05
    domain_x: float = 1.6
    domain_z: float = 1.6
    ground_height: float = 0.5
    headroom: float = 0.5
    particles_per_cell: int = 1
    floor_cells: int = 2
    wall_cells: int = 2
    cfl: float = 0.10
    settle_time: float = 0.002
    impact_time: float = 0.010
    settle_damping: float = 1.0
    gravity: float = 9.81
    dt_impact: float = 0.0
    dt_settle: float = 0.0
    output_every: int = 100
    seed: int = 1234
    material: MaterialConfig = field(default_factory=MaterialConfig)
    impactor: ImpactorConfig = field(default_factory=ImpactorConfig)


# ---------------------------------------------------------------------------
# Taichi fields. They are allocated in setup_simulation() after ti.init().
# ---------------------------------------------------------------------------

x = None
v = None
C = None
F = None
active = None

grid_v = None
grid_m = None

rigid_pos = None
rigid_rot = None
rigid_vel = None
rigid_omega = None
rigid_extents = None
rigid_shape = None
rigid_mass = None
rigid_inv_inertia_body = None
# Accumulators for the simultaneous rigid-contact solve. Layout:
# 0 Mc; 1-3 P; 4-6 L; 7-9 sum(m*r); 10-12 C diagonal; 13-15 C off-diagonal.
contact_acc = None

# Constants captured by compiled kernels.
NX = 0
NY = 0
NZ = 0
DX = 0.0
INV_DX = 0.0
P_VOL = 0.0
P_MASS = 0.0
GRAVITY = 0.0
FLOOR_CELLS = 2
WALL_CELLS = 2
DOMAIN_X = 0.0
DOMAIN_Y = 0.0
DOMAIN_Z = 0.0

MU = 0.0
LAM = 0.0
TRACE_MODULUS = 0.0
ALPHA = 0.0
BETA = 0.0
TAU_C = 0.0
TRACE_APEX = 0.0
BULK_STIFFENING = 0.0
MAX_LOG_STRAIN = 2.0




# ---------------------------------------------------------------------------
# Numeric helpers
# ---------------------------------------------------------------------------


@ti.func
def cross3(a, b):
    return ti.Vector([
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    ])


@ti.func
def dot3(a, b):
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]


@ti.func
def skew3(w):
    return ti.Matrix([
        [0.0, -w[2], w[1]],
        [w[2], 0.0, -w[0]],
        [-w[1], w[0], 0.0],
    ])


@ti.func
def inside_rigid(node_pos):
    rel = node_pos - rigid_pos[None]
    local = rigid_rot[None].transpose() @ rel
    shape_id = rigid_shape[None]
    inside = 0
    if shape_id == 0:
        ex = rigid_extents[None]
        q0 = local[0] / ex[0]
        q1 = local[1] / ex[1]
        q2 = local[2] / ex[2]
        if q0 * q0 + q1 * q1 + q2 * q2 <= 1.0:
            inside = 1
    else:
        if ti.abs(local[0]) <= rigid_extents[None][0] and \
           ti.abs(local[1]) <= rigid_extents[None][1] and \
           ti.abs(local[2]) <= rigid_extents[None][2]:
            inside = 1
    return inside


# ---------------------------------------------------------------------------
# Kernels
# ---------------------------------------------------------------------------


@ti.kernel
def clear_grid_kernel():
    for I in ti.grouped(grid_m):
        grid_v[I] = ti.Vector.zero(F32, 3)
        grid_m[I] = 0.0


@ti.kernel
def p2g_kernel(dt: ti.f32):
    for p in x:
        if active[p] == 0:
            continue

        # Elastic update and Drucker-Prager return mapping.
        Fp = (ti.Matrix.identity(F32, 3) + dt * C[p]) @ F[p]
        U, S, V = ti.svd(Fp)
        l0 = ti.log(ti.max(S[0, 0], 1e-6))
        l1 = ti.log(ti.max(S[1, 1], 1e-6))
        l2 = ti.log(ti.max(S[2, 2], 1e-6))
        tr = l0 + l1 + l2
        d0 = l0 - tr / 3.0
        d1 = l1 - tr / 3.0
        d2 = l2 - tr / 3.0
        devnorm = ti.sqrt(d0 * d0 + d1 * d1 + d2 * d2)

        compression = ti.max(-tr, 0.0)
        stiff = 1.0 + BULK_STIFFENING * compression
        lam_eff = LAM * stiff
        trace_mod_eff = 3.0 * lam_eff + 2.0 * MU

        trial_yield = 2.0 * MU * devnorm + ALPHA * trace_mod_eff * tr - TAU_C
        if trial_yield > 0.0:
            if ALPHA > 1e-12:
                pm = trial_yield / (2.0 * MU + 3.0 * ALPHA * BETA * trace_mod_eff)
                if pm >= devnorm:
                    apex = TRACE_APEX / 3.0
                    l0 = apex
                    l1 = apex
                    l2 = apex
                else:
                    scale = pm / (devnorm + 1e-20)
                    l0 = l0 - scale * d0 - BETA * pm
                    l1 = l1 - scale * d1 - BETA * pm
                    l2 = l2 - scale * d2 - BETA * pm
            else:
                if devnorm > 1e-14:
                    pm = trial_yield / (2.0 * MU)
                    scale = pm / devnorm
                    l0 = l0 - scale * d0
                    l1 = l1 - scale * d1
                    l2 = l2 - scale * d2

        # Keep extreme elastic compression/tension within a safe compile-time
        # bracket. This is a numerical guard, not a constitutive law.
        l0 = ti.min(ti.max(l0, -MAX_LOG_STRAIN), MAX_LOG_STRAIN)
        l1 = ti.min(ti.max(l1, -MAX_LOG_STRAIN), MAX_LOG_STRAIN)
        l2 = ti.min(ti.max(l2, -MAX_LOG_STRAIN), MAX_LOG_STRAIN)
        tr2 = l0 + l1 + l2

        Fnew = ti.Matrix.zero(F32, 3, 3)
        Tnew = ti.Matrix.zero(F32, 3, 3)
        Fnew[0, 0] = ti.exp(l0)
        Fnew[1, 1] = ti.exp(l1)
        Fnew[2, 2] = ti.exp(l2)
        Tnew[0, 0] = 2.0 * MU * l0 + lam_eff * tr2
        Tnew[1, 1] = 2.0 * MU * l1 + lam_eff * tr2
        Tnew[2, 2] = 2.0 * MU * l2 + lam_eff * tr2
        F[p] = U @ Fnew @ V.transpose()
        tau = U @ Tnew @ V.transpose()

        stress = (-dt * 4.0 * INV_DX * INV_DX * P_VOL) * tau
        affine = stress + P_MASS * C[p]

        Xp = x[p] * INV_DX
        base = (Xp - 0.5).cast(int)
        fx = Xp - base.cast(float)
        wx = [0.5 * (1.5 - fx[0]) ** 2, 0.75 - (fx[0] - 1.0) ** 2, 0.5 * (fx[0] - 0.5) ** 2]
        wy = [0.5 * (1.5 - fx[1]) ** 2, 0.75 - (fx[1] - 1.0) ** 2, 0.5 * (fx[1] - 0.5) ** 2]
        wz = [0.5 * (1.5 - fx[2]) ** 2, 0.75 - (fx[2] - 1.0) ** 2, 0.5 * (fx[2] - 0.5) ** 2]

        for i, j, k in ti.static(ti.ndrange(3, 3, 3)):
            idx = base + ti.Vector([i, j, k])
            if 0 <= idx[0] < NX and 0 <= idx[1] < NY and 0 <= idx[2] < NZ:
                weight = wx[i] * wy[j] * wz[k]
                dpos = (ti.Vector([i, j, k]).cast(float) - fx) * DX
                grid_v[idx] += weight * (P_MASS * v[p] + affine @ dpos)
                grid_m[idx] += weight * P_MASS


@ti.kernel
def grid_normalize_kernel():
    for I in ti.grouped(grid_m):
        if grid_m[I] > 0.0:
            grid_v[I] = grid_v[I] / grid_m[I]


@ti.kernel
def rigid_contact_accumulate_kernel():
    """Collect the simultaneous all-contact momentum system.

    Every grid node with ground mass inside the rigid shape is part of the
    contact set. The post-impact velocity of all contact nodes is constrained
    to one rigid-body velocity field. Linear and angular momentum of the
    combined rigid body + contact mass are then conserved by the 3x3 solve in
    rigid_contact_solve_kernel. This replaces the earlier one-way velocity
    projection, which could add energy when contact mass exceeded the rigid
    body's effective mass.
    """
    for I in ti.grouped(grid_m):
        if grid_m[I] > 0.0:
            node_pos = I.cast(float) * DX
            if inside_rigid(node_pos) == 1:
                m = grid_m[I]
                vg = grid_v[I]
                r = node_pos - rigid_pos[None]
                ti.atomic_add(contact_acc[0], m)
                ti.atomic_add(contact_acc[1], m * vg[0])
                ti.atomic_add(contact_acc[2], m * vg[1])
                ti.atomic_add(contact_acc[3], m * vg[2])

                ang = cross3(r, vg)
                ti.atomic_add(contact_acc[4], m * ang[0])
                ti.atomic_add(contact_acc[5], m * ang[1])
                ti.atomic_add(contact_acc[6], m * ang[2])

                ti.atomic_add(contact_acc[7], m * r[0])
                ti.atomic_add(contact_acc[8], m * r[1])
                ti.atomic_add(contact_acc[9], m * r[2])

                rr = r[0] * r[0] + r[1] * r[1] + r[2] * r[2]
                ti.atomic_add(contact_acc[10], m * (rr - r[0] * r[0]))
                ti.atomic_add(contact_acc[11], m * (rr - r[1] * r[1]))
                ti.atomic_add(contact_acc[12], m * (rr - r[2] * r[2]))
                ti.atomic_add(contact_acc[13], -m * r[0] * r[1])
                ti.atomic_add(contact_acc[14], -m * r[0] * r[2])
                ti.atomic_add(contact_acc[15], -m * r[1] * r[2])


@ti.kernel
def rigid_contact_solve_kernel():
    """Solve the 3x3 rotational part of the simultaneous sticking contact."""
    mc = contact_acc[0]
    if mc > 0.0:
        P_contact = ti.Vector([contact_acc[1], contact_acc[2], contact_acc[3]])
        L_contact = ti.Vector([contact_acc[4], contact_acc[5], contact_acc[6]])
        mr = ti.Vector([contact_acc[7], contact_acc[8], contact_acc[9]])

        Cmat = ti.Matrix.zero(F32, 3, 3)
        Cmat[0, 0] = contact_acc[10]
        Cmat[1, 1] = contact_acc[11]
        Cmat[2, 2] = contact_acc[12]
        Cmat[0, 1] = contact_acc[13]
        Cmat[1, 0] = contact_acc[13]
        Cmat[0, 2] = contact_acc[14]
        Cmat[2, 0] = contact_acc[14]
        Cmat[1, 2] = contact_acc[15]
        Cmat[2, 1] = contact_acc[15]

        M_r = rigid_mass[None]
        R = rigid_rot[None]
        invI = rigid_inv_inertia_body[None]
        I_body = ti.Matrix.zero(F32, 3, 3)
        I_body[0, 0] = 1.0 / invI[0]
        I_body[1, 1] = 1.0 / invI[1]
        I_body[2, 2] = 1.0 / invI[2]
        I_world = R @ I_body @ R.transpose()

        S = skew3(mr)
        B = I_world + Cmat
        P = M_r * rigid_vel[None] + P_contact
        L = I_world @ rigid_omega[None] + L_contact
        a = M_r + mc
        Mmat = B + (1.0 / a) * (S @ S)
        rhs = L - (1.0 / a) * (S @ P)
        w_new = (Mmat + 1e-9 * ti.Matrix.identity(F32, 3)).inverse() @ rhs
        v_new = (P + S @ w_new) / a
        rigid_vel[None] = v_new
        rigid_omega[None] = w_new

    for i in ti.static(range(16)):
        contact_acc[i] = 0.0


@ti.kernel
def rigid_constrain_grid_kernel():
    for I in ti.grouped(grid_m):
        if grid_m[I] > 0.0:
            node_pos = I.cast(float) * DX
            if inside_rigid(node_pos) == 1:
                r = node_pos - rigid_pos[None]
                grid_v[I] = rigid_vel[None] + cross3(rigid_omega[None], r)


@ti.kernel
def grid_finalize_kernel(dt: ti.f32, damp: ti.f32, apply_gravity: int):
    for I in ti.grouped(grid_m):
        if grid_m[I] > 0.0:
            gv = grid_v[I] * damp
            if apply_gravity != 0:
                gv[1] += GRAVITY * dt
            # Floor: slip.
            if I[1] < FLOOR_CELLS and gv[1] < 0.0:
                gv[1] = 0.0
            # Side walls: slip. Kept far from the crater center.
            if (I[0] < WALL_CELLS and gv[0] < 0.0) or (I[0] >= NX - WALL_CELLS and gv[0] > 0.0):
                gv[0] = 0.0
            if (I[2] < WALL_CELLS and gv[2] < 0.0) or (I[2] >= NZ - WALL_CELLS and gv[2] > 0.0):
                gv[2] = 0.0
            grid_v[I] = gv


@ti.kernel
def g2p_kernel(dt: ti.f32, damp: ti.f32):
    for p in x:
        if active[p] == 0:
            continue
        Xp = x[p] * INV_DX
        base = (Xp - 0.5).cast(int)
        fx = Xp - base.cast(float)
        wx = [0.5 * (1.5 - fx[0]) ** 2, 0.75 - (fx[0] - 1.0) ** 2, 0.5 * (fx[0] - 0.5) ** 2]
        wy = [0.5 * (1.5 - fx[1]) ** 2, 0.75 - (fx[1] - 1.0) ** 2, 0.5 * (fx[1] - 0.5) ** 2]
        wz = [0.5 * (1.5 - fx[2]) ** 2, 0.75 - (fx[2] - 1.0) ** 2, 0.5 * (fx[2] - 0.5) ** 2]

        new_v = ti.Vector.zero(F32, 3)
        new_C = ti.Matrix.zero(F32, 3, 3)
        for i, j, k in ti.static(ti.ndrange(3, 3, 3)):
            idx = base + ti.Vector([i, j, k])
            if 0 <= idx[0] < NX and 0 <= idx[1] < NY and 0 <= idx[2] < NZ:
                weight = wx[i] * wy[j] * wz[k]
                dpos = ti.Vector([i, j, k]).cast(float) - fx
                g_v = grid_v[idx]
                new_v += weight * g_v
                new_C += 4.0 * INV_DX * weight * g_v.outer_product(dpos)

        v[p] = new_v * damp
        C[p] = new_C * damp
        x[p] += dt * v[p]

        # Particle-continuum domain is open at the top; material points that
        # leave the finite simulation box are marked inactive and excluded
        # from mass/momentum diagnostics.
        if x[p][1] > DOMAIN_Y or x[p][1] < 0.0 or x[p][0] < 0.0 or x[p][0] > DOMAIN_X \
                or x[p][2] < 0.0 or x[p][2] > DOMAIN_Z:
            active[p] = 0


@ti.kernel
def rigid_integrate_kernel(dt: ti.f32, apply_gravity: int):
    v_new = rigid_vel[None]
    if apply_gravity != 0:
        v_new[1] += GRAVITY * dt

    R = rigid_rot[None]
    w_new = rigid_omega[None]
    wlen = ti.sqrt(dot3(w_new, w_new))
    R_new = R
    if wlen > 1e-12:
        axis = w_new / wlen
        theta = wlen * dt
        K = skew3(axis)
        Rdelta = ti.Matrix.identity(F32, 3) + ti.sin(theta) * K + (1.0 - ti.cos(theta)) * (K @ K)
        R_new = Rdelta @ R

    # Re-orthonormalize to prevent long-horizon drift.
    c0 = ti.Vector([R_new[0, 0], R_new[1, 0], R_new[2, 0]])
    c1 = ti.Vector([R_new[0, 1], R_new[1, 1], R_new[2, 1]])
    c0n = c0 / (ti.sqrt(dot3(c0, c0)) + 1e-20)
    c1 = c1 - c0n * dot3(c0n, c1)
    c1n = c1 / (ti.sqrt(dot3(c1, c1)) + 1e-20)
    c2n = cross3(c0n, c1n)
    R_ortho = ti.Matrix.zero(F32, 3, 3)
    R_ortho[0, 0] = c0n[0]
    R_ortho[1, 0] = c0n[1]
    R_ortho[2, 0] = c0n[2]
    R_ortho[0, 1] = c1n[0]
    R_ortho[1, 1] = c1n[1]
    R_ortho[2, 1] = c1n[2]
    R_ortho[0, 2] = c2n[0]
    R_ortho[1, 2] = c2n[1]
    R_ortho[2, 2] = c2n[2]

    rigid_rot[None] = R_ortho
    rigid_vel[None] = v_new
    rigid_pos[None] = rigid_pos[None] + v_new * dt


@ti.kernel
def zero_particle_velocity_kernel():
    for p in x:
        v[p] = ti.Vector.zero(F32, 3)
        C[p] = ti.Matrix.zero(F32, 3, 3)


# ---------------------------------------------------------------------------
# Setup and run
# ---------------------------------------------------------------------------


def euler_rotation_deg(roll: float, pitch: float, yaw: float) -> np.ndarray:
    rx, ry, rz = np.radians([roll, pitch, yaw])
    cx, sx = math.cos(rx), math.sin(rx)
    cy, sy = math.cos(ry), math.sin(ry)
    cz, sz = math.cos(rz), math.sin(rz)
    Rx = np.array([[1, 0, 0], [0, cx, -sx], [0, sx, cx]], dtype=np.float64)
    Ry = np.array([[cy, 0, sy], [0, 1, 0], [-sy, 0, cy]], dtype=np.float64)
    Rz = np.array([[cz, -sz, 0], [sz, cz, 0], [0, 0, 1]], dtype=np.float64)
    return Rz @ Ry @ Rx


def cone_parameters(cohesion: float, friction_deg: float, dp_type: str) -> tuple[float, float]:
    phi = math.radians(friction_deg)
    s, c = math.sin(phi), math.cos(phi)
    if dp_type == "Circumscribed":
        denom = math.sqrt(3.0) * (3.0 - s)
        q_f = 6.0 * s / denom
        k_c = 6.0 * cohesion * c / denom
    elif dp_type == "MiddleCircumscribed":
        denom = math.sqrt(3.0) * (3.0 + s)
        q_f = 6.0 * s / denom
        k_c = 6.0 * cohesion * c / denom
    else:
        t = math.tan(phi)
        denom = math.sqrt(9.0 + 12.0 * t * t)
        q_f = 3.0 * t / denom
        k_c = 3.0 * cohesion / denom
    return q_f, k_c


def compute_cone(phi: float, dilation: float, cohesion: float, dp_type: str):
    q_f, k_c = cone_parameters(cohesion, phi, dp_type)
    alpha = math.sqrt(2.0) * q_f / 3.0
    tau_c = math.sqrt(2.0) * k_c
    q_d, _ = cone_parameters(0.0, dilation, dp_type)
    beta = math.sqrt(2.0) * q_d / 3.0
    return alpha, beta, tau_c


def setup_simulation(cfg: SimConfig):
    global x, v, C, F, active, grid_v, grid_m
    global rigid_pos, rigid_rot, rigid_vel, rigid_omega, rigid_extents, rigid_shape
    global rigid_mass, rigid_inv_inertia_body
    global contact_acc
    global NX, NY, NZ, DX, INV_DX, P_VOL, P_MASS, GRAVITY, FLOOR_CELLS, WALL_CELLS
    global DOMAIN_X, DOMAIN_Y, DOMAIN_Z
    global MU, LAM, TRACE_MODULUS, ALPHA, BETA, TAU_C, TRACE_APEX
    global BULK_STIFFENING, MAX_LOG_STRAIN

    mat = cfg.material
    nx = int(round(cfg.domain_x / cfg.dx))
    ny_surface = int(round(cfg.ground_height / cfg.dx))
    ny = ny_surface + int(round(cfg.headroom / cfg.dx))
    nz = int(round(cfg.domain_z / cfg.dx))
    if nx < 8 or nz < 8 or ny_surface <= cfg.floor_cells + 2:
        raise ValueError("Simulation domain is too small for the chosen dx.")
    ppc = int(cfg.particles_per_cell)
    if ppc < 1:
        raise ValueError("particles_per_cell must be >= 1")

    y_cells = ny_surface - cfg.floor_cells
    n_particles = nx * nz * y_cells * (ppc ** 3)
    if n_particles > 20_000_000:
        raise ValueError(f"Particle count {n_particles} is too large for this baseline.")

    DX = float(cfg.dx)
    INV_DX = 1.0 / DX
    DOMAIN_X = nx * DX
    DOMAIN_Y = ny * DX
    DOMAIN_Z = nz * DX
    NX, NY, NZ = nx, ny, nz
    GRAVITY = -abs(float(cfg.gravity))
    FLOOR_CELLS = int(cfg.floor_cells)
    WALL_CELLS = int(cfg.wall_cells)
    P_VOL = (DX / ppc) ** 3
    P_MASS = P_VOL * float(mat.density)

    mu = mat.young_modulus / (2.0 * (1.0 + mat.poisson_ratio))
    lam = mat.young_modulus * mat.poisson_ratio / (
        (1.0 + mat.poisson_ratio) * (1.0 - 2.0 * mat.poisson_ratio)
    )
    MU = float(mu)
    LAM = float(lam)
    TRACE_MODULUS = float(3.0 * lam + 2.0 * mu)
    ALPHA, BETA, TAU_C = compute_cone(
        mat.friction_angle_deg, mat.dilation_angle_deg, mat.cohesion, mat.dp_type
    )
    TRACE_APEX = TAU_C / (ALPHA * TRACE_MODULUS) if ALPHA > 1e-14 else 0.0
    BULK_STIFFENING = float(mat.bulk_stiffening)
    MAX_LOG_STRAIN = float(mat.max_log_strain)
    if BULK_STIFFENING < 0.0:
        raise ValueError("bulk_stiffening must be non-negative")
    if MAX_LOG_STRAIN <= 0.0:
        raise ValueError("max_log_strain must be positive")

    x = ti.Vector.field(3, dtype=F32, shape=n_particles)
    v = ti.Vector.field(3, dtype=F32, shape=n_particles)
    C = ti.Matrix.field(3, 3, dtype=F32, shape=n_particles)
    F = ti.Matrix.field(3, 3, dtype=F32, shape=n_particles)
    active = ti.field(dtype=ti.i32, shape=n_particles)

    grid_v = ti.Vector.field(3, dtype=F32, shape=(nx, ny, nz))
    grid_m = ti.field(dtype=F32, shape=(nx, ny, nz))

    rigid_pos = ti.Vector.field(3, dtype=F32, shape=())
    rigid_rot = ti.Matrix.field(3, 3, dtype=F32, shape=())
    rigid_vel = ti.Vector.field(3, dtype=F32, shape=())
    rigid_omega = ti.Vector.field(3, dtype=F32, shape=())
    rigid_extents = ti.Vector.field(3, dtype=F32, shape=())
    rigid_shape = ti.field(dtype=ti.i32, shape=())
    rigid_mass = ti.field(dtype=F32, shape=())
    rigid_inv_inertia_body = ti.Vector.field(3, dtype=F32, shape=())
    contact_acc = ti.field(dtype=F32, shape=16)
    contact_acc.fill(0.0)

    # Generate particle lattice.
    xs = (np.arange(nx * ppc, dtype=np.float64) + 0.5) / ppc * DX
    zs = (np.arange(nz * ppc, dtype=np.float64) + 0.5) / ppc * DX
    ys = (np.arange(y_cells * ppc, dtype=np.float64) + cfg.floor_cells * ppc + 0.5) / ppc * DX
    rng = np.random.default_rng(int(cfg.seed))
    xg, yg, zg = np.meshgrid(xs, ys, zs, indexing="ij")
    pos = np.stack([xg.ravel(), yg.ravel(), zg.ravel()], axis=1)
    # Small deterministic jitter to break lattice symmetry; stays below a quarter
    # particle spacing and does not change bulk density.
    spacing = DX / ppc
    jitter = (rng.random(pos.shape) - 0.5) * 0.25 * spacing
    # Keep the initial free surface flat so crater depths are measured against
    # a well-defined reference; lateral jitter still breaks lattice symmetry.
    jitter[:, 1] = 0.0
    pos += jitter
    pos = pos.astype(np.float32)

    x.from_numpy(pos)
    v.from_numpy(np.zeros_like(pos, dtype=np.float32))
    C.from_numpy(np.zeros((n_particles, 3, 3), dtype=np.float32))
    F.from_numpy(np.broadcast_to(np.eye(3, dtype=np.float32), (n_particles, 3, 3)).copy())
    active.from_numpy(np.ones(n_particles, dtype=np.int32))

    # Default rigid state (overwritten before the impact stage).
    imp = cfg.impactor
    set_rigid_initial_state(cfg, surface_y=ny_surface * DX)

    setup_info = {
        "nx": nx,
        "ny": ny,
        "nz": nz,
        "surface_y": ny_surface * DX,
        "n_particles": n_particles,
        "p_vol": P_VOL,
        "p_mass": P_MASS,
        "wave_speed": math.sqrt((TRACE_MODULUS + 4.0 * MU / 3.0) / mat.density),
    }
    return setup_info


def set_rigid_initial_state(cfg: SimConfig, surface_y: float):
    imp = cfg.impactor
    ext = np.array(imp.extents, dtype=np.float64)
    if np.any(ext <= 0.0):
        raise ValueError("Impactor extents must be positive.")
    shape = 0 if imp.shape == "ellipsoid" else 1
    if imp.shape not in ("ellipsoid", "box"):
        raise ValueError("Impactor shape must be 'ellipsoid' or 'box'.")

    R = euler_rotation_deg(*imp.orientation_deg)
    # Vertical extent of the oriented shape.
    extent_y = float(np.sum(np.abs(R[1, :]) * ext)) if shape == 1 else float(
        np.sqrt(np.sum((R[1, :] * ext) ** 2))
    )
    mass = float(imp.mass)
    if shape == 0:
        a, b, c = ext
        inertia = mass / 5.0 * np.array([b * b + c * c, a * a + c * c, a * a + b * b])
        bound_radius = float(np.max(ext))
    else:
        a, b, c = ext
        inertia = mass / 3.0 * np.array([b * b + c * c, a * a + c * c, a * a + b * b])
        bound_radius = float(np.linalg.norm(ext))
    inv_inertia = 1.0 / inertia

    angle = math.radians(imp.angle_deg)
    az = math.radians(imp.azimuth_deg)
    direction = np.array([
        math.sin(angle) * math.cos(az),
        -math.cos(angle),
        math.sin(angle) * math.sin(az),
    ])
    velocity = direction * float(imp.speed)

    center = np.array([DOMAIN_X * 0.5, surface_y + extent_y + 1.5 * DX, DOMAIN_Z * 0.5])

    rigid_pos.from_numpy(center.astype(np.float32))
    rigid_rot.from_numpy(R.astype(np.float32))
    rigid_vel.from_numpy(velocity.astype(np.float32))
    rigid_omega.from_numpy(np.array(imp.spin_rad_s, dtype=np.float32))
    rigid_extents.from_numpy(ext.astype(np.float32))
    rigid_shape[None] = shape
    rigid_mass[None] = float(mass)
    rigid_inv_inertia_body.from_numpy(inv_inertia.astype(np.float32))

    return {
        "position": center.tolist(),
        "velocity": velocity.tolist(),
        "rotation_matrix": R.tolist(),
        "inertia": inertia.tolist(),
        "bound_radius": bound_radius,
    }


def get_rigid_state() -> dict:
    return {
        "position": rigid_pos.to_numpy().tolist(),
        "rotation": rigid_rot.to_numpy().tolist(),
        "velocity": rigid_vel.to_numpy().tolist(),
        "omega": rigid_omega.to_numpy().tolist(),
    }


def particle_diagnostics():
    pos = x.to_numpy()
    vel = v.to_numpy()
    act = active.to_numpy().astype(bool)
    n_active = int(act.sum())
    mass = P_MASS
    p = vel[act].sum(axis=0) * mass
    ke = 0.5 * mass * float(np.sum(vel[act] ** 2))
    pe = mass * (-GRAVITY) * float(pos[act, 1].sum()) if False else mass * 0.0
    # Potential energy uses +g*y (gravity is -g in the solver).
    pe = mass * abs(GRAVITY) * float(pos[act, 1].sum())
    return {
        "active_particles": n_active,
        "lost_particles": int((~act).sum()),
        "mass": n_active * mass,
        "momentum": p.tolist(),
        "kinetic_energy": ke,
        "potential_energy": pe,
    }


def total_diagnostics(rigid_mass_value: float):
    d = particle_diagnostics()
    rigid = get_rigid_state()
    rv = np.array(rigid["velocity"])
    rw = np.array(rigid["omega"])
    rm = float(rigid_mass[None])
    d["particle_momentum"] = list(d["momentum"])
    d["rigid_momentum"] = (rv * rm).tolist()
    d["momentum"] = (np.array(d["momentum"]) + rv * rm).tolist()
    d["rigid_kinetic_energy"] = 0.5 * rm * float(np.dot(rv, rv))
    d["total_kinetic_energy"] = d["kinetic_energy"] + d["rigid_kinetic_energy"]
    d["rigid_potential_energy"] = rm * abs(GRAVITY) * float(rigid["position"][1])
    d["total_potential_energy"] = d["potential_energy"] + d["rigid_potential_energy"]
    d["total_energy"] = d["total_kinetic_energy"] + d["total_potential_energy"]
    d["rigid_velocity"] = rv.tolist()
    d["rigid_angular_velocity"] = rw.tolist()
    return d


def compute_dt(cfg: SimConfig, setup_info: dict, impact: bool) -> float:
    if impact and cfg.dt_impact > 0.0:
        dt = float(cfg.dt_impact)
    elif (not impact) and cfg.dt_settle > 0.0:
        dt = float(cfg.dt_settle)
    else:
        vmax = float(cfg.impactor.speed) if impact else 0.0
        dt = cfg.cfl * DX / (setup_info["wave_speed"] + vmax + 1e-9)
    return float(dt)


def run(cfg: SimConfig, out_dir: Path, arch: str = "gpu"):
    if arch == "gpu":
        ti.init(arch=ti.gpu, log_level=ti.WARN)
    else:
        ti.init(arch=ti.cpu, log_level=ti.WARN)

    setup_info = setup_simulation(cfg)
    out_dir.mkdir(parents=True, exist_ok=True)
    print(f"[setup] grid={setup_info['nx']}x{setup_info['ny']}x{setup_info['nz']} "
          f"particles={setup_info['n_particles']} dx={DX} p_mass={P_MASS:.6g}")
    print(f"[setup] wave_speed={setup_info['wave_speed']:.2f} m/s "
          f"alpha={ALPHA:.6g} beta={BETA:.6g} tau_c={TAU_C:.6g}")

    # Settle under gravity (no impactor yet).
    if cfg.settle_time > 0.0:
        dt_s = compute_dt(cfg, setup_info, impact=False)
        n_s = max(1, int(math.ceil(cfg.settle_time / dt_s)))
        print(f"[settle] dt={dt_s:.6g} steps={n_s} damping={cfg.settle_damping}")
        for step in range(n_s):
            clear_grid_kernel()
            p2g_kernel(dt_s)
            grid_normalize_kernel()
            grid_finalize_kernel(dt_s, 1.0, 1)
            g2p_kernel(dt_s, float(cfg.settle_damping))
        zero_particle_velocity_kernel()
        settle_diag = particle_diagnostics()
    else:
        settle_diag = particle_diagnostics()

    # Save the post-settle pre-impact state as the reference terrain.
    pre_impact_pos = x.to_numpy().copy()
    pre_impact_active = active.to_numpy().copy()

    # Re-initialize the rigid impactor at the surface with its impact velocity.
    initial_rigid = set_rigid_initial_state(cfg, surface_y=setup_info["surface_y"])
    initial_impact_diag = total_diagnostics(float(cfg.impactor.mass))

    dt_i = compute_dt(cfg, setup_info, impact=True)
    n_i = max(1, int(math.ceil(cfg.impact_time / dt_i)))
    print(f"[impact] dt={dt_i:.6g} steps={n_i} "
          f"speed={cfg.impactor.speed} angle={cfg.impactor.angle_deg} "
          f"shape={cfg.impactor.shape} mass={cfg.impactor.mass}")
    start = time.perf_counter()
    for step in range(n_i):
        clear_grid_kernel()
        p2g_kernel(dt_i)
        grid_normalize_kernel()
        rigid_contact_accumulate_kernel()
        rigid_contact_solve_kernel()
        rigid_constrain_grid_kernel()
        grid_finalize_kernel(dt_i, 1.0, 1)
        g2p_kernel(dt_i, 1.0)
        rigid_integrate_kernel(dt_i, 1)
        if cfg.output_every > 0 and (step + 1) % cfg.output_every == 0:
            d = total_diagnostics(float(cfg.impactor.mass))
            print(f"  step {step + 1}/{n_i} "
                  f"active={d['active_particles']} "
                  f"v_rigid=({d['rigid_velocity'][0]:.2f},{d['rigid_velocity'][1]:.2f},{d['rigid_velocity'][2]:.2f}) "
                  f"pos_y={get_rigid_state()['position'][1]:.4f} "
                  f"KE={d['total_kinetic_energy']:.6g} E={d['total_energy']:.6g}")
    elapsed = time.perf_counter() - start
    print(f"[impact] finished in {elapsed:.2f}s ({elapsed / n_i * 1000:.3f} ms/step)")

    final_pos = x.to_numpy()
    final_vel = v.to_numpy()
    final_active = active.to_numpy()
    final_diag = total_diagnostics(float(cfg.impactor.mass))

    results = {
        "config": asdict(cfg),
        "setup": setup_info,
        "dt_settle": compute_dt(cfg, setup_info, impact=False) if cfg.settle_time > 0 else None,
        "dt_impact": dt_i,
        "impact_steps": n_i,
        "elapsed_seconds": elapsed,
        "ms_per_step": elapsed / n_i * 1000.0,
        "pre_impact_particles": int(pre_impact_active.sum()),
        "final_diagnostics": final_diag,
        "settle_diagnostics": settle_diag,
        "initial_impact_diagnostics": initial_impact_diag,
        "initial_rigid": initial_rigid,
        "final_rigid": get_rigid_state(),
    }

    np.savez_compressed(
        out_dir / "final_state.npz",
        x=final_pos,
        v=final_vel,
        active=final_active,
        pre_x=pre_impact_pos,
        pre_active=pre_impact_active,
    )
    with open(out_dir / "metrics.json", "w", encoding="utf-8") as fh:
        json.dump(results, fh, indent=2)
    with open(out_dir / "config.json", "w", encoding="utf-8") as fh:
        json.dump(asdict(cfg), fh, indent=2)
    print(f"[done] wrote {out_dir}")
    ti.reset()


def load_config(path: str) -> SimConfig:
    with open(path, "r", encoding="utf-8") as fh:
        raw = json.load(fh)
    material = MaterialConfig(**raw.get("material", {}))
    impactor = ImpactorConfig(**raw.get("impactor", {}))
    sim_fields = {k: v for k, v in raw.items() if k not in ("material", "impactor")}
    return SimConfig(material=material, impactor=impactor, **sim_fields)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--config", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--arch", default="gpu", choices=["gpu", "cpu"])
    args = parser.parse_args(argv)
    cfg = load_config(args.config)
    run(cfg, Path(args.output), arch=args.arch)


if __name__ == "__main__":
    main()

