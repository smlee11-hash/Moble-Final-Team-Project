"""조건별 정확도 표 만들기 (정답표 SAMPLES 28장 × 조건).

실행:  .venv\\Scripts\\python -m inspection.tools.accuracy_report  [--quick] [--workers 4]
결과:  results/accuracy/<날짜_시각>/report.md, report.json, 틀린 경우 이미지(fail_*.png)

기본 조건(각 항목을 하나씩만 바꿈): 회전 ±15° 무작위, 노출 5 ms @ 50 mm/s, 초점 흐림 σ 0.7 px,
잡음 σ 3, 밝기 1.0, 주변부 어두움 0.15, 0.047 mm/px.
"""
from __future__ import annotations

import argparse
import json
import random
import time
from concurrent.futures import ProcessPoolExecutor
from datetime import datetime
from pathlib import Path

import cv2
import numpy as np

from ..core.pipeline import Inspector, debug_image
from ..settings import ROOT_DIR, load_config
from ..sim.samples import load_samples, truth_states
from ..sim.scene import Conditions, render_frame

BELT = 50.0
MPP = 0.047


def base(i: int, **kw) -> dict:
    c = dict(angle_deg=random.Random(i).uniform(-15, 15), motion_px=Conditions.motion_from_exposure(5, BELT, MPP),
             defocus_sigma_px=0.7, noise_sigma=3, brightness=1.0, vignette=0.15, mm_per_px=MPP, seed=i)
    c.update(kw)
    return c


def _signed(i, mag):
    return mag * (1 if random.Random(i).random() < 0.5 else -1)


# (묶음, 이름, 조건 만드는 함수)
def condition_grid(quick: bool):
    g = [("기본", "기본 조건", lambda i: base(i))]
    for a in ([5, 15] if quick else [0, 5, 10, 15, 30]):
        g.append(("회전", f"{a}°", lambda i, a=a: base(i, angle_deg=_signed(i, a))))
    for s in ([2, 4] if quick else [0, 1, 2, 3, 4]):
        g.append(("초점 흐림", f"σ {s} px ({s * MPP:.2f} mm)", lambda i, s=s: base(i, defocus_sigma_px=s)))
    for e in ([5, 12, 20] if quick else [0, 5, 8, 12, 16, 20, 24]):
        L = Conditions.motion_from_exposure(e, BELT, MPP)
        g.append(("노출(이동 번짐)", f"{e} ms → {e * BELT / 1000:.2f} mm", lambda i, L=L: base(i, motion_px=L)))
    for n in ([10, 30] if quick else [0, 5, 10, 20, 30]):
        g.append(("잡음", f"σ {n}", lambda i, n=n: base(i, noise_sigma=n)))
    for b in ([0.5, 1.3] if quick else [0.35, 0.5, 0.7, 1.0, 1.15, 1.3]):
        g.append(("밝기", f"× {b}", lambda i, b=b: base(i, brightness=b)))
    for m in ([0.08] if quick else [0.047, 0.06, 0.08, 0.1, 0.12]):
        L = Conditions.motion_from_exposure(5, BELT, m)
        g.append(("화소 크기", f"{m} mm/px", lambda i, m=m, L=L: base(i, mm_per_px=m, motion_px=L)))
    g.append(("나쁜 조합", "회전 15° + σ2 + 8 ms + 잡음 10 + 밝기 0.6",
              lambda i: base(i, angle_deg=_signed(i, 15), defocus_sigma_px=2,
                             motion_px=Conditions.motion_from_exposure(8, BELT, MPP), noise_sigma=10, brightness=0.6)))
    return g


_INS = None


def _init():
    global _INS
    _INS = Inspector(load_config())


def _run_one(args):
    gi, cond_kw, no, defects, out_dir = args
    cond = Conditions(**cond_kw)
    img, truth = render_frame(no, defects, cond)
    res = _INS.inspect(img, mm_per_px=cond.mm_per_px, keep_debug=True)
    want = truth_states(defects)
    rec = {"g": gi, "no": no, "found": res.ok, "proc_ms": res.proc_ms}
    if res.ok:
        got = {d.id: d.state for d in res.dies}
        rec.update(
            disc_ok=(res.result == truth["result"]),
            id_ok=(res.disc_no == no),
            die_bin=[(got[k] == "OK") == (want[k] == "OK") for k in want],
            die_type=[got[k] == want[k] for k in want if want[k] != "OK"],
            angle_err=abs((res.fiducial.angle_deg - cond.angle_deg + 180) % 360 - 180),
            got=got,
            corr=[round(d.correlation, 3) for d in res.dies],
            id_bits=res.disc_id.bits,
        )
        all_ok = rec["disc_ok"] and rec["id_ok"] and all(rec["die_bin"]) and all(rec["die_type"])
    else:
        rec.update(disc_ok=False, id_ok=False, die_bin=[False] * 4,
                   die_type=[False] * sum(v != "OK" for v in want.values()), reason=res.reason)
        all_ok = False
    rec["all_ok"] = all_ok
    if not all_ok:
        cx, cy = truth["center_px"]
        r = int(23 / cond.mm_per_px)
        crop = img[max(0, int(cy) - r):int(cy) + r, max(0, int(cx) - r):int(cx) + r]
        name = f"fail_g{gi:02d}_no{no:02d}"
        cv2.imencode(".png", crop)[1].tofile(str(out_dir / f"{name}_frame.png"))
        dbg = debug_image(res)
        if dbg is not None:
            cv2.imencode(".png", dbg)[1].tofile(str(out_dir / f"{name}_debug.png"))
        rec["image"] = name
    return rec


