"""누적 통계 + 공정 이상 경보(SPC_ALARM).

SPC 규칙(잠정, 신호표 4-3): 같은 다이 위치의 불량이 연속 N장(기본 3) → ▲ 경고. 운전은 계속.
"""
from __future__ import annotations

from collections import Counter, deque
from datetime import datetime

from ..core.geometry import STATE_LABELS


class Stats:
    def __init__(self, spc_n: int = 3, recent: int = 50):
        self.spc_n = spc_n
        self.total = 0
        self.by_result = Counter()          # OK / NG / UNKNOWN
        self.by_kind = Counter()            # OPEN / BRIDGE / MISSING_PAD / OTHER (다이 수)
        self.by_die = Counter()             # 1~4 위치별 불량 다이 수
        self.ids_unread = 0
        self.streak = {d: 0 for d in (1, 2, 3, 4)}
        self.recent = deque(maxlen=recent)
        self.alarms = deque(maxlen=20)
        self.started = datetime.now()

    def add(self, ev: dict) -> list[dict]:
        """검사 이벤트 하나 반영. 반환: 새로 생긴 경보 이벤트들"""
        if ev["event"] not in ("INSPECTED", "INSPECT_FAIL"):
            return []
        self.total += 1
        self.by_result[ev["result"]] += 1
        self.recent.appendleft(ev)
        new = []
        if ev["event"] == "INSPECTED":
            if ev.get("disc_no") is None:
                self.ids_unread += 1
            for d in ev["dies"]:
                if d["state"] != "OK":
                    self.by_kind[d["state"]] += 1
                    self.by_die[d["id"]] += 1
                    self.streak[d["id"]] += 1
                    if self.streak[d["id"]] == self.spc_n:
                        a = {"event": "SPC_ALARM", "time": datetime.now().isoformat(timespec="milliseconds"),
                             "level": "warning", "die": d["id"], "count": self.spc_n,
                             "message": f"D{d['id']} 위치 불량이 {self.spc_n}장 연속 (최근: {d['label']})"}
                        self.alarms.appendleft(a)
                        new.append(a)
                else:
                    self.streak[d["id"]] = 0
        return new

    @property
    def yield_pct(self) -> float | None:
        return 100.0 * self.by_result["OK"] / self.total if self.total else None

    def summary(self) -> dict:
        return {
            "total": self.total,
            "ok": self.by_result["OK"], "ng": self.by_result["NG"], "unknown": self.by_result["UNKNOWN"],
            "yield_pct": self.yield_pct,
            "kinds": {STATE_LABELS[k]: self.by_kind[k] for k in ("OPEN", "BRIDGE", "MISSING_PAD", "OTHER")},
            "dies": {f"D{d}": self.by_die[d] for d in (1, 2, 3, 4)},
            "ids_unread": self.ids_unread,
        }
