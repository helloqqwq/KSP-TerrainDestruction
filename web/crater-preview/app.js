import * as THREE from 'three';
import { OrbitControls } from './vendor/OrbitControls.js';

const DEG = Math.PI / 180;
const G = 9.81;
const MAX_EJECTA = 180;
const $ = (id) => document.getElementById(id);

const ui = {
  radius: $('radius'),
  mass: $('mass'),
  angle: $('angle'),
  speed: $('speed'),
  radiusOut: $('radiusOut'),
  massOut: $('massOut'),
  angleOut: $('angleOut'),
  speedOut: $('speedOut'),
  statEnergy: $('statEnergy'),
  statWidth: $('statWidth'),
  statDepth: $('statDepth'),
  statStatus: $('statStatus'),
  launch: $('launchBtn'),
  reset: $('resetBtn'),
};

const canvas = $('scene');
const renderer = new THREE.WebGLRenderer({
  canvas,
  antialias: true,
  powerPreference: 'high-performance',
});
renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 2));
renderer.setSize(window.innerWidth, window.innerHeight, false);
renderer.shadowMap.enabled = true;
renderer.shadowMap.type = THREE.PCFSoftShadowMap;
renderer.outputColorSpace = THREE.SRGBColorSpace;
renderer.toneMapping = THREE.ACESFilmicToneMapping;
renderer.toneMappingExposure = 1.0;

const scene = new THREE.Scene();
scene.background = new THREE.Color(0x0b0c0e);
scene.fog = new THREE.Fog(0x0b0c0e, 24, 90);

const camera = new THREE.PerspectiveCamera(38, window.innerWidth / window.innerHeight, 0.03, 320);
const controls = new OrbitControls(camera, canvas);
controls.enableDamping = true;
controls.dampingFactor = 0.065;
controls.rotateSpeed = 0.75;
controls.zoomSpeed = 0.85;
controls.panSpeed = 0.7;
controls.minDistance = 1.0;
controls.maxDistance = 28;
controls.maxPolarAngle = Math.PI * 0.492;
controls.screenSpacePanning = false;
controls.target.set(0, 0.15, 0);

const hemi = new THREE.HemisphereLight(0xffffff, 0x3a3a3a, 0.38);
scene.add(hemi);

const keyLight = new THREE.DirectionalLight(0xffffff, 2.65);
keyLight.position.set(5.2, 4.2, 5.4);
keyLight.castShadow = true;
keyLight.shadow.mapSize.set(2048, 2048);
keyLight.shadow.camera.near = 0.2;
keyLight.shadow.camera.far = 45;
keyLight.shadow.camera.left = -9;
keyLight.shadow.camera.right = 9;
keyLight.shadow.camera.top = 9;
keyLight.shadow.camera.bottom = -9;
keyLight.shadow.bias = -0.00035;
keyLight.shadow.normalBias = 0.02;
scene.add(keyLight);

const fillLight = new THREE.DirectionalLight(0xffffff, 0.35);
fillLight.position.set(-6, 4, -5);
scene.add(fillLight);

// Pure neutral gray ground. No texture, no grid, no color tint.
const groundMat = new THREE.MeshStandardMaterial({
  color: 0x737373,
  roughness: 1.0,
  metalness: 0.0,
});
const outerGround = new THREE.Mesh(new THREE.PlaneGeometry(300, 300), groundMat);
outerGround.rotation.x = -Math.PI / 2;
outerGround.position.y = -0.004;
outerGround.receiveShadow = true;
scene.add(outerGround);

// The impactor.
const sphereMat = new THREE.MeshStandardMaterial({
  color: 0x3d434b,
  roughness: 0.32,
  metalness: 0.45,
  transparent: true,
  opacity: 1.0,
});
const sphere = new THREE.Mesh(new THREE.SphereGeometry(1, 64, 48), sphereMat);
sphere.castShadow = true;
sphere.receiveShadow = true;
scene.add(sphere);

