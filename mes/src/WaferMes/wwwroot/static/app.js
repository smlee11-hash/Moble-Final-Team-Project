// 공통: API 호출, 실시간 스트림, 웨이퍼 맵 그리기, 표시 형식
const $ = (s, el = document) => el.querySelector(s);
const esc = (s) => String(s ?? "").replace(/[&<>"]/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));
const pct = (v, d = 1) => (v === null || v === undefined ? "–" : (v * 100).toFixed(d) + "%");
const num = (v, d = 0) => (v === null || v === undefined ? "–" : Number(v).toFixed(d));
const hms = (iso) => (iso ? String(iso).slice(11, 19) : "–");
const dur = (s) => { if (s == null) return "–"; s = Math.round(s); const m = Math.floor(s / 60); return m ? `${m}분 ${s % 60}초` : `${s}초`; };
const DEFECT = { OPEN: "끊김", BRIDGE: "브리지", PAD_MISSING: "패드 누락", OTHER: "기타" };
const STATE = { PRODUCTIVE: "가동", STANDBY: "대기", UNSCHEDULED_DOWN: "고장·알람", SCHEDULED_DOWN: "정비", ENGINEERING: "시험", NON_SCHEDULED: "비계획" };

async function api(path, opt = {}) {
  const r = await fetch(path, { headers: { "Content-Type": "application/json" }, ...opt,
    body: opt.body && typeof opt.body !== "string" ? JSON.stringify(opt.body) : opt.body });
  const j = await r.json().catch(() => ({}));
  if (!r.ok && j.msg) toast(j.msg);
  return j;
}
const post = (p, b = {}) => api(p, { method: "POST", body: b });

function toast(text, ms = 3500) {
  const box = $("#toast"); const d = document.createElement("div"); d.textContent = text; box.appendChild(d);
  setTimeout(() => d.remove(), ms);
}

// 실시간 스트림(SSE) — 화면마다 onLive(msg) 를 정의하면 호출됨
// 브라우저는 서버 하나에 연결을 6개까지만 열어 줌 → 탭마다 SSE를 열면 탭이 많을 때 페이지가 멈춤.
// 그래서 탭 하나(잠금을 잡은 탭)만 서버와 연결하고, 받은 메시지를 다른 탭에 나눠 줌(BroadcastChannel).
function connectStream() {
  const deliver = (m) => {
    if (m.type === "alarm" && m.state === "RAISED" && m.level === "ALARM") toast(m.text, 6000);
    if (m.type === "hold") toast(m.text, 6000);
    if (window.onLive) window.onLive(m);
  };
  const open = (share) => {
    const es = new EventSource("/api/stream");
    es.onmessage = (e) => { const m = JSON.parse(e.data); deliver(m); if (share) share.postMessage(m); };
    addEventListener("pagehide", () => es.close());
  };
  // 잠금 기능은 127.0.0.1/localhost(또는 https)에서만 됨. 다른 PC에서 IP로 열면 탭마다 직접 연결
  if (!("BroadcastChannel" in window) || !navigator.locks) { open(null); return; }
  const bc = new BroadcastChannel("mes-live");
  bc.onmessage = (e) => deliver(e.data);
  navigator.locks.request("mes-live-sse", () => new Promise(() => open(bc)));   // 탭이 닫히면 잠금이 풀려 다른 탭이 이어받음
}

// 상단 상태줄
async function refreshTop() {
  const [h, lot, al] = await Promise.all([api("/api/health"), api("/api/kpi"), api("/api/alarms?active=1")]);
  $("#st-mqtt").className = "dot " + (h.mqtt ? "on" : "off");
  $("#st-db").className = "dot " + (h.db ? "on" : "off");
  $("#st-lot").textContent = lot.lot ? lot.lot.lot_no : "로트 없음";
  const n = al.filter((a) => a.level === "ALARM").length;
  const c = $("#st-alarm"); c.style.display = n ? "" : "none"; c.querySelector("b").textContent = n;
}

// ── 웨이퍼 맵 = 스티커 v0.2 그대로 (Ø40 원판 · 노치 위 · 25 mm 스티커 · 다이 2×2: D1 D2 / D4 D3) ──
// 좌표는 스티커 중심 기준 mm. DIE_POS는 화면 좌표(y 아래), 서버 x_mm/y_mm은 y 위가 +.
const DIE_POS = { D1: [-5.25, -5.25], D2: [5.25, -5.25], D3: [5.25, 5.25], D4: [-5.25, 5.25] };
const DIE_HALF = 4.1;
// 정답표에 있는 불량의 대표 위치 (다이 중심 기준, 화면 y 아래)
const DEFECT_OFF = { OPEN: [-0.7, 0], BRIDGE: [0.4, -1.3], PAD_MISSING: [-3.1, 2.5], OTHER: [0, 0] };
// 다이 하나 그리기 → [{k:"rect"|"line", ...}] (SVG·캔버스 공용)
function dieShapes(type) {
  const L = [], R = (x, y, w, h) => L.push({ k: "rect", x, y, w, h }), Ln = (pts) => L.push({ k: "line", pts });
  // 선 1 (위): 왼쪽 패드가 살짝 높고 계단 → 오른쪽 패드
  R(-3.5, -3.25, 1.0, 0.8); Ln([[-3.0, -2.85], [-2.0, -2.85], [-1.6, -2.4], [3.0, -2.4]]); R(2.9, -2.85, 0.9, 0.9);
  // 선 2 (가운데): 일자. 끊김이면 가운데가 비어 있음
  R(-3.5, -0.45, 0.9, 0.9); R(2.9, -0.45, 0.9, 0.9);
  if (type === "OPEN") { Ln([[-3.0, 0], [-1.2, 0]]); Ln([[-0.2, 0], [3.0, 0]]); } else Ln([[-3.0, 0], [3.0, 0]]);
  // 선 3 (아래): 왼쪽 패드 → 오른쪽에서 계단 위로. 패드 누락이면 왼쪽 패드 없음
  if (type !== "PAD_MISSING") R(-3.5, 2.05, 0.9, 0.9);
  Ln([[-3.0, 2.5], [1.2, 2.5], [1.6, 2.0], [3.0, 2.0]]); R(2.9, 1.55, 0.9, 0.9);
  if (type === "BRIDGE") Ln([[0.4, -2.4], [0.4, 0]]);
  return L;
}
// 원판 번호 → 6칸 점 코드 (스티커 아래 □■)
const dotBits = (n) => Array.from({ length: 6 }, (_, i) => (n >> (5 - i)) & 1);

function waferSVG(d, opt = {}) {
  const big = !!opt.big, dies = {}; (d?.dies || []).forEach((x) => (dies[x.die] = x));
  const res = d?.result || "NONE", id = opt.id || Math.random().toString(36).slice(2, 7);
  const rim = { OK: "#1e9a52", NG: "#d9363e", UNKNOWN: "#c27c00" }[res] || "#9aa8b8";
  let g = `<svg viewBox="-23 -23 46 46" xmlns="http://www.w3.org/2000/svg" class="${opt.cls || ""}">`;
  g += `<defs><radialGradient id="wg${id}" cx="38%" cy="32%" r="75%"><stop offset="0" stop-color="#fbfcfe"/><stop offset=".6" stop-color="#dfe5ec"/><stop offset="1" stop-color="#c3ccd7"/></radialGradient></defs>`;
  // 원판 + 노치(V, 위쪽)
  g += `<path d="M -1.6 -19.94 A 20 20 0 1 0 1.6 -19.94 L 0 -18.4 Z" fill="url(#wg${id})" stroke="${rim}" stroke-width="${big ? 0.7 : 1.8}"/>`;
  // 흰 스티커 25 mm
  g += `<rect x="-12.5" y="-12.5" width="25" height="25" fill="#fff" stroke="#c9d2dc" stroke-width="0.2"/>`;
  // 기준 마크: 왼쪽 위 고리, 오른쪽 위·왼쪽 아래 점
  g += `<circle cx="-10.6" cy="-10.6" r="0.7" fill="none" stroke="#111" stroke-width="0.4"/><circle cx="10.6" cy="-10.6" r="0.75" fill="#111"/><circle cx="-10.6" cy="10.6" r="0.75" fill="#111"/>`;
  for (const [name, [cx, cy]] of Object.entries(DIE_POS)) {
    const x = dies[name], ng = x && x.status === "NG";
    // 다이 테두리 (판정 색)
    const bg = !x ? "#fff" : ng ? "#fdeaea" : "#fff", st = !x ? "#b8c2cd" : ng ? "#d9363e" : "#b8c2cd";
    g += `<rect x="${cx - DIE_HALF}" y="${cy - DIE_HALF}" width="${DIE_HALF * 2}" height="${DIE_HALF * 2}" fill="${bg}" stroke="${st}" stroke-width="${ng ? (big ? 0.35 : 0.7) : 0.18}"/>`;
    // 실제 스티커처럼 선·패드 (불량 종류대로)
    const ink = ng ? "#3a1416" : "#26303c";
    for (const s of dieShapes(ng ? x.type : null)) {
      if (s.k === "rect") g += `<rect x="${cx + s.x}" y="${cy + s.y}" width="${s.w}" height="${s.h}" fill="${ink}"/>`;
      else g += `<polyline points="${s.pts.map(([a, b]) => `${cx + a},${cy + b}`).join(" ")}" fill="none" stroke="${ink}" stroke-width="0.42" stroke-linejoin="round"/>`;
    }
    if (big) g += `<text x="${cx - DIE_HALF + 0.3}" y="${cy - DIE_HALF - 0.35}" font-size="1.25" fill="#2f66d0" font-weight="700">${name}</text>`;
    if (big && ng) g += `<text x="${cx + DIE_HALF}" y="${cy - DIE_HALF - 0.35}" font-size="1.25" text-anchor="end" fill="#d9363e" font-weight="700">${DEFECT[x.type] || x.type || "NG"}</text>`;
    // 불량 위치 빨간 고리: 서버 좌표(y 위 +)가 있으면 그것, 없으면 대표 위치
    if (ng) {
      const off = DEFECT_OFF[x.type] || [0, 0];
      const px = x.x_mm != null ? x.x_mm : cx + off[0], py = x.y_mm != null ? -x.y_mm : cy + off[1];
      g += `<circle cx="${px}" cy="${py}" r="${big ? 1.3 : 2.0}" fill="none" stroke="#ff2d35" stroke-width="${big ? 0.35 : 0.7}"/>`;
    }
  }
  // 마킹 점 (플로터 잉크)
  (d?.marks || []).forEach((m) => {
    if (m.skipped) return;
    const [cx, cy] = m.x_mm != null ? [m.x_mm, -m.y_mm] : DIE_POS[m.die] || [0, 0];
    g += `<circle cx="${cx}" cy="${cy}" r="${big ? 0.75 : 1.1}" fill="${m.inside === false ? "#ff8a00" : "#1a2a6c"}" opacity=".9"/>`;
  });
  // 번호 + 점 코드 (스티커 아래쪽)
  if (d?.disc != null) {
    if (big) {
      g += `<text x="-4.4" y="11.6" font-size="1.7" text-anchor="middle" fill="#111" font-weight="800" font-family="monospace">${String(d.disc).padStart(2, "0")}</text>`;
      dotBits(d.disc).forEach((b, i) => (g += `<rect x="${-0.2 + i * 1.15}" y="10.5" width="0.9" height="0.9" fill="${b ? "#111" : "#fff"}" stroke="#111" stroke-width="0.12"/>`));
    } else g += `<text x="0" y="2.6" font-size="8" text-anchor="middle" fill="#17212b" font-weight="800" opacity=".8" paint-order="stroke" stroke="#fff" stroke-width="1.6">${d.disc}</text>`;
  }
  return g + "</svg>";
}

document.addEventListener("DOMContentLoaded", () => {
  refreshTop(); setInterval(refreshTop, 5000); connectStream();
  setInterval(() => { const c = $("#clock"); if (c) c.textContent = new Date().toLocaleTimeString("ko-KR", { hour12: false }); }, 1000);
});
