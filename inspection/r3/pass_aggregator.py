"""원판 진입 신호 하나를 최종 R3 검사 이벤트 하나로 바꾼다.

광센서/PLC가 준비되기 전에는 ``begin()``을 버튼으로 호출해 같은 흐름을
시험한다. 준비 후에는 MQTT 또는 디지털 입력의 진입 신호가 ``begin()``을
호출하면 된다.

중요: 프레임을 단순히 모두 투표하지 않는다. 기준 마크 정렬 품질, 다이
패턴 닮음, 번호 코드의 읽기 확실도를 점수로 만들고, 품질이 낮은 프레임은
제외한 뒤 가장 좋은 프레임만 최종 합의에 사용한다.
"""
from __future__ import annotations

from collections import Counter
from dataclasses import dataclass, field
from datetime import datetime
from uuid import uuid4

import numpy as np

from ..core.pipeline import InspectionResult


MIN_PATTERN_SCORE = 0.55


@dataclass(frozen=True)
class FrameQuality:
    """한 검사 프레임을 최종 투표에 얼마나 신뢰할지 나타내는 점수."""

    score: float
    fiducial: float
    pattern: float
    disc_id: float
    reasons: tuple[str, ...] = ()

    def to_dict(self) -> dict:
        return {
            "score": round(self.score, 3),
            "fiducial": round(self.fiducial, 3),
            "pattern": round(self.pattern, 3),
            "discId": round(self.disc_id, 3),
            "warnings": list(self.reasons),
        }


def score_frame(result: InspectionResult, id_threshold: float = 0.6) -> FrameQuality:
    """정렬·다이 패턴·번호 코드에서 0~1 품질 점수를 계산한다.

    이 점수는 불량 여부를 다시 판정하는 값이 아니다. 같은 원판의 여러
    결과 중 반사·흔들림·번호 애매함이 적은 프레임을 고르는 용도다.
    """
    if not result.ok:
        reason = "STICKER_CLIPPED" if result.reason == "STICKER_CLIPPED" else "NO_FIDUCIAL"
        return FrameQuality(0.0, 0.0, 0.0, 0.0, (reason,))

    warnings: list[str] = []
    fid = getattr(result, "fiducial", None)
    error = max(0.0, float(getattr(fid, "error", 0.0)))
    # 기준 마크의 기하 오차는 0이 가장 좋다. 1보다 커지면 신뢰도를 급히 낮춘다.
    fiducial_score = 1.0 / (1.0 + error)
    if fiducial_score < 0.6:
        warnings.append("FIDUCIAL_WEAK")

    correlations = [float(getattr(d, "correlation", 1.0)) for d in getattr(result, "dies", [])]
    pattern_score = float(np.clip(np.mean(correlations) if correlations else 0.0, 0.0, 1.0))
    if pattern_score < MIN_PATTERN_SCORE:
        warnings.append("PATTERN_WEAK")

    disc = getattr(result, "disc_id", None)
    if disc is None:
        # 이전 단위 테스트와 외부 연동 코드처럼 상세 번호 품질을 주지 않는
        # 결과도 다이 판정까지는 사용할 수 있다.
        disc_score = 1.0
    elif getattr(disc, "ok", False):
        disc_score = 1.0
    else:
        bits = getattr(disc, "bits", [])
        if bits:
            # 0.6 근처의 비트는 흰/검정 어느 쪽인지 애매하다.
            distances = [min(1.0, abs(float(b) - id_threshold) / 0.20) for b in bits]
            disc_score = 0.25 + 0.55 * float(np.mean(distances))
        else:
            disc_score = 0.25
        warnings.append("DISC_ID_UNREAD")

    # 다이 패턴을 가장 크게, 기준 마크와 번호는 그 다음 비중으로 본다.
    score = 0.35 * fiducial_score + 0.45 * pattern_score + 0.20 * disc_score
    return FrameQuality(float(np.clip(score, 0.0, 1.0)), fiducial_score, pattern_score, disc_score, tuple(warnings))


@dataclass
class _Candidate:
    result: InspectionResult
    quality: FrameQuality
    number: int
    capture_index: int | None
    capture_time: float | None
    camera_track: int | None
    input_gap: bool


@dataclass
class _Pass:
    inspection_id: str
    pass_seq: int
    trigger: dict
    frames_seen: int = 0
    candidates: list[_Candidate] = field(default_factory=list)
    discarded_camera_frames: list[int] = field(default_factory=list)