// Ejecta instances.
const ejectaMat = new THREE.MeshStandardMaterial({
  color: 0x6c6c6c,
  roughness: 1.0,
  metalness: 0.0,
  flatShading: true,
});
const ejectaMesh = new THREE.InstancedMesh(
  new THREE.IcosahedronGeometry(1, 0),
  ejectaMat,
  MAX_EJECTA,
);
ejectaMesh.instanceMatrix.setUsage(THREE.DynamicDrawUsage);
ejectaMesh.castShadow = true;
ejectaMesh.receiveShadow = true;
ejectaMesh.frustumCulled = false;
ejectaMesh.count = 0;
scene.add(ejectaMesh);
const ejectaDummy = new THREE.Object3D();
const ejectaState = Array.from({ length: MAX_EJECTA }, () => ({
  spawned: false,
  settled: false,
  delay: 0,
  pos: new THREE.Vector3(),
  vel: new THREE.Vector3(),
  size: 0.02,
  rot: new THREE.Euler(),
  spin: new THREE.Vector3(),
}));
let rng = mulberry32(0x51f15e);

// Impact flash and shock ring.
const flashLight = new THREE.PointLight(0xffffff, 0, 28, 2);
flashLight.position.set(0, 0.3, 0);
scene.add(flashLight);

const flashRing = new THREE.Mesh(
  new THREE.RingGeometry(0.88, 1.0, 128),
  new THREE.MeshBasicMaterial({
    color: 0xffffff,
    transparent: true,
    opacity: 0,
    depthWrite: false,
    side: THREE.DoubleSide,
    blending: THREE.AdditiveBlending,
  }),
);
flashRing.rotation.x = -Math.PI / 2;
flashRing.position.y = 0.012;
flashRing.visible = false;
scene.add(flashRing);

const flashCore = new THREE.Mesh(
  new THREE.SphereGeometry(0.12, 20, 14),
  new THREE.MeshBasicMaterial({
    color: 0xffffff,
    transparent: true,
    opacity: 0,
    depthWrite: false,
    blending: THREE.AdditiveBlending,
  }),
);
flashCore.position.set(0, 0.14, 0);
flashCore.visible = false;
scene.add(flashCore);

const state = {
  phase: 'idle', // idle | falling | impact | settling | done
  t: 0,
  params: null,
  path: null,
  patch: null,
  patchBase: null,
  lastGrowth: -1,
  flashOn: false,
  statusText: '',
};

const FALL_DURATION = 0.82;
const GROWTH_DURATION = 0.34;