def pct(xs):
    xs = list(xs)
    return 100.0 * sum(xs) / len(xs) if xs else float("nan")


def main():
    ap = argparse.ArgumentParser(description="조건별 다이 판정 정확도 표")
    ap.add_argument("--quick", action="store_true", help="조건 수를 줄여 빠르게")
    ap.add_argument("--workers", type=int, default=4)
    a = ap.parse_args()

    out_dir = ROOT_DIR / "results" / "accuracy" / datetime.now().strftime("%Y%m%d_%H%M%S")
    out_dir.mkdir(parents=True, exist_ok=True)
    grid = condition_grid(a.quick)
    samples = load_samples()
    jobs = [(gi, fn(no), no, d, out_dir) for gi, (_, _, fn) in enumerate(grid) for no, d in samples]
    print(f"조건 {len(grid)}개 × 28장 = {len(jobs)}장 처리 중 (작업자 {a.workers}) ...")
    t0 = time.time()
    with ProcessPoolExecutor(a.workers, initializer=_init) as ex:
        recs = list(ex.map(_run_one, jobs, chunksize=4))
    print(f"끝: {time.time() - t0:.0f} s")

    lines = [f"# 다이 판정 정확도 (합성 영상, 정답표 28장 × 조건)", "",
             f"- 실행: {datetime.now():%Y-%m-%d %H:%M} · 벨트 {BELT:g} mm/s · 기본 {MPP} mm/px",
             "- 기본 조건: 회전 ±15° 무작위, 노출 5 ms, 초점 흐림 σ 0.7 px, 잡음 σ 3, 밝기 1.0, 주변부 어두움 0.15",
             "- 원판 판정 = OK/NG 맞음 · 다이 = 정상/불량 맞음(112개) · 종류 = 불량 다이의 종류 맞음 · 전부 = 원판 하나의 모든 값이 맞음", "",
             "| 묶음 | 조건 | 마크 찾음 | 원판 판정 | 다이 정상/불량 | 불량 종류 | 번호 읽기 | 전부 맞음 | 각도 오차 최대 | 처리 ms |",
             "|---|---|---|---|---|---|---|---|---|---|"]
    table = []
    for gi, (grp, name, _) in enumerate(grid):
        rs = [r for r in recs if r["g"] == gi]
        found = [r for r in rs if r["found"]]
        row = {
            "group": grp, "name": name,
            "found": pct(r["found"] for r in rs),
            "disc": pct(r["disc_ok"] for r in rs),
            "die": pct(x for r in rs for x in r["die_bin"]),
            "type": pct(x for r in rs for x in r["die_type"]),
            "id": pct(r["id_ok"] for r in rs),
            "all": pct(r["all_ok"] for r in rs),
            "angle_max": max((r["angle_err"] for r in found), default=float("nan")),
            "ms": float(np.mean([r["proc_ms"] for r in rs])),
        }
        table.append(row)
        lines.append(f"| {grp} | {name} | {row['found']:.0f} % | {row['disc']:.0f} % | {row['die']:.1f} % | {row['type']:.0f} % | "
                     f"{row['id']:.0f} % | {row['all']:.0f} % | {row['angle_max']:.2f}° | {row['ms']:.0f} |")
    fails = [r for r in recs if not r["all_ok"]]
    lines += ["", f"## 틀린 경우 {len(fails)}건", ""]
    for r in fails:
        grp, name, _ = grid[r["g"]]
        detail = r.get("reason") or f"판정 {r.get('got')} · 정답 {truth_states(dict(samples[r['no'] - 1][1]))} · 번호칸 {r.get('id_bits')}"
        lines.append(f"- [{grp} {name}] {r['no']:02d}번: {detail} → `{r.get('image')}_*.png`")
    (out_dir / "report.md").write_text("\n".join(lines), encoding="utf-8")
    (out_dir / "report.json").write_text(json.dumps({"table": table, "records": recs}, ensure_ascii=False, indent=1,
                                                    default=str), encoding="utf-8")
    print("\n".join(lines[:len(grid) + 8]))
    print(f"\n틀린 경우 {len(fails)}건 · 보고서: {out_dir}")


if __name__ == "__main__":
    main()
