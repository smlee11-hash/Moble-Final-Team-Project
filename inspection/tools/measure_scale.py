"""카메라 화소 크기(mm/px) 재기 — 스티커의 기준 마크 3점(고리↔점 21 mm)으로 자동 측정.

카메라 높이·줌을 바꾼 뒤 한 번 실행하면 된다.
  python -m inspection.tools.measure_scale                 설정의 카메라 번호로 찍어서 재기만
  python -m inspection.tools.measure_scale --save          재고 inspection.yaml 에 저장
  python -m inspection.tools.measure_scale --camera 1      다른 카메라
  python -m inspection.tools.measure_scale --image 사진.png 사진 파일로
결과 사진(찾은 마크 표시)은 screenshots/ 에 저장.
"""
from __future__ import annotations

import argparse
import sys
import time
from datetime import datetime

import cv2
import numpy as np

from ..core.align import overlay_shapes
from ..core.fiducials import find_fiducials
from ..core.pipeline import Inspector
from ..output.writer import imwrite
from ..settings import load_config, resolve, update_values, with_overrides

# 찾아볼 화소 크기 후보 (mm/px). 이웃 후보 사이가 ±35 % 허용 범위 안이라 빈틈 없음
CANDIDATES = [0.02 * 1.3 ** k for k in range(10)]   # 0.02 ~ 0.21


def measure(img: np.ndarray, cfg: dict):
    """반환: (FiducialMatch, mm/px) 또는 (None, None)"""
    best = None
    for mpp in CANDIDATES:
        for m in find_fiducials(img, cfg, mm_per_px=mpp):
            if best is None or m.error < best.error:
                best = m
    return (best, 1.0 / best.px_per_mm) if best else (None, None)


def grab(index: int, cfg: dict) -> np.ndarray:
    from ..sources.camera import CameraSource
    src = CameraSource(cfg, index=index)
    src.open()
    try:
        img, end = None, time.monotonic() + 3
        n = 0
        while time.monotonic() < end and n < 10:   # 처음 몇 장은 노출이 안정되지 않아 버림
            f = src.read()
            if f is not None:
                img, n = f.image, n + 1
        if img is None:
            raise RuntimeError("카메라에서 영상을 받지 못했습니다")
        return img
    finally:
        src.close()


def save_mm_per_px(value: float, path=None) -> str:
    """inspection.yaml 의 camera.mm_per_px 값만 바꿈 (설명 글은 그대로). 파일이 없으면 예시 파일을 복사해서 만듦"""
    stamp = datetime.now().strftime("%Y-%m-%d %H:%M")
    return str(update_values({("camera", "mm_per_px"): round(float(value), 4)}, path, f"{stamp} 측정한 값"))


def main(argv=None) -> int:
    for s in (sys.stdout, sys.stderr):
        try:
            s.reconfigure(encoding="utf-8")
        except Exception:
            pass
    ap = argparse.ArgumentParser(prog="python -m inspection.tools.measure_scale", description="카메라 화소 크기 재기")
    ap.add_argument("--camera", type=int, help="카메라 번호 (생략 = 설정값)")
    ap.add_argument("--image", help="카메라 대신 사진 파일")
    ap.add_argument("--save", action="store_true", help="잰 값을 inspection.yaml 에 저장")
    a = ap.parse_args(argv)
    cfg = load_config()
    old = cfg["camera"]["mm_per_px"]

    try:
        if a.image:
            img = cv2.imdecode(np.fromfile(a.image, np.uint8), cv2.IMREAD_COLOR)
            if img is None:
                print(f"[오류] 사진을 읽을 수 없습니다: {a.image}")
                return 2
        else:
            idx = cfg["camera"].get("index", 0) if a.camera is None else a.camera
            print(f"카메라 {idx}번에서 사진을 찍는 중…")
            img = grab(idx, cfg)
    except Exception as e:
        print(f"[오류] {e}")
        return 2

    fm, mpp = measure(img, cfg)
    stamp = datetime.now().strftime("%Y%m%d_%H%M%S")
    out = resolve(cfg["output"]["screenshots_dir"]) / f"{stamp}_스케일.png"
    vis = img.copy()
    if fm is None:
        imwrite(out, vis)
        print("\n✗ 기준 마크 3점(고리 1 + 채운 원 2)을 찾지 못했습니다.")
        print("  - 스티커 전체가 화면 안에 들어오는지, 초점이 맞는지, 너무 어둡거나 반사되지 않는지 확인하세요")
        print(f"  - 찍은 사진: {out}")
        return 1

    res = Inspector(with_overrides(cfg, camera={"mm_per_px": mpp})).inspect(img, mm_per_px=mpp)
    sh = overlay_shapes(fm)
    cv2.polylines(vis, [np.int32(sh["sticker"])], True, (0, 255, 255), 2)
    for q in sh["dies"].values():
        cv2.polylines(vis, [np.int32(q)], True, (0, 200, 0), 2)
    for x, y in sh["fiducials"]:
        cv2.circle(vis, (int(x), int(y)), 14, (255, 0, 255), 3)
    imwrite(out, vis)

    side_px = 21.0 / mpp
    print(f"\n✔ 기준 마크를 찾았습니다 (원판 번호 {res.disc_no if res.ok else '?'}, 각도 {fm.angle_deg:+.1f}°)")
    print(f"  고리 ↔ 채운 원 21 mm = {side_px:.0f} px")
    print(f"  화소 크기: {mpp:.4f} mm/px  (지금 설정 {old})  →  스티커 25 mm = {25 / mpp:.0f} px")
    diff = abs(mpp / old - 1)
    if diff > 0.05:
        print(f"  설정과 {diff * 100:.0f} % 다릅니다." + ("" if a.save else " 저장하려면 --save 를 붙여 다시 실행하세요"))
    if res.ok:
        print("  이 사진 판정: " + " ".join(f"D{d.id}:{d.label}" for d in res.dies))
    print(f"  표시한 사진: {out}")
    if a.save:
        p = save_mm_per_px(mpp)
        print(f"\n저장했습니다: {p}  (camera.mm_per_px = {mpp:.4f})")
    return 0


if __name__ == "__main__":
    sys.exit(main())