class PassAggregator:
    """원판 한 장의 여러 프레임을 안전한 최종 판정 하나로 합친다."""

    def __init__(self, frames_per_pass: int = 7, min_consensus_frames: int = 3,
                 max_selected_frames: int | None = None, min_frame_quality: float = 0.35,
                 id_threshold: float = 0.6, session_id: str | None = None):
        max_selected_frames = frames_per_pass if max_selected_frames is None else int(max_selected_frames)
        if frames_per_pass < min_consensus_frames or min_consensus_frames < 1:
            raise ValueError("frames_per_pass는 min_consensus_frames 이상이어야 합니다")
        if max_selected_frames < min_consensus_frames or max_selected_frames > frames_per_pass:
            raise ValueError("max_selected_frames는 min_consensus_frames 이상, frames_per_pass 이하여야 합니다")
        if not 0.0 <= min_frame_quality <= 1.0:
            raise ValueError("min_frame_quality는 0~1 사이여야 합니다")
        self.frames_per_pass = int(frames_per_pass)
        self.min_consensus_frames = int(min_consensus_frames)
        self.max_selected_frames = max_selected_frames
        self.min_frame_quality = float(min_frame_quality)
        self.id_threshold = float(id_threshold)
        self.session_id = session_id or f"cam1-{uuid4().hex[:8]}"
        self.last_pass_seq = 0
        self.last_audit: dict | None = None
        self._active: _Pass | None = None

    @property
    def active(self) -> bool:
        return self._active is not None

    @property
    def progress(self) -> tuple[int, int]:
        """(현재 모은 프레임 수, 목표 프레임 수)."""
        return (self._active.frames_seen, self.frames_per_pass) if self._active else (0, self.frames_per_pass)

    @property
    def last_capture_index(self) -> int | None:
        return self._active.candidates[-1].capture_index if self._active and self._active.candidates else None

    @property
    def inspection_id(self) -> str | None:
        return self._active.inspection_id if self._active else None

    def begin(self, *, trigger_source: str = "virtual", trigger_id: str | int | None = None,
              triggered_at: str | None = None) -> dict:
        """광센서의 '원판 들어옴' 신호. 한 원판의 새 검사 건을 연다."""
        if self._active:
            raise RuntimeError("이미 검사 중인 원판이 있습니다")
        self.last_pass_seq += 1
        inspection_id = f"{self.session_id}-{self.last_pass_seq}"
        self._active = _Pass(
            inspection_id,
            self.last_pass_seq,
            {
                "source": trigger_source,
                "triggerId": str(trigger_id) if trigger_id is not None else None,
                "receivedAt": triggered_at or datetime.now().astimezone().isoformat(timespec="milliseconds"),
            },
        )
        return {"inspectionId": inspection_id, "sessionId": self.session_id, "passSeq": self.last_pass_seq}

    def add(self, result: InspectionResult, *, complete: bool | None = None, retry: bool = False,
            capture_index: int | None = None, capture_time: float | None = None,
            camera_track: int | None = None, input_gap: bool = False) -> dict | None:
        """검사 프레임을 모아 수집이 끝나면 최종 이벤트를 반환한다."""
        if self._active is None:
            return None
        self._active.frames_seen += 1
        quality = score_frame(result, self.id_threshold)
        self._active.candidates.append(_Candidate(result, quality, self._active.frames_seen, capture_index, capture_time,
                                                  camera_track, input_gap))
        if complete is None:
            complete = self._active.frames_seen >= self.frames_per_pass
        if complete:
            return self.finalize()
        if retry and self._active.frames_seen >= self.frames_per_pass:
            selected, event = self._evaluate(self._active)
            if event["type"] == "INSPECTED":
                return self._finish(self._active, selected, event)
        return None

    def restart_capture(self) -> None:
        """회차는 유지하고 단절 전 영상은 판정에서 제외한다."""
        current = self._active
        if current is None:
            raise RuntimeError("다시 수집할 검사 건이 없습니다")
        current.discarded_camera_frames.extend(c.capture_index for c in current.candidates if c.capture_index is not None)
        current.candidates.clear()
        current.frames_seen = 0

    def finalize(self, *, failure_reason: str | None = None) -> dict:
        """현재 원판을 확정한다. 합의가 부족하면 안전하게 UNKNOWN으로 끝낸다."""
        if self._active is None:
            raise RuntimeError("확정할 검사 건이 없습니다")
        current = self._active
        if failure_reason is None:
            selected, event = self._evaluate(current)
        else:
            selected = []
            event = self._event(current, reason=failure_reason)
        return self._finish(current, selected, event)

    def _event(self, current: _Pass, *, reason: str | None = None, disc_no: int | None = None, **details) -> dict:
        common = {
            "inspectionId": current.inspection_id,
            "sessionId": self.session_id,
            "passSeq": current.pass_seq,
            "discNo": disc_no,
        }
        if reason is not None:
            return {"type": "INSPECT_FAIL", **common, "verdict": "UNKNOWN", "reason": reason}
        return {"type": "INSPECTED", **common, **details}

    def _evaluate(self, current: _Pass) -> tuple[list[_Candidate], dict]:
        fiducial_ok = [c for c in current.candidates if c.result.ok]
        usable = sorted((c for c in fiducial_ok if c.quality.score >= self.min_frame_quality),
                        key=lambda c: c.quality.score, reverse=True)
        selected = usable[:self.max_selected_frames]
        if len(selected) < self.min_consensus_frames:
            clipped_numbers = [c.result.disc_no for c in current.candidates if c.result.reason == "STICKER_CLIPPED"]
            number, _ = _majority(clipped_numbers, self.min_consensus_frames)
            if number is not None:
                return selected, self._event(current, reason="STICKER_CLIPPED", disc_no=number)
            if not fiducial_ok:
                return selected, self._event(current, reason="NO_FIDUCIAL")
            return selected, self._event(current, reason="LOW_FRAME_QUALITY")

        numbers = [c.result.disc_no for c in usable if c.result.disc_no is not None]
        disc_no, disc_votes = _majority(numbers, max(self.min_consensus_frames, len(numbers) // 2 + 1))
        if disc_no is None:
            reason = "NO_DISC_ID" if not disc_votes else "UNSTABLE_DISC_ID"
            return selected, self._event(current, reason=reason)

        # 번호 합의에 참여한 영상을 선별한다. 다른 번호나 미인식 영상은 다이 투표에서 제외한다.
        matched = [c for c in usable if c.result.disc_no == disc_no][:self.max_selected_frames]
        selected = matched + [c for c in usable if c.result.disc_no != disc_no][:self.max_selected_frames - len(matched)]
        states: dict[int, str] = {}
        picked = {}
        for die_id in (1, 2, 3, 4):
            candidates = [(c, next(d for d in c.result.dies if d.id == die_id)) for c in matched]
            state, _ = _majority([d.state for _, d in candidates], self.min_consensus_frames)
            if state is None:
                return selected, self._event(current, reason="UNSTABLE_RESULT", disc_no=disc_no)
            states[die_id] = state
            picked[die_id] = next(d for _, d in candidates if d.state == state)

        if "OTHER" in states.values():
            return selected, self._event(current, reason="OTHER_REVIEW_REQUIRED", disc_no=disc_no)

        defects = []
        for die_id, state in states.items():
            if state == "OK":
                continue
            die = picked[die_id]
            source = next((d for d in die.defects if d.kind == state), None)
            x, y = source.center_mm if source else die.pos_mm
            defects.append({"die": f"D{die_id}", "type": state,
                            "markMm": {"x": round(x, 2), "y": round(y, 2)}})
        return selected, self._event(
            current, disc_no=disc_no, verdict="NG" if defects else "OK",
            dies={f"D{i}": "OK" if state == "OK" else "NG" for i, state in states.items()},
            markFrame="sticker-v0.2", defects=defects,
        )

    def _finish(self, current: _Pass, selected: list[_Candidate], event: dict) -> dict:
        self._active = None
        selected_numbers = {c.number for c in selected}
        first_time = current.candidates[0].capture_time if current.candidates else None
        self.last_audit = {
            "type": "R3_PASS_AUDIT",
            "inspectionId": current.inspection_id,
            "sessionId": self.session_id,
            "passSeq": current.pass_seq,
            "trigger": current.trigger,
            "frameSummary": {
                "received": current.frames_seen,
                "fiducialOk": sum(c.result.ok for c in current.candidates),
                "qualityAccepted": sum(c.result.ok and c.quality.score >= self.min_frame_quality for c in current.candidates),
                "selected": len(selected),
                "minQuality": self.min_frame_quality,
            },
            "frames": [
                {
                    "frame": c.number,
                    "cameraFrame": c.capture_index,
                    "cameraTrackId": c.camera_track,
                    "inputGap": c.input_gap,
                    "captureOffsetMs": (round(1000 * (c.capture_time - first_time), 1)
                                        if first_time is not None and c.capture_time is not None else None),
                    "selected": c.number in selected_numbers,
                    "discNo": c.result.disc_no,
                    "result": getattr(c.result, "result", "UNKNOWN"),
                    "dies": {f"D{d.id}": d.state for d in c.result.dies},
                    "quality": c.quality.to_dict(),
                }
                for c in current.candidates
            ],
            "finalEvent": event,
        }
        if current.discarded_camera_frames:
            self.last_audit["discardedCameraFrames"] = current.discarded_camera_frames
        return event


def _majority(values: list, minimum: int) -> tuple[object | None, Counter]:
    """최빈값이 최소 합의 프레임 수를 만족하는지 확인한다."""
    votes = Counter(values)
    if not votes:
        return None, votes
    value, count = votes.most_common(1)[0]
    return (value if count >= minimum else None), votes
