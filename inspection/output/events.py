"""검사 결과 → 신호표 v0.3 4-3절 이벤트(JSON 한 줄).

INSPECTED     : 원판 번호, OK/NG, 다이별 판정·종류, 각도 → PC 대기열 맨 뒤에 추가
INSPECT_FAIL  : 기준 마크를 못 찾음 → 결과 UNKNOWN (NG 경로, 마킹 없이 수거)
기계가 읽는 값(state, result)은 영어 코드, 사람이 읽는 값(label, reason)은 한국어.
"""
from __future__ import annotations

import json
from datetime import datetime

from ..core.pipeline import InspectionResult


def to_event(res: InspectionResult, seq: int, extra: dict | None = None) -> dict:
    now = datetime.now().isoformat(timespec="milliseconds")
    if not res.ok:
        ev = {"event": "INSPECT_FAIL", "seq": seq, "time": now, "result": "UNKNOWN", "reason": res.reason,
              "proc_ms": round(res.proc_ms, 1)}
    else:
        fm = res.fiducial
        ev = {
            "event": "INSPECTED", "seq": seq, "time": now,
            "disc_no": res.disc_no,
            "disc_id_ok": res.disc_id.ok if res.disc_id else False,
            "result": res.result,
            "angle_deg": round(fm.angle_deg, 2),
            "center_px": [round(v, 1) for v in fm.center],
            "center_mm": [round(v, 2) for v in res.center_mm] if res.center_mm else None,
            "fiducials_px": [[round(v, 1) for v in p] for p in fm.points()],
            "dies": [d.to_dict() for d in res.dies],
            "mm_per_px_measured": round(res.mm_per_px_measured, 5) if res.mm_per_px_measured else None,
            "proc_ms": round(res.proc_ms, 1),
        }
        if res.disc_no is None:
            ev["warning"] = "원판 번호를 읽지 못함 (대기열 순서로 맞춤)"
    if extra:
        ev.update(extra)
    return ev


def to_json_line(ev: dict) -> str:
    return json.dumps(ev, ensure_ascii=False)
