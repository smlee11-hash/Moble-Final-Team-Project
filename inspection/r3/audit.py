"""R3 다중 프레임 검사의 근거를 JSONL로 남긴다."""
from __future__ import annotations

import json
from datetime import datetime
from pathlib import Path


def append_capture_log(results_dir: Path, session_id: str, records: list[dict]) -> None:
    """판정 회차가 열리기 전의 광학 추적과 버퍼 상태를 남긴다."""
    if not records:
        return
    results_dir.mkdir(parents=True, exist_ok=True)
    path = results_dir / f"r3_camera_input_{datetime.now():%Y%m%d}.jsonl"
    with path.open("a", encoding="utf-8") as f:
        for record in records:
            f.write(json.dumps({"sessionId": session_id, **record}, ensure_ascii=False) + "\n")


def append_pass_audit(results_dir: Path, audit: dict) -> Path:
    """최종 MQTT 이벤트와 별도로 프레임 품질·선별 근거를 하루 파일에 추가한다."""
    results_dir.mkdir(parents=True, exist_ok=True)
    path = results_dir / f"r3_pass_audit_{datetime.now():%Y%m%d}.jsonl"
    with open(path, "a", encoding="utf-8") as f:
        f.write(json.dumps(audit, ensure_ascii=False) + "\n")
    return path


def append_final_event(results_dir: Path, event: dict) -> Path:
    """R1에 보낼 최종 이벤트 한 건을 재전송·추적용으로 저장한다."""
    results_dir.mkdir(parents=True, exist_ok=True)
    path = results_dir / f"r3_pass_events_{datetime.now():%Y%m%d}.jsonl"
    with open(path, "a", encoding="utf-8") as f:
        f.write(json.dumps(event, ensure_ascii=False) + "\n")
    return path
