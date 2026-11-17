// 공정 3D — MES가 받은 실제 라인 이벤트(SSE /api/stream)로 움직이는 3D 라인
// 배치·치수는 팀 3D 시뮬레이션(웨이퍼 라인 3D)의 값 그대로 (단위 mm). 원판은 스티커 v0.2 모양 Ø40.
(function () {
"use strict";
const stage = $("#stage");

/* ───────── 장면 ───────── */
// 화질: 보통 / 가볍게 (느린 PC면 처음 몇 초 재 보고 자동으로 가볍게)
let lite = false; try { lite = localStorage.getItem("line3d.lite") === "1"; } catch {}
const renderer = new THREE.WebGLRenderer({ antialias: !lite, powerPreference: "high-performance" });
renderer.setPixelRatio(lite ? 1 : Math.min(window.devicePixelRatio, 1.5));
renderer.shadowMap.enabled = !lite;
renderer.shadowMap.type = THREE.PCFShadowMap;
stage.insertBefore(renderer.domElement, stage.firstChild);
const scene = new THREE.Scene();
scene.background = new THREE.Color(0xeef2f6);
scene.fog = new THREE.Fog(0xeef2f6, 2200, 4200);
const camera = new THREE.PerspectiveCamera(38, 1, 5, 8000);
const controls = new THREE.OrbitControls(camera, renderer.domElement);
controls.enableDamping = true; controls.maxPolarAngle = Math.PI * 0.49;
scene.add(new THREE.HemisphereLight(0xffffff, 0xb8c2cc, 0.85));
const sun = new THREE.DirectionalLight(0xffffff, 0.75);
sun.position.set(300, 1000, 600); sun.castShadow = true; sun.shadow.mapSize.set(1024, 1024);
Object.assign(sun.shadow.camera, { left: -1000, right: 1000, top: 1000, bottom: -1000, near: 10, far: 2600 });
sun.shadow.bias = -0.0005;
scene.add(sun);

const M = (c, o = {}) => new THREE.MeshStandardMaterial(Object.assign({ color: c, roughness: 0.7, metalness: 0.08 }, o));
function box(w, h, d, mat, x, y, z, parent) { const m = new THREE.Mesh(new THREE.BoxGeometry(w, h, d), mat); m.position.set(x, y, z); m.castShadow = m.receiveShadow = true; (parent || scene).add(m); return m; }
function cyl(r, h, mat, x, y, z, parent, seg) { const m = new THREE.Mesh(new THREE.CylinderGeometry(r, r, h, seg || 32), mat); m.position.set(x, y, z); m.castShadow = m.receiveShadow = true; (parent || scene).add(m); return m; }

const floor = new THREE.Mesh(new THREE.PlaneGeometry(5000, 5000), M(0xe6ebf0, { roughness: 1 }));
floor.rotation.x = -Math.PI / 2; floor.receiveShadow = true; scene.add(floor);
const grid = new THREE.GridHelper(5000, 100, 0xcfd7e0, 0xdde3ea); grid.position.y = 0.5; scene.add(grid);

/* ───────── 배치 (팀 3D 값) ───────── */
const MAIN = { x0: -500, x1: 280, z: 0, top: 120, w: 70 };
const STOP_X = 262, CAM_X = -140, GATE_X = STOP_X - 48;
const AUX = { x0: 220, x1: -280, z: 300, top: 100, w: 58 };
const INFEED_X = 195, MARK_X = -20, BIN_X = -330;
const ROBOT = { x: 330, z: 140 };
const WR = 20;                                   // 원판 반지름 (Ø40)
const STAND_H = 100, PAL_Y = STAND_H + 4;        // 도크 받침 높이, 팔레트 바닥판 중심
// 도크 위치와 AGV가 들어오는 방향(dir: 도크 → AGV 쪽)
const DOCKS = {
  A: { x: 450, z: 60, dir: [1, 0], kind: "LINE" }, B: { x: 450, z: 220, dir: [1, 0], kind: "LINE" },
  S1: { x: 700, z: 470, dir: [0, -1], kind: "SPARE" }, S2: { x: 850, z: 470, dir: [0, -1], kind: "SPARE" },
  OUT: { x: 780, z: -230, dir: [0, 1], kind: "OUT" },
};
const PARK = { x: 640, z: 140 };
const SLOT_OFF = [[-26, -26], [26, -26], [-26, 26], [26, 26]];   // 팔레트 칸 1~4

function conveyor(x0, x1, z, top, w, beltColor, frameColor) {
  const len = Math.abs(x1 - x0), cx = (x0 + x1) / 2;
  box(len, 8, w, M(beltColor, { roughness: 0.95 }), cx, top - 4, z);
  box(len, 26, 6, M(frameColor, { metalness: 0.3 }), cx, top - 12, z - w / 2 - 3);
  box(len, 26, 6, M(frameColor, { metalness: 0.3 }), cx, top - 12, z + w / 2 + 3);
  for (const lx of [x0, x1, cx]) { box(14, top - 20, 14, M(0x8d99a5), lx, (top - 20) / 2, z - w / 2 + 4); box(14, top - 20, 14, M(0x8d99a5), lx, (top - 20) / 2, z + w / 2 - 4); }
  for (const rx of [Math.min(x0, x1) + 8, Math.max(x0, x1) - 8]) { const r = cyl(9, w + 4, M(0xb4bec8, { metalness: 0.6 }), rx, top - 8, z); r.rotation.x = Math.PI / 2; }
}
conveyor(MAIN.x0, MAIN.x1, MAIN.z, MAIN.top, MAIN.w, 0x3f8f63, 0xc3ccd5);
conveyor(AUX.x0, AUX.x1, AUX.z, AUX.top, AUX.w, 0x3a4048, 0xb08a5c);
box(10, 22, MAIN.w, M(0xf2c14e), STOP_X + 26, MAIN.top + 8, 0);                       // 스토퍼
const gate = box(6, 26, MAIN.w + 6, M(0xe08a2e), GATE_X + 26, MAIN.top + 13, 0);      // 게이트
// 검사 터널 + 카메라 + 링 조명
box(90, 4, MAIN.w + 30, M(0x5b6770), CAM_X, MAIN.top + 80, 0);
box(90, 80, 4, M(0x5b6770, { transparent: true, opacity: 0.55 }), CAM_X, MAIN.top + 40, -(MAIN.w / 2 + 15));
box(90, 80, 4, M(0x5b6770, { transparent: true, opacity: 0.35 }), CAM_X, MAIN.top + 40, MAIN.w / 2 + 15);
box(26, 30, 26, M(0x2b3238), CAM_X, MAIN.top + 100, 0);
const ring = new THREE.Mesh(new THREE.TorusGeometry(24, 3, 8, 32), M(0xffffff, { emissive: 0x000000 }));
ring.rotation.x = Math.PI / 2; ring.position.set(CAM_X, MAIN.top + 76, 0); scene.add(ring);
const camFlash = new THREE.PointLight(0x9fe8ff, 0, 300); camFlash.position.set(CAM_X, MAIN.top + 66, 0); scene.add(camFlash);
for (const [x, z, t, w] of [[MAIN.x0 + 70, 0, MAIN.top, MAIN.w], [STOP_X - 10, 0, MAIN.top, MAIN.w], [INFEED_X, AUX.z, AUX.top, AUX.w], [MARK_X - 30, AUX.z, AUX.top, AUX.w]])
  box(8, 14, 8, M(0xd33a2c), x, t + 6, z - w / 2 - 10);
// 매거진 + 밀대
const MAG_X = MAIN.x0 + 30;
const magTube = new THREE.Mesh(new THREE.CylinderGeometry(WR + 4, WR + 4, 80, 32, 1, true), M(0x7fc4f0, { transparent: true, opacity: 0.25, side: THREE.DoubleSide }));
magTube.position.set(MAG_X, MAIN.top + 45, 0); scene.add(magTube);
const magStack = []; for (let i = 0; i < 7; i++) magStack.push(cyl(WR, 2.4, M(0xd5dce4), MAG_X, MAIN.top + 6 + i * 3.4, 0, null, 40));
const pusher = box(40, 4, 22, M(0xc0c8cd, { metalness: 0.5 }), MAG_X - 52, MAIN.top + 2, 0);
// 보조 벨트: 고정 집게 + XY 플로터 + 마킹 카메라 + 수거함
const clampL = box(34, 14, 8, M(0xf2c14e), MARK_X, AUX.top + 7, AUX.z - AUX.w / 2 - 12);
const clampR = box(34, 14, 8, M(0xf2c14e), MARK_X, AUX.top + 7, AUX.z + AUX.w / 2 + 12);
const RAIL_Y = AUX.top + 90;
for (const dz of [-58, 58]) {
  box(4, 90, 4, M(0x7d8a94), MARK_X - 64, AUX.top + 45, AUX.z + dz); box(4, 90, 4, M(0x7d8a94), MARK_X + 64, AUX.top + 45, AUX.z + dz);
  box(132, 6, 6, M(0x9aa6b0, { metalness: 0.5 }), MARK_X, RAIL_Y, AUX.z + dz);
}
const bridgeBar = box(10, 8, 122, M(0xb0bac3, { metalness: 0.5 }), MARK_X, RAIL_Y + 6, AUX.z);
const carriage = box(18, 16, 18, M(0x3b454d), MARK_X, RAIL_Y, AUX.z);
const PEN_UP = RAIL_Y - 24, PEN_DOWN = AUX.top + 3 + 23;
const pen = cyl(2.5, 46, M(0x1f5fd0), MARK_X, PEN_UP, AUX.z, null, 12);
box(18, 18, 18, M(0x2b3238), MARK_X + 72, AUX.top + 120, AUX.z);
const markFlash = new THREE.PointLight(0xffe6a8, 0, 240); markFlash.position.set(MARK_X, AUX.top + 60, AUX.z); scene.add(markFlash);
const bin = new THREE.Mesh(new THREE.BoxGeometry(80, 50, 90), M(0xc0504a, { transparent: true, opacity: 0.8 })); bin.position.set(BIN_X, 25, AUX.z); scene.add(bin);
// 도크 받침
for (const [k, d] of Object.entries(DOCKS)) {
  const col = d.kind === "LINE" ? 0x8fa0b0 : d.kind === "OUT" ? 0xb3a3d6 : 0xb9c4cf;
  box(120, STAND_H, 120, M(col), d.x, STAND_H / 2, d.z);
  const tag = box(120, 2, 120, M(d.kind === "LINE" ? 0x0b8f88 : d.kind === "OUT" ? 0x7a5cc7 : 0x9aa6b2), d.x, STAND_H + 0.5, d.z); tag.receiveShadow = true;
}

/* ───────── 로봇 (myCobot 280, 팀 3D의 역기구학) ───────── */
const R = { L1: 125, L2: 115, H: 131, G: 42 };
cyl(32, 20, M(0xe9edf0), ROBOT.x, 10, ROBOT.z);
cyl(24, R.H - 20, M(0xf6f7f8), ROBOT.x, 10 + (R.H - 20) / 2, ROBOT.z);
const linkMat = M(0xf6f7f8, { roughness: 0.5 }), jointMat = M(0x2b2f33);
const link1 = cyl(15, 1, linkMat, 0, 0, 0), link2 = cyl(13, 1, linkMat, 0, 0, 0), toolLink = cyl(10, 1, M(0x2b2f33), 0, 0, 0);
const jS = cyl(19, 30, jointMat, 0, 0, 0), jE = cyl(17, 28, jointMat, 0, 0, 0), jW = cyl(14, 24, jointMat, 0, 0, 0);
const fingerA = box(4, 18, 16, M(0x2b2f33), 0, 0, 0), fingerB = box(4, 18, 16, M(0x2b2f33), 0, 0, 0);
const HOME = new THREE.Vector3(ROBOT.x - 60, MAIN.top + 120, ROBOT.z - 50);
const tip = HOME.clone(); let grip = 1;
const UP = new THREE.Vector3(0, 1, 0);
function placeBetween(mesh, a, b) { const d = new THREE.Vector3().subVectors(b, a); const L = d.length(); mesh.scale.set(1, L, 1); mesh.position.copy(a).addScaledVector(d, 0.5); mesh.quaternion.setFromUnitVectors(UP, d.normalize()); }
function solveRobot() {
  const S = new THREE.Vector3(ROBOT.x, R.H, ROBOT.z), W = tip.clone().add(new THREE.Vector3(0, R.G, 0));
  const hx = W.x - S.x, hz = W.z - S.z, r = Math.max(1, Math.hypot(hx, hz)), h = W.y - S.y;
  let d = Math.hypot(r, h); d = Math.min(d, R.L1 + R.L2 - 0.5);
  const a1 = Math.atan2(h, r) + Math.acos(Math.min(1, (R.L1 * R.L1 + d * d - R.L2 * R.L2) / (2 * R.L1 * d)));
  const hd = new THREE.Vector3(hx / r, 0, hz / r);
  const E = S.clone().addScaledVector(hd, R.L1 * Math.cos(a1)).add(new THREE.Vector3(0, R.L1 * Math.sin(a1), 0));
  const Wr = E.clone().add(new THREE.Vector3().subVectors(W, E).setLength(R.L2));
  placeBetween(link1, S, E); placeBetween(link2, E, Wr); placeBetween(toolLink, Wr, tip.clone().add(new THREE.Vector3(0, 10, 0)));
  for (const [j, p] of [[jS, S], [jE, E], [jW, Wr]]) { j.position.copy(p); j.quaternion.setFromUnitVectors(UP, new THREE.Vector3(-hd.z, 0, hd.x)); }
  const side = new THREE.Vector3(-hd.z, 0, hd.x), off = 4 + grip * (WR - 4);
  fingerA.position.copy(tip).addScaledVector(side, off).add(new THREE.Vector3(0, 4, 0));
  fingerB.position.copy(tip).addScaledVector(side, -off).add(new THREE.Vector3(0, 4, 0));
  const yaw = Math.atan2(side.x, side.z); fingerA.rotation.set(0, yaw, 0); fingerB.rotation.set(0, yaw, 0);
}

/* ───────── AGV ───────── */
const agv = new THREE.Group(); scene.add(agv);
box(130, 36, 96, M(0xf0a43a), 0, 28, 0, agv); box(40, 30, 96, M(0x3b454d), -40, 60, 0, agv);
box(20, 6, 20, M(0x2fd06e, { emissive: 0x115522 }), 30, 49, 0, agv);
for (const [wx, wz] of [[-45, -50], [45, -50], [-45, 50], [45, 50]]) { const w = cyl(12, 10, M(0x2a2f33), wx, 12, wz, agv); w.rotation.x = Math.PI / 2; }
const forkG = new THREE.Group(); agv.add(forkG);
box(80, 4, 14, M(0xbfc7cc, { metalness: 0.6 }), -90, 0, -28, forkG); box(80, 4, 14, M(0xbfc7cc, { metalness: 0.6 }), -90, 0, 28, forkG);
let forkH = 60; forkG.position.y = forkH;
agv.position.set(PARK.x, 0, PARK.z);
let agvCarry = null, agvAt = null, agvNear = false;
function setFork(h) { forkH = h; forkG.position.y = h; }

/* ───────── 원판 (스티커 v0.2 텍스처) ───────── */
const TEX = 256;
function drawWaferTex(ctx, w) {
  const S = TEX, k = S / 40, c = S / 2, X = (mm) => c + mm * k;
  ctx.clearRect(0, 0, S, S);
  const g = ctx.createRadialGradient(S * 0.38, S * 0.32, S * 0.05, c, c, c);
  g.addColorStop(0, "#fbfcfe"); g.addColorStop(0.6, "#dfe5ec"); g.addColorStop(1, "#c3ccd7");
  ctx.fillStyle = g; ctx.beginPath(); ctx.arc(c, c, c, 0, Math.PI * 2); ctx.fill();
  ctx.fillStyle = "#8a96a3"; ctx.beginPath(); ctx.moveTo(X(-1.8), 0); ctx.lineTo(c, X(-18.2)); ctx.lineTo(X(1.8), 0); ctx.fill();   // 노치
  ctx.fillStyle = "#fff"; ctx.fillRect(X(-12.5), X(-12.5), 25 * k, 25 * k);
  ctx.fillStyle = "#111"; ctx.strokeStyle = "#111"; ctx.lineWidth = 0.4 * k;
  ctx.beginPath(); ctx.arc(X(-10.6), X(-10.6), 0.7 * k, 0, Math.PI * 2); ctx.stroke();
  for (const [x, y] of [[10.6, -10.6], [-10.6, 10.6]]) { ctx.beginPath(); ctx.arc(X(x), X(y), 0.75 * k, 0, Math.PI * 2); ctx.fill(); }
  const dies = {}; (w.dies || []).forEach((x) => (dies[x.die] = x));
  for (const [name, [cx, cy]] of Object.entries(DIE_POS)) {
    const x = dies[name], ng = x && x.status === "NG";
    // 불량은 실제 스티커에 원래 그려져 있음 → 검사 전에도 모양은 보이게 (w.truth), 빨간 표시는 검사 후에만
    const ty = ng ? x.type : w.truth ? w.truth[name] : null;
    if (ng) { ctx.fillStyle = "#fdeaea"; ctx.fillRect(X(cx - DIE_HALF), X(cy - DIE_HALF), DIE_HALF * 2 * k, DIE_HALF * 2 * k); }
    ctx.strokeStyle = ng ? "#d9363e" : "#b8c2cd"; ctx.lineWidth = (ng ? 0.5 : 0.2) * k;
    ctx.strokeRect(X(cx - DIE_HALF), X(cy - DIE_HALF), DIE_HALF * 2 * k, DIE_HALF * 2 * k);
    ctx.fillStyle = ctx.strokeStyle = "#26303c"; ctx.lineWidth = 0.42 * k; ctx.lineJoin = "round";
    for (const s of dieShapes(ty)) {
      if (s.k === "rect") ctx.fillRect(X(cx + s.x), X(cy + s.y), s.w * k, s.h * k);
      else { ctx.beginPath(); s.pts.forEach(([a, b], i) => (i ? ctx.lineTo : ctx.moveTo).call(ctx, X(cx + a), X(cy + b))); ctx.stroke(); }
    }
    if (ng) {
      const off = DEFECT_OFF[x.type] || [0, 0];
      const px = x.x_mm != null ? x.x_mm : cx + off[0], py = x.y_mm != null ? -x.y_mm : cy + off[1];
      ctx.strokeStyle = "#ff2d35"; ctx.lineWidth = 0.45 * k; ctx.beginPath(); ctx.arc(X(px), X(py), 1.4 * k, 0, Math.PI * 2); ctx.stroke();
    }
  }
  for (const m of w.marks || []) {
    ctx.fillStyle = m.inside === false ? "#ff8a00" : "#1a2a6c";
    ctx.beginPath(); ctx.arc(X(m.x), X(m.y), 0.85 * k, 0, Math.PI * 2); ctx.fill();
  }
  if (w.no != null) {
    ctx.fillStyle = "#111"; ctx.font = `800 ${1.9 * k}px monospace`; ctx.textAlign = "center"; ctx.textBaseline = "alphabetic";
    ctx.fillText(String(w.no).padStart(2, "0"), X(-4.4), X(11.7));
    dotBits(w.no).forEach((b, i) => { ctx.fillStyle = b ? "#111" : "#fff"; ctx.fillRect(X(-0.2 + i * 1.15), X(10.5), 0.9 * k, 0.9 * k); ctx.strokeStyle = "#111"; ctx.lineWidth = 0.12 * k; ctx.strokeRect(X(-0.2 + i * 1.15), X(10.5), 0.9 * k, 0.9 * k); });
  }
}
const edgeMat = M(0xaab4bf, { metalness: 0.4, roughness: 0.4 });
let anonSeq = 0;
function makeWafer(no) {
  const cv = document.createElement("canvas"); cv.width = cv.height = TEX;
  const w = { key: "w" + ++anonSeq, no: no ?? null, dies: [], marks: [], result: null, canvas: cv, ctx: cv.getContext("2d") };
  w.tex = new THREE.CanvasTexture(cv); w.tex.anisotropy = 2;
  const g = new THREE.Group();
  const body = new THREE.Mesh(new THREE.CylinderGeometry(WR, WR, 1.6, 48), edgeMat); body.castShadow = true; body.receiveShadow = true; g.add(body);
  const top = new THREE.Mesh(new THREE.CircleGeometry(WR, 64), new THREE.MeshLambertMaterial({ map: w.tex, color: 0xd2d6db }));
  top.rotation.x = -Math.PI / 2; top.position.y = 0.81; top.receiveShadow = true; g.add(top);
  w.g = g; scene.add(g);
  redraw(w); return w;
}
function redraw(w) { drawWaferTex(w.ctx, w); w.tex.needsUpdate = true; }
function setInfo(w, d) {   // 서버 DiscDto 또는 INSPECTED payload
  if (!d) return;
  if (d.disc != null) w.no = d.disc;
  if (d.result) w.result = d.result;
  if (d.dies) w.dies = d.dies.map((x) => ({ die: x.die, status: x.status, type: x.type,
    x_mm: x.x_mm ?? (x.center_mm ? x.center_mm[0] : null), y_mm: x.y_mm ?? (x.center_mm ? x.center_mm[1] : null) }));
  if (d.marks) w.marks = d.marks.filter((m) => !m.skipped && m.x_mm != null).map((m) => ({ x: m.x_mm, y: -m.y_mm, inside: m.inside }));
  redraw(w);
}
function disposeWafer(w) { if (w.g.parent) w.g.parent.remove(w.g); w.tex.dispose(); }

/* ───────── 팔레트 ───────── */
const palletMat = M(0x4f7cc9), ringMat = M(0xe3e9ef);
function makePallet(code) {
  const g = new THREE.Group();
  box(110, 8, 110, palletMat, 0, 0, 0, g);
  box(110, 8, 4, palletMat, 0, 8, -53, g); box(110, 8, 4, palletMat, 0, 8, 53, g);
  box(4, 8, 110, palletMat, -53, 8, 0, g); box(4, 8, 110, palletMat, 53, 8, 0, g);
  for (const [sx, sz] of SLOT_OFF) { const r = new THREE.Mesh(new THREE.RingGeometry(WR + 0.5, WR + 2.5, 40), ringMat); r.rotation.x = -Math.PI / 2; r.position.set(sx, 4.2, sz); g.add(r); }
  scene.add(g);
  return { code, g, slots: [null, null, null, null], dock: null };
}
const pallets = {};           // 코드 → {g, slots[], dock}
const dockPal = {};           // 도크 → 팔레트 코드
function palletAt(dock) { const c = dockPal[dock]; return c ? pallets[c] : null; }
function dockPos(k) { const d = DOCKS[k]; return d ? new THREE.Vector3(d.x, PAL_Y, d.z) : null; }
function seatPallet(p, dock) {
  for (const [k, c] of Object.entries(dockPal)) if (c === p.code) delete dockPal[k];
  p.dock = dock; if (dock) { dockPal[dock] = p.code; p.g.position.copy(dockPos(dock)); p.g.rotation.set(0, 0, 0); p.g.visible = true; }
}
function slotWorld(p, i) { return p.g.localToWorld(new THREE.Vector3(SLOT_OFF[i][0], 5.2, SLOT_OFF[i][1])); }
function putInSlot(p, i, w) { if (p.slots[i] && p.slots[i] !== w) disposeWafer(p.slots[i]); p.slots[i] = w; p.g.add(w.g); w.g.position.set(SLOT_OFF[i][0], 5.2, SLOT_OFF[i][1]); w.g.rotation.set(0, 0, 0); }

/* ───────── 애니메이션 도구 (실시간, 밀리면 빨리) ───────── */
const ease = (k) => (k < 0.5 ? 2 * k * k : 1 - Math.pow(-2 * k + 2, 2) / 2);
const frameHooks = new Set();
function tween(ms, fn) {
  return new Promise((res) => {
    const t0 = performance.now(); ms = Math.max(1, ms);
    const hook = (now) => { const k = Math.min(1, (now - t0) / ms); fn(ease(k), k); if (k >= 1) { frameHooks.delete(hook); res(); } };
    frameHooks.add(hook); hook(t0);
  });
}
const wait = (ms) => tween(ms, () => {});
const lanes = {}, pend = {};
function lane(name, fn) {   // 장치마다 한 줄 대기열: 같은 장치 동작은 순서대로
  pend[name] = (pend[name] || 0) + 1;
  lanes[name] = (lanes[name] || Promise.resolve()).then(fn).catch((e) => console.error(name, e)).finally(() => pend[name]--);
  return lanes[name];
}
const sp = (name) => (pend[name] > 3 ? 0.15 : pend[name] > 1 ? 0.45 : 0.75);   // 대기열이 길면 동작 시간 줄임
function flash(light, peak, isCam) { light.intensity = peak; if (isCam) ring.material.emissive.setHex(0x6fdcff); setTimeout(() => { light.intensity = 0; ring.material.emissive.setHex(0); }, 160); }
function moveObj(o, to, ms) { const from = o.position.clone(); return tween(ms, (e) => o.position.lerpVectors(from, to, e)); }
async function moveTip(to, ms, carry) { const from = tip.clone(); await tween(ms, (e) => { tip.lerpVectors(from, to, e); if (carry) carry.g.position.set(tip.x, tip.y - 2, tip.z); }); }

/* ───────── 원판 추적 (화면 안) ───────── */
const anon = [];          // 투입됐지만 아직 번호 모르는 원판 (먼저 들어온 순)
const live = new Map();   // 번호 → 원판 (라인 위)
let carried = null, follow = null, lastNo = null;
const discCache = new Map();
async function fetchDisc(no) { try { const r = await api("/api/discs/" + no); if (r.ok) { discCache.set(no, r.disc); return r.disc; } } catch {} return null; }
function ensureWafer(no, where) {   // 화면을 중간에 연 경우 등: 없는 원판을 그 자리에 만들어 줌
  let w = live.get(no);
  if (w) return w;
  w = makeWafer(no); live.set(no, w);
  if (where === "station") w.g.position.set(STOP_X, MAIN.top + 1, 0);
  else if (where === "aux") w.g.position.set(INFEED_X, AUX.top + 1, AUX.z);
  else w.g.position.set(GATE_X, MAIN.top + 1, 0);
  fetchDisc(no).then((d) => d && setInfo(w, d));
  return w;
}

/* ───────── 이벤트 → 동작 ───────── */
const robotJob = {};   // 로봇이 지금 옮기는 원판의 목적지
function onEvent(m) {
  const p = m.payload || {}, no = m.disc ?? p.disc ?? null;
  switch (m.name) {
    case "EXIT_IR": {   // 매거진에서 한 장 밀려 나옴 (번호는 아직 모름)
      const w = makeWafer(null); w.g.position.set(MAG_X, MAIN.top + 1, 0); anon.push(w);
      lane("feed", async () => {
        const s = sp("feed");
        await tween(400 * s, (e) => (pusher.position.x = MAG_X - 52 + e * 34));
        const idx = Math.max(0, anon.indexOf(w));
        await moveObj(w.g, new THREE.Vector3(CAM_X - 70 - idx * 46, MAIN.top + 1, 0), 900 * s);
        tween(300 * s, (e) => (pusher.position.x = MAG_X - 18 - e * 34));
      });
      act("feeder", "한 장 투입");
      break;
    }
    case "INSPECTED": case "INSPECT_FAIL": {
      let w = anon.shift();
      if (!w) { w = makeWafer(no); w.g.position.set(CAM_X - 70, MAIN.top + 1, 0); }
      const old = live.get(no); if (old && old !== w) { live.delete(no); }
      w.no = no; live.set(no, w);
      lane("belt", async () => {
        const s = sp("belt");
        await moveObj(w.g, new THREE.Vector3(CAM_X, MAIN.top + 1, 0), 500 * s);
        flash(camFlash, 2.2, true);
        setInfo(w, m.name === "INSPECTED" ? { disc: no, result: p.result, dies: p.dies } : { disc: no, result: "UNKNOWN" });
        if (p.angle_deg != null) w.g.rotation.y = (p.angle_deg * Math.PI) / 180;
        await moveObj(w.g, new THREE.Vector3(GATE_X, MAIN.top + 1, 0), 900 * s);
      });
      lastNo = no; showDisc(no, 400);
      act("inspect", m.name === "INSPECTED" ? `${no}번 → ${p.result}` : `${no}번 판독 실패`, p.result === "NG" ? "ng" : p.result === "OK" ? "ok" : "w");
      break;
    }
    case "GATE_OPENED": {
      const w = no != null ? live.get(no) : null;
      lane("belt", async () => {
        const s = sp("belt");
        await tween(250 * s, (e) => (gate.position.y = MAIN.top + 13 + e * 40));
        if (w) await moveObj(w.g, new THREE.Vector3(STOP_X, MAIN.top + 1, 0), 700 * s);
        tween(250 * s, (e) => (gate.position.y = MAIN.top + 53 - e * 40));
      });
      act("gate", `${no ?? ""}번 통과`);
      break;
    }
    case "STATION_ARRIVED": {
      const w = ensureWafer(no, "station");
      lane("belt", async () => { if (p.angle_deg != null) { const r0 = w.g.rotation.y, r1 = (p.angle_deg * Math.PI) / 180; await tween(300, (e) => (w.g.rotation.y = r0 + (r1 - r0) * e)); } });
      break;
    }
    // ── 로봇 ──
    case "PICK_OK": case "PICK_NG": {
      const ok = m.name === "PICK_OK";
      robotJob[no] = ok ? { kind: "slot", dock: p.dock, pallet: p.pallet, slot: p.slot } : { kind: "aux" };
      const w = ensureWafer(no, "station");
      const beltDone = lanes.belt;
      lane("robot", async () => {
        await beltDone;   // 받침에 도착한 뒤
        const s = sp("robot"), at = new THREE.Vector3(STOP_X, MAIN.top + 3, 0);
        await moveTip(at.clone().add(new THREE.Vector3(0, 60, 0)), 700 * s);
        await moveTip(at, 350 * s);
      });
      act("robot", ok ? `${no}번 집기 → ${p.dock || ""} ${p.slot || ""}번 칸` : `${no}번 집기 → 보조 벨트(NG)`, ok ? "ok" : "ng");
      break;
    }
    case "GRIPPED": {
      const w = live.get(no);
      lane("robot", async () => { await tween(220 * sp("robot"), (e) => (grip = 1 - e)); carried = w; });
      break;
    }
    case "LIFTED": {
      if (m.equip === "agv") break;
      lane("robot", async () => { if (carried) await moveTip(tip.clone().add(new THREE.Vector3(0, 70, 0)), 400 * sp("robot"), carried); });
      break;
    }
    case "CLEAR_STATION": {
      const job = robotJob[no] || { kind: "aux" };
      lane("robot", async () => {
        const w = carried, s = sp("robot");
        const dest = destOf(job);
        const above = dest.clone().add(new THREE.Vector3(0, 70, 0)), from = tip.clone(), r0 = w ? w.g.rotation.y : 0;
        await tween(1000 * s, (e) => { tip.lerpVectors(from, above, e); if (w) { w.g.position.set(tip.x, tip.y - 2, tip.z); if (job.kind === "slot") w.g.rotation.y = r0 * (1 - e); } });
      });
      act("robot", job.kind === "slot" ? `${no}번 → 팔레트로 이동` : `${no}번 → NG 투입부로 이동`);
      break;
    }
    case "RELEASED": {
      const job = robotJob[no] || { kind: "aux" };
      lane("robot", async () => {
        const w = carried, s = sp("robot"), dest = destOf(job);
        await moveTip(dest.clone().add(new THREE.Vector3(0, 2, 0)), 380 * s, w);
        await tween(200 * s, (e) => (grip = e));
        carried = null;
        if (w && job.kind === "slot") { const pal = palOf(job); if (pal) putInSlot(pal, job.slot - 1, w); else w.g.position.copy(dest); live.delete(no); }
        else if (w) w.g.position.copy(dest);
        await moveTip(tip.clone().add(new THREE.Vector3(0, 60, 0)), 300 * s);
      });
      break;
    }
    case "SLOT_VERIFIED": case "CLEAR_AUX":
      lane("robot", async () => { await moveTip(HOME, 600 * sp("robot")); });
      if (m.name === "SLOT_VERIFIED") { act("robot", `${no}번 ${p.dock} ${p.slot}번 칸 확인`, "ok"); setSlot(p.dock, p.slot, no); }
      else act("robot", "보조 벨트 비움 확인");
      delete robotJob[no];
      break;
    case "PALLET_FULL": act("robot", `팔레트 ${p.pallet || ""}@${p.dock} 가득 → AGV 호출`, "w"); break;
    case "PALLET_PRESENT": case "PALLET_RETURNED": case "PALLET_REMOVED": syncPallets(400); break;
    // ── 보조 벨트·마킹 ──
    case "AUX_AT_MARK": {
      const w = ensureWafer(no, "aux");
      const robotDone = lanes.robot;   // 로봇이 내려놓은 뒤 (이 이벤트 시점까지의 동작만 기다림)
      lane("aux", async () => {
        await robotDone;
        const s = sp("aux");
        await moveObj(w.g, new THREE.Vector3(MARK_X, AUX.top + 1, AUX.z), 900 * s);
        const o0 = AUX.w / 2 + 12, o1 = WR + 4;
        await tween(300 * s, (e) => { const o = o0 + (o1 - o0) * e; clampL.position.z = AUX.z - o; clampR.position.z = AUX.z + o; });
      });
      act("marking", `${no}번 고정`);
      break;
    }
    case "MARK_MEASURED": lane("aux", async () => { flash(markFlash, 2, false); await wait(200 * sp("aux")); }); act("marking", `${no}번 자세 측정`); break;
    case "MARK_DOT": {
      const w = live.get(no);
      lane("aux", async () => {
        if (!w) return;
        const s = sp("aux");
        const local = new THREE.Vector3(p.x_mm ?? 0, 0, -(p.y_mm ?? 0)), world = w.g.localToWorld(local.clone());
        const bx = bridgeBar.position.x, cz = carriage.position.z;
        await tween(450 * s, (e) => { const X = bx + (world.x - bx) * e, Z = cz + (world.z - cz) * e; bridgeBar.position.x = X; carriage.position.set(X, RAIL_Y, Z); pen.position.set(X, PEN_UP, Z); });
        await tween(180 * s, (e) => (pen.position.y = PEN_UP - e * (PEN_UP - PEN_DOWN)));
        w.marks.push({ x: p.x_mm ?? 0, y: -(p.y_mm ?? 0), inside: true }); redraw(w);
        await tween(180 * s, (e) => (pen.position.y = PEN_DOWN + e * (PEN_UP - PEN_DOWN)));
      });
      act("marking", `${no}번 ${p.die} 점 찍기`);
      break;
    }
    case "MARK_RESULT": {   // R1 방식: CAM2가 다이 하나씩 확인한 결과
      const w = live.get(no);
      lane("aux", async () => { flash(markFlash, 2, false); await wait(150 * sp("aux")); if (w) fetchDisc(no).then((d) => d && setInfo(w, d)); });
      lastNo = no; showDisc(no, 500);
      act("marking", `${no}번 ${p.die} 마킹 ${p.result === "OK" ? "확인" : "다이 밖"}`, p.result === "OK" ? "ok" : "w");
      break;
    }
    case "MARK_VERIFIED": case "MARK_SKIPPED": {
      const w = live.get(no);
      lane("aux", async () => {
        const s = sp("aux");
        flash(markFlash, 2, false);
        const bx = bridgeBar.position.x, cz = carriage.position.z;
        await tween(350 * s, (e) => { const X = bx + (MARK_X - bx) * e, Z = cz + (AUX.z - cz) * e; bridgeBar.position.x = X; carriage.position.set(X, RAIL_Y, Z); pen.position.set(X, PEN_UP, Z); });
        const o0 = WR + 4, o1 = AUX.w / 2 + 12;
        await tween(250 * s, (e) => { const o = o0 + (o1 - o0) * e; clampL.position.z = AUX.z - o; clampR.position.z = AUX.z + o; });
        if (w) fetchDisc(no).then((d) => d && setInfo(w, d));
      });
      lastNo = no; showDisc(no, 600);
      act("marking", m.name === "MARK_VERIFIED" ? `${no}번 마킹 검증 완료` : `${no}번 마킹 건너뜀`, m.name === "MARK_VERIFIED" ? "ok" : "w");
      break;
    }
    case "AUX_EMPTY": {
      const w = live.get(no);
      lane("aux", async () => {
        if (!w) return;
        const s = sp("aux"), x1 = w.g.position.x;
        // (MARK_RESULT 방식이면 MARK_VERIFIED가 없으므로) 플로터 원위치 · 집게 열기
        const bx = bridgeBar.position.x, cz = carriage.position.z, oc = Math.abs(clampL.position.z - AUX.z), o1 = AUX.w / 2 + 12;
        if (Math.abs(bx - MARK_X) > 1 || oc < o1 - 1)
          await tween(300 * s, (e) => { const X = bx + (MARK_X - bx) * e, Z = cz + (AUX.z - cz) * e; bridgeBar.position.x = X; carriage.position.set(X, RAIL_Y, Z); pen.position.set(X, PEN_UP, Z);
            const o = oc + (o1 - oc) * e; clampL.position.z = AUX.z - o; clampR.position.z = AUX.z + o; });
        await tween(1100 * s, (e) => (w.g.position.x = x1 + (AUX.x1 - x1) * e));
        await tween(400 * s, (e) => { w.g.position.x = AUX.x1 - e * 45; w.g.position.y = AUX.top + 1 - e * (AUX.top - 30); w.g.rotation.z = e * 0.9; });
        disposeWafer(w); if (live.get(no) === w) live.delete(no);
      });
      act("marking", `${no}번 수거함으로`);
      break;
    }
  }
}
function palOf(job) { return (job.pallet && pallets[job.pallet]) || palletAt(job.dock); }
function destOf(job) {
  if (job.kind === "slot") { const pal = palOf(job); if (pal) return slotWorld(pal, Math.max(0, (job.slot || 1) - 1)); const d = dockPos(job.dock || "A"); return d.add(new THREE.Vector3(0, 5, 0)); }
  return new THREE.Vector3(INFEED_X, AUX.top + 1, AUX.z);
}

// AGV: agv/event 순서 (AT_DOCK → LIFTED → AT_OUT → DROPPED → AT_SPARE → LIFTED → AT_DOCK → DROPPED → DONE)
function agvTarget(dock, near) {
  const d = DOCKS[dock]; if (!d) return new THREE.Vector3(PARK.x, 0, PARK.z);
  const n = near ? 90 : 210; return new THREE.Vector3(d.x + d.dir[0] * n, 0, d.z + d.dir[1] * n);
}
async function face(angle, ms) { const r0 = agv.rotation.y; const dr = ((angle - r0 + Math.PI) % (2 * Math.PI) + 2 * Math.PI) % (2 * Math.PI) - Math.PI; await tween(ms, (e) => (agv.rotation.y = r0 + dr * e)); }
async function drive(to, ms) {
  const from = agv.position.clone(), dir = new THREE.Vector3().subVectors(to, from);
  if (dir.lengthSq() > 4) await face(Math.atan2(-dir.z, dir.x) + Math.PI, Math.min(350, ms * 0.25));
  await tween(ms, (e) => agv.position.lerpVectors(from, to, e));
}
async function goDock(dock, s) {
  if (agvNear && agvAt) await drive(agvTarget(agvAt, false), 500 * s);
  agvNear = false;
  const d = DOCKS[dock]; if (!d) return;
  await drive(agvTarget(dock, false), 1500 * s);
  await face(Math.atan2(-d.dir[1], d.dir[0]), 300 * s);
  await tween(250 * s, (e) => setFork(60 + e * (PAL_Y - 12 - 60)));
  await drive(agvTarget(dock, true), 600 * s); await face(Math.atan2(-d.dir[1], d.dir[0]), 1);
  agvAt = dock; agvNear = true;
}
function onAgv(m) {
  const ev = m.event, s = () => sp("agv");
  if (!ev) return;
  if (ev === "SENT") act("agv", `${m.cmd_id} 출발: ${m.full || "?"}→OUT, ${m.spare || "?"}→${m.dock}`, "w");
  else act("agv", `${m.cmd_id} ${(m.text || "").replace(/^AGV \S+ /, "")}`, ev === "DONE" ? "ok" : ev === "ERR" ? "ng" : "");
  switch (ev) {
    case "AT_DOCK": lane("agv", () => goDock(m.dock, s())); break;
    case "AT_OUT": lane("agv", () => goDock("OUT", s())); break;
    case "AT_SPARE": lane("agv", () => goDock(m.spare_dock || "S1", s())); break;
    case "LIFTED": lane("agv", async () => {
      const p = palletAt(agvAt); if (!p) return;
      agvCarry = p; delete dockPal[agvAt]; p.dock = null;
      await tween(350 * s(), (e) => setFork(PAL_Y - 12 + e * 22));
      await drive(agvTarget(agvAt, false), 500 * s()); agvNear = false;
    }); break;
    case "DROPPED": lane("agv", async () => {
      if (!agvNear) await goDock(agvAt, s());
      await tween(350 * s(), (e) => setFork(PAL_Y + 10 - e * 22));
      if (agvCarry) { seatPallet(agvCarry, agvAt); agvCarry = null; }
      await drive(agvTarget(agvAt, false), 500 * s()); agvNear = false;
    }); break;
    case "DONE": lane("agv", async () => {
      await tween(250 * s(), (e) => setFork(forkH + (60 - forkH) * e));
      await drive(new THREE.Vector3(PARK.x, 0, PARK.z), 1200 * s()); await face(0, 300 * s()); agvAt = null; agvNear = false;
      syncPallets(0);
    }); break;
    case "ERR": syncPallets(0); break;
  }
}
function carryUpdate() {
  if (!agvCarry) return;
  const p = new THREE.Vector3(-90, forkH + 6, 0).applyEuler(agv.rotation).add(agv.position);
  agvCarry.g.position.copy(p); agvCarry.g.rotation.y = agv.rotation.y;
}

/* ───────── MES 팔레트 맵과 맞추기 ───────── */
let lastMap = null, syncT = 0;
function syncPallets(delay) { clearTimeout(syncT); syncT = setTimeout(doSync, delay); }
async function doSync() {
  const map = await api("/api/pallets"); if (!map || !map.docks) return;
  lastMap = map; renderPallets(map);
  if ((pend.agv || 0) > 0 || agvCarry) return;            // AGV가 움직이는 중이면 위치는 건드리지 않음
  const seen = new Set();
  for (const d of map.docks) {
    if (!d.pallet || !DOCKS[d.dock]) continue;
    const pd = d.pallet; seen.add(pd.code);
    const p = pallets[pd.code] || (pallets[pd.code] = makePallet(pd.code));
    if (p.dock !== d.dock) seatPallet(p, d.dock);
    pd.slots.forEach((s, i) => {
      const cur = p.slots[i];
      if (!s) { if (cur && (pend.robot || 0) === 0) { disposeWafer(cur); p.slots[i] = null; } return; }
      if (cur && cur.no === s.disc) return;
      const w = makeWafer(s.disc); w.result = "OK"; w.dies = ["D1", "D2", "D3", "D4"].map((die) => ({ die, status: "OK" })); redraw(w);
      putInSlot(p, i, w);
    });
  }
  for (const [code, p] of Object.entries(pallets)) if (!seen.has(code) && p !== agvCarry) { p.g.visible = false; for (const k of Object.keys(dockPal)) if (dockPal[k] === code) delete dockPal[k]; p.dock = null; }
}

/* ───────── 오른쪽 패널 ───────── */
const EQ = [["feeder", "공급"], ["inspect", "검사"], ["gate", "게이트"], ["robot", "로봇"], ["marking", "마킹"], ["agv", "AGV"]];
const eqState = {}, eqAct = {};
function renderEq() {
  $("#eq").innerHTML = EQ.map(([k, n]) => `<div class="n">${n}</div><div class="v${eqAct[k] && Date.now() - eqAct[k].t < 4000 ? " act" : ""}">
    <span class="st ${esc(eqState[k] || "")}">${esc(eqState[k] || "–")}</span><span>${esc(eqAct[k]?.text || "")}</span></div>`).join("");
}
function act(eq, text, cls = "") { eqAct[eq] = { text, t: Date.now() }; renderEq(); }
setInterval(renderEq, 2000);
function renderPallets(map) {
  const order = ["A", "B", "S1", "S2", "OUT"];
  const docks = order.map((k) => map.docks.find((d) => d.dock === k)).filter(Boolean);
  $("#pl").innerHTML = docks.map((d) => {
    const p = d.pallet, n = map.slots_per_pallet || 4;
    const slots = Array.from({ length: n }, (_, i) => { const s = p?.slots?.[i]; return `<i class="${s ? "f" : ""}">${s ? s.disc ?? "" : ""}</i>`; }).join("");
    return `<div class="d ${d.kind}${p && p.filled >= n ? " full" : ""}"><b>${esc(d.dock)}</b><span class="code">${p ? esc(p.code) : "비어 있음"}</span>${p ? `<div class="s">${slots}</div>` : ""}</div>`;
  }).join("");
}
function setSlot(dock, slot, no) {
  if (!lastMap) return;
  const d = lastMap.docks.find((x) => x.dock === dock); if (!d?.pallet) return;
  d.pallet.slots[slot - 1] = { disc: no }; d.pallet.filled = d.pallet.slots.filter(Boolean).length; renderPallets(lastMap);
}
let showT = 0;
function showDisc(no, delay) {
  clearTimeout(showT);
  showT = setTimeout(async () => {
    const r = await api("/api/discs/" + no); if (!r.ok) return;
    $("#lastmap").innerHTML = `${waferSVG(r.disc, { big: true, id: "lm" })}<div class="cap"><span class="tag ${r.disc.result}">${r.disc.result}</span> <b>${no}번</b><br>${r.story}</div>`;
    $("#lm-link").href = "/trace?disc=" + no;
  }, delay);
}
function setKpi(k) {
  const c = k.counts || {};
  $("#k-lot").textContent = k.lot?.lot_no || "–";
  $("#k-fed").textContent = c.fed ?? 0; $("#k-ok").textContent = c.ok ?? 0; $("#k-ng").textContent = c.ng ?? 0;
  $("#k-yield").textContent = pct(k.yield, 0);
}
let evN = 0;
function log(m) {
  evN++; $("#ev-n").textContent = evN + "건";
  const L = $("#log"), d = document.createElement("div"); d.className = "new";
  const cls = /NG|실패|알람|보류|불일치/.test(m.text || "") ? "ng" : /OK|완료|확인/.test(m.text || "") ? "ok" : "";
  d.innerHTML = `<span class="t">${hms(m.ts)}</span><span class="${cls}">${esc(m.text || m.name || m.type)}</span>`;
  L.prepend(d); while (L.children.length > 150) L.lastChild.remove();
}
async function refreshBanner() {
  const [al, holds] = await Promise.all([api("/api/alarms?active=1"), api("/api/holds")]);
  const hold = (holds || []).find((h) => !h.released_at);
  const a = (al || []).find((x) => x.level === "ALARM") || (al || [])[0];
  const b = $("#banner");
  if (hold) { b.className = ""; b.style.display = "block"; b.innerHTML = `⏸ SPC 자동 보류 — ${esc(hold.detail || hold.die)} · 공급이 멈춰 있음 <a class="btn" href="/alarms">해제하러 가기</a>`; }
  else if (a) { b.className = a.level; b.style.display = "block"; b.innerHTML = `${a.level === "ALARM" ? "■" : "▲"} ${esc(a.name)} <span style="font-weight:400">${esc(a.msg || "")}</span> <a class="btn" href="/alarms">알람 보기</a>`; }
  else b.style.display = "none";
}

/* ───────── 실시간 스트림 ───────── */
let lastLive = Date.now();
window.onLive = (m) => {
  lastLive = Date.now(); $("#hint").style.display = "none";
  if (m.type === "event") { log(m); if (m.equip !== "agv") onEvent(m); }
  else if (m.type === "agv_task") { log(m); onAgv(m); if (["SENT", "DONE", "ERR"].includes(m.event)) syncPallets(m.event === "SENT" ? 100 : 300); }
  else if (m.type === "state") { eqState[m.equip] = m.state; renderEq(); }
  else if (m.type === "agv") { if (m.state?.state) { eqState.agv = m.state.state; renderEq(); } }
  else if (m.type === "kpi") setKpi(m.kpi);
  else if (m.type === "alarm" || m.type === "hold") { log(m); refreshBanner(); }
};
setInterval(() => { if (Date.now() - lastLive > 12000 && evN === 0) $("#hint").style.display = "block"; }, 3000);
setTimeout(() => { if (evN === 0) $("#hint").style.display = "block"; }, 4000);

/* ───────── 이름표 · 시점 ───────── */
const labelDefs = [["매거진", MAG_X, MAIN.top + 100, 0], ["검사 카메라 (CAM1)", CAM_X, MAIN.top + 140, 0], ["게이트·받침", STOP_X, MAIN.top + 45, 0], ["myCobot 280", ROBOT.x, 280, ROBOT.z],
  ["NG 투입부", INFEED_X, AUX.top + 35, AUX.z], ["고정·XY 마킹 (CAM2)", MARK_X, RAIL_Y + 45, AUX.z], ["NG 수거함", BIN_X, 75, AUX.z],
  ...Object.entries(DOCKS).map(([k, d]) => [d.kind === "LINE" ? `도크 ${k}` : d.kind === "OUT" ? "반출 OUT" : `예비 ${k}`, d.x, STAND_H + 60, d.z])];
const labelsEl = $("#labels");
const labelNodes = labelDefs.map((d) => { const e = document.createElement("div"); e.className = "lbl"; e.textContent = d[0]; labelsEl.appendChild(e); return e; });
const agvLbl = (() => { const e = document.createElement("div"); e.className = "lbl"; e.textContent = "AGV"; labelsEl.appendChild(e); return e; })();
const waferLbls = new Map();
let showLabels = true;
const _pv = new THREE.Vector3();
function place(e, v, rect) {
  const p = _pv.copy(v).project(camera);
  const show = showLabels && p.z <= 1;
  if (e._show !== show) { e.style.display = show ? "block" : "none"; e._show = show; }
  if (!show) return;
  // left/top 대신 transform (화면 다시 배치 안 함 → 가벼움)
  e.style.transform = `translate(${(((p.x + 1) / 2) * rect.width) | 0}px,${(((1 - p.y) / 2) * rect.height) | 0}px) translate(-50%,-100%)`;
}
function updateLabels() {
  const rect = stageRect;
  labelDefs.forEach((d, i) => place(labelNodes[i], new THREE.Vector3(d[1], d[2], d[3]), rect));
  place(agvLbl, agv.position.clone().add(new THREE.Vector3(0, 110, 0)), rect);
  // 라인 위 원판 번호표
  const ws = [...live.values(), ...anon];
  for (const [w, e] of waferLbls) if (!ws.includes(w) || !w.g.parent) { e.remove(); waferLbls.delete(w); }
  for (const w of ws) {
    if (!w.g.parent) continue;
    let e = waferLbls.get(w);
    if (!e) { e = document.createElement("div"); labelsEl.appendChild(e); waferLbls.set(w, e); }
    e.className = "lbl wafer " + (w.result || ""); e.textContent = w.no != null ? `#${w.no}` : "?";
    place(e, w.g.getWorldPosition(new THREE.Vector3()).add(new THREE.Vector3(0, 30, 0)), rect);
  }
}
const VIEWS = {
  all: [[260, 1250, 1500], [200, 40, 150]], insp: [[CAM_X + 120, 330, 300], [CAM_X + 60, 110, 0]],
  robot: [[ROBOT.x + 330, 470, ROBOT.z + 420], [ROBOT.x + 10, 100, ROBOT.z]], mark: [[MARK_X + 120, 280, AUX.z + 230], [MARK_X - 40, 100, AUX.z]],
  agv: [[1250, 750, 650], [640, 60, 120]],
};
let camAnim = null;
function goView(k) { const v = VIEWS[k]; camAnim = { p0: camera.position.clone(), t0: controls.target.clone(), p1: new THREE.Vector3(...v[0]), t1: new THREE.Vector3(...v[1]), s: performance.now() }; }
camera.position.set(...VIEWS.all[0]); controls.target.set(...VIEWS.all[1]);
document.querySelectorAll("[data-view]").forEach((b) => b.addEventListener("click", () => {
  goView(b.dataset.view); follow = null; $("#b-follow").setAttribute("aria-pressed", "false");
  document.querySelectorAll("[data-view]").forEach((x) => x.setAttribute("aria-pressed", String(x === b)));
}));
$("#b-labels").addEventListener("click", (e) => { showLabels = !showLabels; e.currentTarget.setAttribute("aria-pressed", String(showLabels)); });
$("#b-follow").addEventListener("click", (e) => { follow = follow ? null : true; e.currentTarget.setAttribute("aria-pressed", String(!!follow)); });

/* ───────── 그리기 ───────── */
let stageRect = stage.getBoundingClientRect();
function resize() { const r = (stageRect = stage.getBoundingClientRect()); renderer.setSize(r.width, r.height, false); camera.aspect = r.width / Math.max(1, r.height); camera.updateProjectionMatrix(); }
window.addEventListener("resize", resize); resize();
const tmpV = new THREE.Vector3();
// 움직이는 게 없으면 1초에 몇 번만 그림 (PC 부담 줄이기)
let dirty = 60, fN = 0, fpsT0 = performance.now(), fpsN = 0, autoChecked = lite;
controls.addEventListener("change", () => (dirty = 30));
let stopped = false;
// 다른 탭으로 갈 때: 그리기를 바로 멈추고 그래픽 메모리를 놓아 줌 → 페이지 이동이 빠름
function stop3d() { if (stopped) return; stopped = true; try { renderer.dispose(); renderer.forceContextLoss(); } catch {} }
addEventListener("pagehide", stop3d);
document.querySelectorAll("nav.tabs a, header a").forEach((a) => a.addEventListener("click", stop3d));
function frame(now) {
  if (stopped) return;
  requestAnimationFrame(frame);
  fN++;
  const busy = frameHooks.size > 0 || camAnim || follow || dirty > 0;
  if (!busy && fN % 8) return;
  if (dirty > 0) dirty--;
  if (!autoChecked) {   // 처음 4초 동안 실제 속도를 재서 느리면 가볍게
    fpsN++;
    if (now - fpsT0 > 4000) { autoChecked = true; if ((fpsN * 1000) / (now - fpsT0) < 30) setLite(true, "화면이 느려서 '가볍게'로 바꿨어요"); }
  }
  for (const h of [...frameHooks]) h(now);
  solveRobot(); carryUpdate();
  if (camAnim) { const k = Math.min(1, (now - camAnim.s) / 900), e = ease(k); camera.position.lerpVectors(camAnim.p0, camAnim.p1, e); controls.target.lerpVectors(camAnim.t0, camAnim.t1, e); if (k >= 1) camAnim = null; }
  if (follow) {   // 가장 최근 번호 원판(없으면 로봇 손)을 따라감
    const w = carried || (lastNo != null && live.get(lastNo)) || anon[anon.length - 1];
    if (w && w.g.parent) { w.g.getWorldPosition(tmpV); controls.target.lerp(tmpV, 0.08); camera.position.lerp(tmpV.clone().add(new THREE.Vector3(140, 220, 260)), 0.05); }
  }
  controls.update(); renderer.render(scene, camera);
  if (fN % 3 === 0) updateLabels();
}
function setLite(on, msg) {
  try { localStorage.setItem("line3d.lite", on ? "1" : "0"); } catch {}
  if (msg) toast(msg);
  location.reload();   // 화질 설정은 다시 열 때 적용
}
$("#b-lite").setAttribute("aria-pressed", String(lite));
$("#b-lite").addEventListener("click", () => setLite(!lite));
requestAnimationFrame(frame);

/* ───────── 처음 상태 ───────── */
renderEq();
api("/api/kpi").then((k) => {
  if (!k) return; setKpi(k);
  for (const [eq, segs] of Object.entries(k.timeline || {})) if (segs?.length && !eqState[eq]) eqState[eq] = segs[segs.length - 1].state;
  renderEq();
});
doSync();
refreshBanner(); setInterval(refreshBanner, 8000);
setInterval(() => { if (!(pend.agv > 0) && !agvCarry && !(pend.robot > 0)) syncPallets(0); }, 15000);
api("/api/discs?limit=1").then((r) => { if (Array.isArray(r) && r[0]?.disc != null) { lastNo = null; showDisc(r[0].disc, 0); } });
api("/api/events?limit=25").then((r) => { (r || []).reverse().forEach((e) => { log({ ts: e.ts, text: e.label + (e.disc != null ? ` · ${e.disc}번` : ""), name: e.name }); }); evN = 0; $("#ev-n").textContent = "0건"; });
window.__line3d = { scene, live, pallets, onEvent, onAgv };   // 디버그·스크린샷용
})();