function mulberry32(a) {
  return function random() {
    let t = (a += 0x6d2b79f5);
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

function clamp(v, lo, hi) {
  return Math.min(hi, Math.max(lo, v));
}

function smoothstep(a, b, v) {
  const x = clamp((v - a) / (b - a), 0, 1);
  return x * x * (3 - 2 * x);
}

function readInputs() {
  return {
    radius: Number(ui.radius.value),
    mass: Number(ui.mass.value),
    angleDeg: Number(ui.angle.value),
    speed: Number(ui.speed.value),
  };
}

// The preview crater is a parameterized, very fast approximation.
// Its scale is anchored to the offline MPM baseline: energy per crater volume
// is ~3 MJ/m^3 and depth/radius ~0.4 for the current rock-like effective soil.
function computeImpact(input) {
  const theta = input.angleDeg * DEG;
  const energy = 0.5 * input.mass * input.speed * input.speed;
  const normalCoupling = Math.max(0.16, Math.pow(Math.max(0, Math.cos(theta)), 1.35));
  const effectiveEnergy = energy * normalCoupling;
  const energyPerVolume = 3.0e6;
  const targetVolume = effectiveEnergy / energyPerVolume;
  const depthRatio = 0.46;
  const aspect = 1 + 0.80 * Math.sin(theta);

  let b = Math.cbrt(targetVolume / (0.5 * Math.PI * aspect * depthRatio));
  b = Math.max(b, input.radius * 1.18, 0.09);
  const a = b * aspect;
  const depth = b * depthRatio;
  const rim = depth * 0.25 + b * 0.015;
  const centerX = (a - b) * 0.32;

  return {
    ...input,
    theta,
    energy,
    effectiveEnergy,
    volume: targetVolume,
    aspect,
    a,
    b,
    depth,
    rim,
    centerX,
  };
}

function formatEnergy(joules) {
  if (joules >= 1e6) return `${(joules / 1e6).toFixed(2)} MJ`;
  if (joules >= 1e3) return `${(joules / 1e3).toFixed(1)} kJ`;
  return `${joules.toFixed(0)} J`;
}

function setStatus(text) {
  if (state.statusText === text) return;
  state.statusText = text;
  ui.statStatus.textContent = text;
}

function updateLabels(p) {
  ui.radiusOut.textContent = `${p.radius.toFixed(2)} m`;
  ui.massOut.textContent = `${p.mass.toFixed(0)} kg`;
  ui.angleOut.textContent = `${p.angleDeg.toFixed(0)}°`;
  ui.speedOut.textContent = `${p.speed.toFixed(0)} m/s`;
  ui.statEnergy.textContent = formatEnergy(p.energy);
  ui.statWidth.textContent = `${(2 * p.b).toFixed(2)} m`;
  ui.statDepth.textContent = `${p.depth.toFixed(2)} m`;
}

function spherePath(p) {
  const extent = Math.max(p.a, p.b, p.radius * 1.8);
  const dropDistance = Math.max(1.0, Math.min(3.0, extent * 1.6));
  const dir = new THREE.Vector3(Math.sin(p.theta), -Math.cos(p.theta), 0);
  const target = new THREE.Vector3(0, p.radius, 0);
  const start = target.clone().addScaledVector(dir, -dropDistance);
  return { start, target, dir, dropDistance };
}

function placeSphereIdle(p) {
  const path = spherePath(p);
  state.path = path;
  sphere.visible = true;
  sphere.material.opacity = 1.0;
  sphere.material.transparent = true;
  sphere.scale.setScalar(p.radius);
  sphere.position.copy(path.start);
  sphere.rotation.set(0.2, -0.35, 0.18);
}

function frameCamera(p) {
  const extent = Math.max(p.a, p.b, p.radius * 1.8);
  const drop = spherePath(p).dropDistance;
  const startY = p.radius + drop * Math.cos(p.theta);
  const top = Math.max(extent * 1.8, startY);
  const dist = Math.max(3.4, extent * 4.2, top * 2.7);
  const target = new THREE.Vector3(p.centerX * 0.25, Math.max(0.12, startY * 0.35), 0);
  const polar = 1.28;
  const azimuth = 0.62;
  camera.position.set(
    target.x + dist * Math.sin(polar) * Math.cos(azimuth),
    target.y + dist * Math.cos(polar),
    target.z + dist * Math.sin(polar) * Math.sin(azimuth),
  );
  controls.target.copy(target);
  controls.minDistance = Math.max(0.8, extent * 0.8);
  controls.maxDistance = Math.max(18, dist * 3);
  controls.update();
}

// ---------------------------------------------------------------------------
// Terrain patch
// ---------------------------------------------------------------------------

function craterHeightAt(x, z, p, growth = 1) {
  const g = clamp(growth, 0, 1);
  if (g <= 0) return 0;
  const a = p.a * g;
  const b = p.b * g;
  const d = p.depth * g;
  const rim = p.rim * g;
  const centerX = p.centerX * g;
  const u = x - centerX;
  const v = z;
  const q2 = (u * u) / (a * a) + (v * v) / (b * b);
  if (q2 > 9) return 0;
  const q = Math.sqrt(q2);
  let h = 0;

  // Shallow paraboloid bowl.
  if (q2 < 1) {
    const t = 1 - q2;
    h -= d * t * t;
  }

  // Raised rim and a thin ejecta apron. Slightly asymmetric downrange.
  const rimShape = Math.exp(-Math.pow((q - 1.16) / 0.17, 2));
  const asym = 1 + 0.22 * Math.sin(p.theta) * (u / Math.max(a, 1e-6));
  h += rim * rimShape * Math.max(0.55, asym);
  if (q > 1) {
    h += rim * 0.09 * Math.exp(-(q - 1) / 0.55);
  }
  if (q > 2.4) {
    h *= Math.max(0, 1 - (q - 2.4) / 0.6);
  }
  return h;
}

function removePatch() {
  if (state.patch) {
    scene.remove(state.patch);
    state.patch.geometry.dispose();
    state.patch = null;
    state.patchBase = null;
  }
}

function buildPatch(p) {
  removePatch();
  const size = Math.max(5.0, 4.8 * Math.max(p.a, p.b) + 2 * Math.abs(p.centerX) + 1.0);
  const segments = 160;
  const geometry = new THREE.PlaneGeometry(size, size, segments, segments);
  geometry.rotateX(-Math.PI / 2);
  const pos = geometry.attributes.position;
  const baseX = new Float32Array(pos.count);
  const baseZ = new Float32Array(pos.count);
  for (let i = 0; i < pos.count; i++) {
    baseX[i] = pos.getX(i);
    baseZ[i] = pos.getZ(i);
    pos.setY(i, 0);
  }
  pos.needsUpdate = true;
  geometry.computeVertexNormals();
  geometry.attributes.normal.needsUpdate = true;

  const mesh = new THREE.Mesh(geometry, groundMat);
  mesh.receiveShadow = true;
  mesh.castShadow = false;
  mesh.frustumCulled = false;
  mesh.position.set(0, 0, 0);
  scene.add(mesh);
  state.patch = mesh;
  state.patchBase = { baseX, baseZ, segments };
  state.lastGrowth = -1;
}

function updatePatch(growth) {
  if (!state.patch || !state.params) return;
  const g = clamp(growth, 0, 1);
  const pos = state.patch.geometry.attributes.position;
  const { baseX, baseZ } = state.patchBase;
  for (let i = 0; i < pos.count; i++) {
    pos.setY(i, craterHeightAt(baseX[i], baseZ[i], state.params, g));
  }
  pos.needsUpdate = true;
  state.patch.geometry.computeVertexNormals();
  state.patch.geometry.attributes.normal.needsUpdate = true;
  state.lastGrowth = g;
}

// ---------------------------------------------------------------------------
// Ejecta, flash, animation
// ---------------------------------------------------------------------------

function hideFlash() {
  flashLight.intensity = 0;
  flashRing.visible = false;
  flashRing.material.opacity = 0;
  flashCore.visible = false;
  flashCore.material.opacity = 0;
  state.flashOn = false;
}

function resetEjecta() {
  ejectaMesh.count = 0;
  for (const e of ejectaState) {
    e.spawned = false;
    e.settled = false;
  }
}

function initEjecta(p) {
  rng = mulberry32(0x51f15e ^ Math.round(p.energy) ^ Math.round(p.angleDeg * 97));
  ejectaMesh.count = MAX_EJECTA;
  for (let i = 0; i < MAX_EJECTA; i++) {
    const e = ejectaState[i];
    e.spawned = false;
    e.settled = false;
    e.delay = 0.02 + rng() * 0.16;
    e.size = (0.006 + rng() * 0.015) * clamp(Math.cbrt(p.b / 0.65), 0.5, 2.0);
    e.rot.set(rng() * Math.PI, rng() * Math.PI, rng() * Math.PI);
    e.spin.set((rng() - 0.5) * 7, (rng() - 0.5) * 7, (rng() - 0.5) * 7);
    e.pos.set(0, 0, 0);
    e.vel.set(0, 0, 0);
  }
  // Hide every instance until its spawn time.
  for (let i = 0; i < MAX_EJECTA; i++) {
    ejectaDummy.position.set(0, -10, 0);
    ejectaDummy.scale.setScalar(0);
    ejectaDummy.updateMatrix();
    ejectaMesh.setMatrixAt(i, ejectaDummy.matrix);
  }
  ejectaMesh.instanceMatrix.needsUpdate = true;
}

function spawnEjecta(e, t, p) {
  const g = growthAt(t);
  const a = p.a * g;
  const b = p.b * g;
  if (a < 0.03 || b < 0.03) return;
  const phi = rng() * Math.PI * 2;
  const rr = 1.02 + rng() * 0.14;
  const x = p.centerX * g + Math.cos(phi) * a * rr;
  const z = Math.sin(phi) * b * rr;
  const y = craterHeightAt(x, z, p, g) + 0.006;
  const base = Math.max(0.5, 1.0 * Math.sqrt(G * Math.max(p.depth, 0.05)));
  const radial = 0.55 + rng() * 1.05;
  const downBias = Math.sin(p.theta) * (0.35 + rng() * 0.65);
  const vy = base * (0.65 + rng() * 1.25);
  e.pos.set(x, y, z);
  e.vel.set(
    (Math.cos(phi) * radial + downBias * 0.65) * base,
    vy,
    Math.sin(phi) * radial * base,
  );
  e.spawned = true;
  e.settled = false;
}

function updateEjecta(dt, t, p) {
  for (let i = 0; i < MAX_EJECTA; i++) {
    const e = ejectaState[i];
    if (!e.spawned) {
      if (t >= e.delay) {
        spawnEjecta(e, t, p);
      }
      if (!e.spawned) {
        ejectaDummy.position.set(0, -10, 0);
        ejectaDummy.scale.setScalar(0);
        ejectaDummy.updateMatrix();
        ejectaMesh.setMatrixAt(i, ejectaDummy.matrix);
        continue;
      }
    }

    if (!e.settled) {
      e.vel.y -= G * dt;
      e.pos.addScaledVector(e.vel, dt);
      e.rot.x += e.spin.x * dt;
      e.rot.y += e.spin.y * dt;
      e.rot.z += e.spin.z * dt;
      const surface = craterHeightAt(e.pos.x, e.pos.z, p, 1);
      if (e.pos.y <= surface) {
        e.pos.y = surface;
        e.vel.set(0, 0, 0);
        e.settled = true;
      }
    }

    ejectaDummy.position.copy(e.pos);
    ejectaDummy.rotation.copy(e.rot);
    ejectaDummy.scale.setScalar(e.size);
    ejectaDummy.updateMatrix();
    ejectaMesh.setMatrixAt(i, ejectaDummy.matrix);
  }
  ejectaMesh.instanceMatrix.needsUpdate = true;
}

function updateFlash(t, p) {
  if (t > 0.40) {
    if (state.flashOn) hideFlash();
    return;
  }
  state.flashOn = true;
  const f = 1 - smoothstep(0, 0.34, t);
  flashLight.intensity = 46 * f * f;
  flashCore.visible = true;
  flashCore.material.opacity = 0.72 * f * f;
  flashCore.scale.setScalar(0.55 + 1.4 * (1 - f));

  const prog = clamp(t / 0.38, 0, 1);
  const ringRadius = 0.32 + (2.1 * p.b + 0.9) * prog;
  flashRing.visible = true;
  flashRing.scale.set(ringRadius, ringRadius, 1);
  flashRing.material.opacity = 0.55 * (1 - prog) * (1 - prog);
}

function clearSceneForIdle({ rebuildCamera = false } = {}) {
  state.phase = 'idle';
  state.t = 0;
  state.lastGrowth = -1;
  removePatch();
  resetEjecta();
  hideFlash();
  if (state.params) {
    placeSphereIdle(state.params);
    updateLabels(state.params);
  }
  if (rebuildCamera && state.params) frameCamera(state.params);
  setStatus('准备就绪');
}

function growthAt(t) {
  if (t <= 0) return 0;
  const u = clamp(t / GROWTH_DURATION, 0, 1);
  return 1 - Math.pow(1 - u, 3);
}

function beginImpact() {
  state.phase = 'impact';
  state.t = 0;
  state.lastGrowth = -1;
  initEjecta(state.params);
  updatePatch(0);
  sphere.position.copy(state.path.target);
  sphere.material.opacity = 1;
  sphere.visible = true;
  setStatus('撞击形成中…');
}

function launch() {
  const p = computeImpact(readInputs());
  state.params = p;
  clearSceneForIdle();
  buildPatch(p);
  updatePatch(0);
  placeSphereIdle(p);
  frameCamera(p);
  state.phase = 'falling';
  state.t = 0;
  state.lastGrowth = -1;
  updateLabels(p);
  setStatus('下落中…');
}

function resetScene() {
  if (!state.params) state.params = computeImpact(readInputs());
  clearSceneForIdle({ rebuildCamera: true });
  updateLabels(state.params);
}

function onSliderInput() {
  const p = computeImpact(readInputs());
  state.params = p;
  state.phase = 'idle';
  state.t = 0;
  state.lastGrowth = -1;
  removePatch();
  resetEjecta();
  hideFlash();
  placeSphereIdle(p);
  updateLabels(p);
  setStatus('准备就绪');
}

// ---------------------------------------------------------------------------
// Animation loop
// ---------------------------------------------------------------------------

const clock = new THREE.Clock();

function step(dt) {
  if (state.phase === 'falling') {
    state.t += dt;
    const u = clamp(state.t / FALL_DURATION, 0, 1);
    const eased = u * u * (3 - 2 * u);
    sphere.position.lerpVectors(state.path.start, state.path.target, eased);
    sphere.rotation.y += dt * 1.1;
    if (u >= 1) {
      beginImpact();
    }
    return;
  }

  if (state.phase === 'impact' || state.phase === 'settling') {
    state.t += dt;
    const t = state.t;
    const g = growthAt(t);
    if (g !== state.lastGrowth) updatePatch(g);

    // Let the impactor sink a little and fade into the forming crater.
    const fade = 1 - smoothstep(0.02, 0.25, t);
    if (fade > 0) {
      sphere.visible = true;
      sphere.material.opacity = fade;
      sphere.position.y = state.path.target.y - state.params.depth * 0.8 * g;
    } else {
      sphere.visible = false;
    }

    updateFlash(t, state.params);
    updateEjecta(dt, t, state.params);

    if (state.phase === 'impact' && t > 0.55) {
      state.phase = 'settling';
      setStatus('抛射物沉降中…');
    }
    if (t > 4.2) {
      state.phase = 'done';
      sphere.visible = false;
      setStatus('完成 · 最终地形');
    }
    return;
  }

  if (state.phase === 'done') {
    // Let any late ejecta settle for a short tail, then hold the final terrain.
    state.t += dt;
    if (state.t < 6.0) {
      updateEjecta(dt, state.t, state.params);
    }
  }
}

function animate() {
  requestAnimationFrame(animate);
  const dt = Math.min(clock.getDelta(), 0.045);
  step(dt);
  controls.update();
  renderer.render(scene, camera);
}

function resize() {
  const w = window.innerWidth;
  const h = window.innerHeight;
  camera.aspect = w / h;
  camera.updateProjectionMatrix();
  renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 2));
  renderer.setSize(w, h, false);
}

