"""설정 파일 읽기.

우선순위: 지정한 파일 → inspection/config/inspection.yaml → inspection/config/inspection.example.yaml
실제 설정(inspection.yaml)은 git 에서 빠지고, 예시 파일만 git 에 들어간다.
"""
from __future__ import annotations

import copy
from pathlib import Path

import yaml

PKG_DIR = Path(__file__).resolve().parent
CONFIG_DIR = PKG_DIR / "config"
ROOT_DIR = PKG_DIR.parent  # team repository root


def config_path(path: str | Path | None = None, *, for_write: bool = False) -> Path:
    real = CONFIG_DIR / "inspection.yaml"
    if path:
        explicit = Path(path)
        previous_camera_profile = CONFIG_DIR / "inspection.cam1-wide-test.yaml"
        if explicit.resolve() != previous_camera_profile.resolve():
            return explicit
    return real if for_write or real.exists() else CONFIG_DIR / "inspection.example.yaml"


def load_config(path: str | Path | None = None) -> dict:
    p = config_path(path)
    try:
        with open(p, encoding="utf-8") as f:
            cfg = yaml.safe_load(f) or {}
    except FileNotFoundError:
        raise FileNotFoundError(f"설정 파일을 찾을 수 없습니다: {p}") from None
    except yaml.YAMLError as e:
        raise ValueError(f"설정 파일 형식이 잘못되었습니다: {p}\n{e}") from None
    return cfg


def with_overrides(cfg: dict, **sections) -> dict:
    """테스트·도구에서 설정 일부만 바꿀 때: with_overrides(cfg, camera={"mm_per_px": 0.08})"""
    out = copy.deepcopy(cfg)
    for sec, vals in sections.items():
        out.setdefault(sec, {}).update(vals)
    return out


def update_values(changes: dict[tuple[str, str], object], path: str | Path | None = None, note: str = "") -> Path:
    """설정 파일에서 지정한 값만 바꿈 (설명 글·다른 값은 그대로).

    changes: {("camera", "mm_per_px"): 0.0605, ("judge", "open_px"): 7}
    path 생략 = inspection/config/inspection.yaml (없으면 예시 파일을 복사해서 만듦)
    """
    import re
    import shutil
    p = config_path(path, for_write=True)
    if not p.exists():
        shutil.copy(CONFIG_DIR / "inspection.example.yaml", p)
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
                val = yaml.safe_dump(value, default_flow_style=True).strip().removesuffix("...").strip()
                lines[i] = f"{m.group(1)} {val}{comment}{m.group(3) or ''}"
                done = True
                break
        if not done:
            raise ValueError(f"{p.name} 의 '{sec}' 묶음에 '{key}' 가 없습니다")
    p.write_text("".join(lines), encoding="utf-8")
    return p


def resolve(path_str: str) -> Path:
    """설정 안의 상대 경로는 팀 저장소 루트 기준."""
    p = Path(path_str)
    return p if p.is_absolute() else ROOT_DIR / p
