"""설정 파일 읽기. 우선순위: 지정한 파일 → robot_teach/config/robot.yaml → robot.example.yaml"""
from __future__ import annotations

import copy
from pathlib import Path

import yaml

PKG_DIR = Path(__file__).resolve().parent
CONFIG_DIR = PKG_DIR / "config"
ROOT_DIR = PKG_DIR.parent
JOINTS = ("J1", "J2", "J3", "J4", "J5", "J6")


def config_path(path=None) -> Path:
    if path:
        return Path(path)
    real = CONFIG_DIR / "robot.yaml"
    return real if real.exists() else CONFIG_DIR / "robot.example.yaml"


def load_config(path=None) -> dict:
    p = config_path(path)
    try:
        with open(p, encoding="utf-8") as f:
            return yaml.safe_load(f) or {}
    except FileNotFoundError:
        raise FileNotFoundError(f"설정 파일을 찾을 수 없습니다: {p}") from None
    except yaml.YAMLError as e:
        raise ValueError(f"설정 파일 형식이 잘못되었습니다: {p}\n{e}") from None


def with_overrides(cfg: dict, **sections) -> dict:
    out = copy.deepcopy(cfg)
    for sec, vals in sections.items():
        out.setdefault(sec, {}).update(vals)
    return out


def joint_limits(cfg: dict) -> list[tuple[float, float]]:
    j = cfg["limits"]["joints"]
    out = []
    for name in JOINTS:
        lo, hi = j[name]
        if lo >= hi:
            raise ValueError(f"설정 limits.joints.{name} 의 최소({lo})가 최대({hi})보다 작아야 합니다")
        out.append((float(lo), float(hi)))
    return out


def update_values(changes: dict[tuple[str, str], object], path=None, note: str = "") -> Path:
    """설정 파일에서 지정한 값만 바꿈 (설명 글·다른 값은 그대로).

    changes: {("driver", "ip"): "192.168.0.10"} — 묶음(맨 앞 이름) 안에서 처음 나오는 그 이름의 값 (안쪽 칸도 찾음)
    path 생략 = robot_teach/config/robot.yaml (없으면 예시 파일을 복사해서 만듦)
    """
    import re
    import shutil
    p = Path(path) if path else CONFIG_DIR / "robot.yaml"
    if not p.exists():
        shutil.copy(CONFIG_DIR / "robot.example.yaml", p)
    lines = p.read_text(encoding="utf-8").splitlines(keepends=True)
    for (sec, key), value in changes.items():
        start = next((i for i, l in enumerate(lines) if re.match(rf"^{re.escape(sec)}:\s*(#.*)?$", l)), None)
        if start is None:
            raise ValueError(f"{p.name} 에서 '{sec}:' 묶음을 찾지 못했습니다")
        done = False
        for i in range(start + 1, len(lines)):
            l = lines[i]
            if l.strip() and not l.startswith((" ", "#")):
                break  # 다음 묶음
            m = re.match(rf"^(\s+{re.escape(key)}:)\s*[^#\n]*?(\s*#.*)?(\r?\n)?$", l)
            if m:
                comment = f"  # {note}" if note else (m.group(2) or "")
                val = yaml.safe_dump(value, default_flow_style=True, allow_unicode=True).strip().removesuffix("...").strip()
                lines[i] = f"{m.group(1)} {val}{comment}{m.group(3) or ''}"
                done = True
                break
        if not done:
            raise ValueError(f"{p.name} 의 '{sec}' 묶음에 '{key}' 가 없습니다")
    p.write_text("".join(lines), encoding="utf-8")
    return p


def resolve(path_str: str) -> Path:
    p = Path(path_str)
    return p if p.is_absolute() else ROOT_DIR / p
