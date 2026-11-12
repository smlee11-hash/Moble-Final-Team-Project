"""자세 저장소 (poses.yaml).

자세 하나 = 이름 + 관절 각도 6개 (+ 기록용 좌표, 그리퍼 값, 메모, 만든 곳, 수정 시각).
- 이동은 항상 '각도' 기준 (좌표는 참고 기록)
- source: 'real'(실물 로봇에서 저장) / 'dry_run'(가상 로봇에서 저장).
  가상에서 만든 자세는 실물 로봇에서 움직이지 않는다 (sequences.SequenceRunner·robot_lib 이 거부) → 실물에서 다시 티칭
- 바뀔 때마다 바로 저장. 저장 직전 파일은 .bak 으로 남김
"""
from __future__ import annotations

import os
from dataclasses import asdict, dataclass, field
from datetime import datetime
from pathlib import Path

import yaml

from .settings import JOINTS


@dataclass
class Pose:
    angles: list[float]
    coords: list[float] | None = None
    gripper: int | None = None
    memo: str = ""
    source: str = "dry_run"
    updated: str = ""

    def to_yaml(self) -> dict:
        d = asdict(self)
        d["angles"] = [round(float(a), 2) for a in self.angles]
        if self.coords:
            d["coords"] = [round(float(c), 2) for c in self.coords]
        return d


class StoreError(ValueError):
    """이름 중복·없는 이름 등 (메시지는 한국어)"""


def now_str() -> str:
    return datetime.now().isoformat(timespec="seconds")


def check_name(name: str) -> str:
    name = (name or "").strip()
    if not name:
        raise StoreError("이름이 비어 있습니다")
    if any(c in name for c in ":#[]{},\n"):
        raise StoreError("이름에 : # [ ] { } , 는 쓸 수 없습니다")
    return name


def read_yaml(path: Path) -> dict:
    if not path.exists():
        return {}
    try:
        with open(path, encoding="utf-8") as f:
            return yaml.safe_load(f) or {}
    except yaml.YAMLError as e:
        raise StoreError(f"{path.name} 형식이 잘못되었습니다 (.bak 파일로 되돌릴 수 있음)\n{e}") from None


def write_yaml(path: Path, data: dict, header: str):
    """안전하게 저장: 임시 파일에 쓰고 바꿔치기, 이전 파일은 .bak"""
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(path.suffix + ".tmp")
    with open(tmp, "w", encoding="utf-8") as f:
        f.write(header)
        yaml.safe_dump(data, f, allow_unicode=True, sort_keys=False, default_flow_style=None, width=120)
    if path.exists():
        os.replace(path, path.with_suffix(path.suffix + ".bak"))
    os.replace(tmp, path)


POSES_HEADER = ("# 로봇 자세 (robot_teach 화면에서 저장). 각도 J1~J6 (°), 좌표는 기록용.\n"
                "# source: real = 실물 로봇에서 저장 / dry_run = 가상 로봇에서 저장(실물에서는 움직이지 않음)\n")


class PoseStore:
    def __init__(self, path: str | Path, limits: list[tuple[float, float]] | None = None):
        self.path = Path(path)
        self.limits = limits
        self.poses: dict[str, Pose] = {}
        self.load()

    def load(self):
        raw = read_yaml(self.path)
        self.poses = {}
        for name, d in raw.items():
            if not isinstance(d, dict) or "angles" not in d:
                raise StoreError(f"자세 '{name}' 에 angles 가 없습니다")
            self.poses[str(name)] = Pose(angles=[float(a) for a in d["angles"]], coords=d.get("coords"),
                                         gripper=d.get("gripper"), memo=d.get("memo", "") or "",
                                         source=d.get("source", "dry_run"), updated=d.get("updated", "") or "")

    def save(self):
        write_yaml(self.path, {n: p.to_yaml() for n, p in self.poses.items()}, POSES_HEADER)

    # ---- 조회 ----
    def names(self) -> list[str]:
        return list(self.poses)

    def get(self, name: str) -> Pose:
        if name not in self.poses:
            raise StoreError(f"자세 '{name}' 가 없습니다")
        return self.poses[name]

    def __contains__(self, name):
        return name in self.poses

    # ---- 변경 (바로 저장) ----
    def _check_angles(self, angles):
        if len(angles) != 6:
            raise StoreError("각도는 6개(J1~J6)여야 합니다")
        if self.limits:
            for i, (a, (lo, hi)) in enumerate(zip(angles, self.limits)):
                if not lo <= a <= hi:
                    raise StoreError(f"{JOINTS[i]} {a:.1f}° 가 한계 {lo:g}~{hi:g}° 밖이라 저장하지 않았습니다")

    def put(self, name: str, angles, coords=None, gripper=None, memo: str | None = None, source: str = "dry_run",
            overwrite: bool = False) -> Pose:
        name = check_name(name)
        if name in self.poses and not overwrite:
            raise StoreError(f"자세 '{name}' 가 이미 있습니다 (덮어쓰기를 고르세요)")
        angles = [round(float(a), 2) for a in angles]
        self._check_angles(angles)
        old = self.poses.get(name)
        p = Pose(angles, list(coords) if coords else None, None if gripper is None else int(gripper),
                 memo if memo is not None else (old.memo if old else ""), source, now_str())
        self.poses[name] = p
        self.save()
        return p

    def set_memo(self, name: str, memo: str):
        self.get(name).memo = memo
        self.get(name).updated = now_str()
        self.save()

    def rename(self, old: str, new: str):
        new = check_name(new)
        self.get(old)
        if new in self.poses:
            raise StoreError(f"자세 '{new}' 가 이미 있습니다")
        self.poses = {(new if k == old else k): v for k, v in self.poses.items()}
        self.save()

    def copy(self, name: str, new: str) -> Pose:
        p = self.get(name)
        new = check_name(new)
        if new in self.poses:
            raise StoreError(f"자세 '{new}' 가 이미 있습니다")
        self.poses[new] = Pose(list(p.angles), list(p.coords) if p.coords else None, p.gripper, p.memo, p.source, now_str())
        self.save()
        return self.poses[new]

    def delete(self, name: str):
        self.get(name)
        del self.poses[name]
        self.save()