function applyQueryParams() {
  const q = new URLSearchParams(window.location.search);
  for (const key of ['radius', 'mass', 'angle', 'speed']) {
    if (q.has(key)) {
      const value = Number(q.get(key));
      if (Number.isFinite(value)) ui[key].value = String(value);
    }
  }
  const p = computeImpact(readInputs());
  state.params = p;
  updateLabels(p);
  placeSphereIdle(p);
  frameCamera(p);
  setStatus('准备就绪');

  if (q.get('final') === '1') {
    launch();
    state.phase = 'settling';
    state.t = 2.0;
    updatePatch(1);
    sphere.visible = false;
    hideFlash();
    setStatus('完成 · 最终地形');
    ejectaMesh.count = MAX_EJECTA;
    // Let the ejecta render at its final settled positions.
    for (const e of ejectaState) {
      e.spawned = true;
      e.settled = true;
      e.delay = 0;
    }
    // Put the debris slightly above the final surface; this path is only for
    // deterministic screenshots and quick inspection.
    const seed = mulberry32(1234);
    for (let i = 0; i < MAX_EJECTA; i++) {
      const phi = seed() * Math.PI * 2;
      const rr = 1.18 + seed() * 1.5;
      const x = Math.cos(phi) * state.params.a * rr;
      const z = Math.sin(phi) * state.params.b * rr;
      ejectaState[i].pos.set(x, craterHeightAt(x, z, state.params, 1) + 0.01, z);
      ejectaState[i].size *= 0.8;
    }
    updateEjecta(0, 6.0, state.params);
  } else if (q.get('auto') === '1') {
    setTimeout(launch, 450);
  }
}

ui.launch.addEventListener('click', launch);
ui.reset.addEventListener('click', resetScene);
for (const el of [ui.radius, ui.mass, ui.angle, ui.speed]) {
  el.addEventListener('input', onSliderInput);
}
window.addEventListener('resize', resize);

// Expose a small test hook for headless verification.
window.__impactDemo = {
  launch,
  reset: resetScene,
  state,
  read: () => computeImpact(readInputs()),
};

applyQueryParams();
animate();
