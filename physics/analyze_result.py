#!/usr/bin/env python3
"""Crater diagnostics and plots for an MPM impact result."""

import argparse
import json
import math
from pathlib import Path

import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt
import numpy as np


def load_case(case_dir: Path):
    metrics = json.load(open(case_dir / "metrics.json", encoding="utf-8"))
    cfg = json.load(open(case_dir / "config.json", encoding="utf-8"))
    data = np.load(case_dir / "final_state.npz")
    return cfg, metrics, data


def top_height(x: np.ndarray, active: np.ndarray, bin_size: float, nx: int, nz: int):
    """Maximum particle height per x-z column."""
    top = np.full((nz, nx), np.nan, dtype=np.float64)
    act = active.astype(bool)
    if not np.any(act):
        return top
    pts = x[act]
    ix = np.floor(pts[:, 0] / bin_size).astype(np.int64)
    iz = np.floor(pts[:, 2] / bin_size).astype(np.int64)
    valid = (ix >= 0) & (ix < nx) & (iz >= 0) & (iz < nz)
    ix, iz = ix[valid], iz[valid]
    yy = pts[valid, 1]
    # np.maximum.at with NaN initialization cannot be used directly; fill with -inf.
    tmp = np.full((nz, nx), -np.inf, dtype=np.float64)
    np.maximum.at(tmp, (iz, ix), yy)
    mask = np.isfinite(tmp)
    top[mask] = tmp[mask]
    return top


