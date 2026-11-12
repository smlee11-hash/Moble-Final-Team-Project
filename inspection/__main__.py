"""다이 검사 프로그램 실행.

  python -m inspection --sim                 합성 영상 (실물 없이)
  python -m inspection --camera 0            실제 카메라 0번
  python -m inspection --folder 사진폴더      촬영 사진 폴더
  옵션: --config 파일  --headless(화면 없이, 결과만 출력)  --max-discs N  --fast(합성 영상 최대 속도)  --no-save
"""
from __future__ import annotations

import argparse
import sys

from .settings import config_path, load_config, with_overrides


def main(argv=None) -> int:
    for s in (sys.stdout, sys.stderr):
        try:
            s.reconfigure(encoding="utf-8")
        except Exception:
            pass
    ap = argparse.ArgumentParser(prog="python -m inspection", description="다이 검사 프로그램")
    g = ap.add_mutually_exclusive_group()
    g.add_argument("--sim", action="store_true", help="합성 영상으로 실행")
    g.add_argument("--camera", nargs="?", const=-1, type=int, metavar="번호", help="실제 카메라 (번호 생략 = 설정값)")
    g.add_argument("--folder", metavar="경로", help="촬영 사진 폴더")
    ap.add_argument("--config", help="설정 파일 (기본: inspection/config/inspection.yaml, 없으면 예시 파일)")
    ap.add_argument("--headless", action="store_true", help="화면 없이 실행하고 결과를 글자로 출력")
    ap.add_argument("--max-discs", type=int, help="합성 영상: 원판 N장만 흘리고 끝")
    ap.add_argument("--fast", action="store_true", help="합성 영상: 실제 시간에 맞추지 않고 최대 속도")
    ap.add_argument("--speed", type=float, help="합성 영상: 빨리 감기 배율 (예 2)")
    ap.add_argument("--no-save", action="store_true", help="결과·이미지를 저장하지 않음")
    a = ap.parse_args(argv)

    cfg = load_config(a.config)
    print(f"설정 파일: {config_path(a.config)}")

    from .sources.base import SourceError, make_source
    kw = {}
    if a.sim:
        kind = "sim"
    elif a.camera is not None:
        kind = "camera"
        if a.camera >= 0:
            kw["index"] = a.camera
    elif a.folder:
        kind = "folder"
        kw["path"] = a.folder
    else:
        kind = cfg["source"]["type"]
    if kind == "sim":
        kw.update(realtime=not a.fast, max_discs=a.max_discs, speed_factor=a.speed)
    if kind == "folder" and a.headless:
        kw["realtime"] = False
    try:
        src = make_source(cfg, kind, **kw)
        src.open()
    except SourceError as e:
        print(f"[오류] {e}")
        if not a.headless:
            from PySide6.QtWidgets import QApplication, QMessageBox
            app = QApplication.instance() or QApplication([])
            QMessageBox.critical(None, "입력을 열 수 없음", str(e))
        return 2

    from .line import LineRunner
    runner = LineRunner(cfg, src, save=not a.no_save)
    title = {"sim": "합성 영상(--sim)", "camera": f"카메라 {src.info().get('index')}번", "folder": f"사진 폴더 {kw.get('path', '')}"}[kind]

    if a.headless:
        return _headless(runner)
    from .ui.app import run_gui
    return run_gui(cfg, runner, title)


def _headless(runner) -> int:
    from .core.geometry import STATE_LABELS
    print(f"입력: {runner.source.info()}  ·  저장: {runner.writer.jsonl_path if runner.writer.enabled else '안 함'}")
    try:
        while True:
            r = runner.step()
            for ev in r.events:
                if ev["event"] == "INSPECTED":
                    no = ev["disc_no"]
                    dies = " ".join(f"D{d['id']}:{d['label']}" for d in ev["dies"])
                    print(f"[{ev['seq']:4d}] {no if no is not None else '?':>2}번 {ev['result']:<7} {dies}  "
                          f"({ev['angle_deg']:+.1f}°, {ev['proc_ms']:.0f} ms)")
                elif ev["event"] == "INSPECT_FAIL":
                    print(f"[{ev['seq']:4d}] 판정 불가 UNKNOWN — {ev['reason']}")
                else:
                    print(f"       {ev['event']}: {ev.get('message', '')}")
            if r.finished:
                break
    except KeyboardInterrupt:
        print("\n중지")
    finally:
        runner.source.close()
        runner.close()
    s = runner.stats.summary()
    print(f"\n검사 {s['total']} · OK {s['ok']} · NG {s['ng']} · 판정 불가 {s['unknown']} · "
          f"수율 {s['yield_pct']:.1f} %" if s["total"] else "\n검사한 원판 없음")
    if s["total"]:
        print("종류별 " + " · ".join(f"{k} {v}" for k, v in s["kinds"].items()))
    return 0


if __name__ == "__main__":
    sys.exit(main())
