"""드라이버 고르기: dry_run(가상) / socket(PC → Pi) / serial(Pi 안에서)."""
from __future__ import annotations

KINDS = ("dry_run", "socket", "serial")


def make_driver(cfg: dict, kind: str | None = None, ip: str | None = None, port=None):
    kind = kind or cfg["driver"]["type"]
    if kind == "dry_run":
        from .dry_run import DryRunDriver
        return DryRunDriver(cfg)
    if kind in ("socket", "serial"):
        from .mycobot import MyCobotDriver
        return MyCobotDriver(cfg, kind, ip=ip, port=port)
    raise ValueError(f"설정 driver.type '{kind}' 를 모릅니다 ({' / '.join(KINDS)})")