def robust_limits(a: np.ndarray, lo=2, hi=98):
    vals = a[np.isfinite(a)]
    if vals.size == 0:
        return -1.0, 1.0
    p0, p1 = np.percentile(vals, [lo, hi])
    if p1 - p0 < 1e-12:
        return p0 - 1.0, p1 + 1.0
    return float(p0), float(p1)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--case-dir", required=True)
    parser.add_argument("--out-dir", default=None)
    parser.add_argument("--bin-size", type=float, default=None)
    args = parser.parse_args()

    case_dir = Path(args.case_dir)
    out_dir = Path(args.out_dir) if args.out_dir else case_dir / "analysis"
    out_dir.mkdir(parents=True, exist_ok=True)
    cfg, metrics, data = load_case(case_dir)

    dx = float(cfg["dx"])
    bin_size = float(args.bin_size) if args.bin_size else dx
    nx_bins = int(math.ceil(float(cfg["domain_x"]) / bin_size))
    nz_bins = int(math.ceil(float(cfg["domain_z"]) / bin_size))
    pre = data["pre_x"]
    pre_active = data["pre_active"]
    final = data["x"]
    active = data["active"]

    pre_h = top_height(pre, pre_active, bin_size, nx_bins, nz_bins)
    final_h = top_height(final, active, bin_size, nx_bins, nz_bins)
    delta = final_h - pre_h

    x_extent = [0.0, nx_bins * bin_size]
    z_extent = [0.0, nz_bins * bin_size]

    # 1) Height maps.
    fig, axes = plt.subplots(1, 3, figsize=(18, 5.2), constrained_layout=True)
    for ax, arr, title in zip(
        axes,
        [pre_h, final_h, delta],
        ["pre-impact surface (m)", "final surface (m)", "height change (final - pre, m)"],
    ):
        vmin, vmax = robust_limits(arr, 1, 99)
        if title.startswith("height change"):
            vmax = max(abs(vmin), abs(vmax))
            vmin = -vmax
            cmap = "RdBu_r"
        else:
            cmap = "terrain"
        im = ax.imshow(arr, origin="lower", extent=[x_extent[0], x_extent[1], z_extent[0], z_extent[1]],
                       aspect="equal", cmap=cmap, vmin=vmin, vmax=vmax)
        ax.set_title(title)
        ax.set_xlabel("x (m)")
        ax.set_ylabel("z (m)")
        fig.colorbar(im, ax=ax, shrink=0.8)
    fig.savefig(out_dir / "height_maps.png", dpi=160)
    plt.close(fig)

    # 2) Cross-section through the impact center.
    cx = float(cfg["domain_x"]) * 0.5
    cz = float(cfg["domain_z"]) * 0.5
    slice_half = max(2.0 * bin_size, 0.04)
    pm = pre_active.astype(bool) & (np.abs(pre[:, 2] - cz) <= slice_half)
    fm = active.astype(bool) & (np.abs(final[:, 2] - cz) <= slice_half)
    fig, ax = plt.subplots(figsize=(10, 6), constrained_layout=True)
    ax.scatter(pre[pm, 0], pre[pm, 1], s=5, c="0.65", label="pre-impact", alpha=0.5)
    speed = np.linalg.norm(data["v"][fm], axis=1)
    sc = ax.scatter(final[fm, 0], final[fm, 1], s=8, c=speed, cmap="viridis", label="final")
    fig.colorbar(sc, ax=ax, label="particle speed at final time (m/s)")
    ax.set_xlabel("x (m)")
    ax.set_ylabel("y (m, up)")
    ax.set_title("Cross-section through impact center (|z - z_center| <= %.3f m)" % slice_half)
    ax.grid(alpha=0.2)
    ax.legend(loc="best")
    ax.set_aspect("auto")
    fig.savefig(out_dir / "cross_section.png", dpi=160)
    plt.close(fig)

    # 3) 3D surface of height change (stride for readability).
    stride = max(1, int(math.ceil(max(nx_bins, nz_bins) / 80)))
    xs = (np.arange(nx_bins) + 0.5) * bin_size
    zs = (np.arange(nz_bins) + 0.5) * bin_size
    X, Z = np.meshgrid(xs, zs)
    D = delta[::stride, ::stride]
    Xs = X[::stride, ::stride]
    Zs = Z[::stride, ::stride]
    fig = plt.figure(figsize=(10, 7))
    ax = fig.add_subplot(111, projection="3d")
    surf = ax.plot_surface(Xs, Zs, D, cmap="RdBu_r", linewidth=0, antialiased=True)
    ax.set_xlabel("x (m)")
    ax.set_ylabel("z (m)")
    ax.set_zlabel("height change (m)")
    ax.set_title("Final topography change")
    fig.colorbar(surf, ax=ax, shrink=0.65, label="m")
    fig.savefig(out_dir / "height_change_3d.png", dpi=160)
    plt.close(fig)

    # 4) Provisional crater metrics from the binned final surface.
    finite = np.isfinite(delta)
    # Ignore isolated extreme ejecta pixels by using a quantile for depth.
    negatives = delta[finite & (delta < 0.0)]
    positives = delta[finite & (delta > 0.0)]
    depth_estimate = float(-np.percentile(negatives, 0.5)) if negatives.size else 0.0
    rim_estimate = float(np.percentile(positives, 99.0)) if positives.size else 0.0
    threshold = max(2.0 * dx, 0.05 * depth_estimate)
    crater_area = float(np.sum(finite & (delta < -threshold)) * bin_size * bin_size)
    disturbed_area = float(np.sum(finite & (np.abs(delta) > threshold)) * bin_size * bin_size)

    d = metrics["final_diagnostics"]
    out = {
        "bin_size": bin_size,
        "crater_area_m2": crater_area,
        "disturbed_area_m2": disturbed_area,
        "depth_estimate_m": depth_estimate,
        "rim_height_estimate_m": rim_estimate,
        "mass": d["mass"],
        "lost_particles": d["lost_particles"],
        "active_particles": d["active_particles"],
        "kinetic_energy": d["kinetic_energy"],
        "rigid_kinetic_energy": d["rigid_kinetic_energy"],
        "total_kinetic_energy": d["total_kinetic_energy"],
    }
    with open(out_dir / "analysis.json", "w", encoding="utf-8") as fh:
        json.dump(out, fh, indent=2)
    np.savez_compressed(
        out_dir / "height_fields.npz",
        pre_height=pre_h,
        final_height=final_h,
        height_delta=delta,
        bin_size=bin_size,
    )
    print(json.dumps(out, indent=2))


if __name__ == "__main__":
    main()
