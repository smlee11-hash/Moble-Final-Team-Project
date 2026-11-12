"""로봇 티칭·조그 프로그램 실행.

  python -m robot_teach --dry-run      가상 로봇 (실물 없이)
  python -m robot_teach                설정의 driver.type 대로 (socket = PC → Pi, serial = Pi 안에서)
"""
from __future__ import annotations

import argparse
import sys

from .drivers import make_driver
from .settings import config_path, load_config


def main(argv=None) -> int:
    for s in (sys.stdout, sys.stderr):
        try:
            s.reconfigure(encoding="utf-8")
        except Exception:
            pass
    ap = argparse.ArgumentParser(prog="python -m robot_teach", description="로봇 티칭·조그")
    ap.add_argument("--dry-run", action="store_true", help="가상 로봇으로 실행")
    ap.add_argument("--config", help="설정 파일")
    a = ap.parse_args(argv)
    cfg = load_config(a.config)
    print(f"설정 파일: {config_path(a.config)}")
    kind = "dry_run" if a.dry_run else cfg["driver"]["type"]
    driver = make_driver(cfg, kind)
    from .safety import SafeRobot
    robot = SafeRobot(cfg, driver, log_cb=print)
    from .ui.app import run_gui
    return run_gui(cfg, robot)


if __name__ == "__main__":
    sys.exit(main())
