"""정답표(SAMPLES)와 치수(P)를 assets/sample_sheet/wafer_v02.py 에서 읽는다.

wafer_v02.py 는 import 하면 PDF·STL 생성까지 실행되므로, 실행하지 않고 소스 코드만 분석(ast)한다.
정답표가 바뀌어도 이 파일은 고칠 필요 없음.
"""
from __future__ import annotations

import ast
import io
import zipfile
from functools import lru_cache
from pathlib import Path

import numpy as np
from PIL import Image

from ..core.geometry import LABEL_TO_STATE
from ..settings import PKG_DIR

WAFER_PY = PKG_DIR / "assets" / "sample_sheet" / "wafer_v02.py"
PATTERN_ZIP = PKG_DIR / "assets" / "sample_sheet" / "3배선패턴_PNG.zip"
SHEET_PNG = PKG_DIR / "assets" / "sample_sheet" / "웨이퍼시편_사각스티커_v0.2.png"

DIE_KINDS = ("정상", "끊김", "브리지", "패드누락")


def _assign(tree: ast.Module, name: str) -> ast.expr:
    for node in tree.body:
        if isinstance(node, ast.Assign) and any(isinstance(t, ast.Name) and t.id == name for t in node.targets):
            return node.value
    raise KeyError(f"{WAFER_PY.name} 에서 {name} 를 찾지 못했습니다")


@lru_cache(maxsize=1)
def _tree() -> ast.Module:
    return ast.parse(WAFER_PY.read_text(encoding="utf-8"))


@lru_cache(maxsize=1)
def load_samples() -> list[tuple[int, dict[int, str]]]:
    """[(원판 번호, {다이 번호: '끊김' 등}), ...] — 없는 다이는 정상."""
    return ast.literal_eval(_assign(_tree(), "SAMPLES"))


@lru_cache(maxsize=1)
def load_params() -> dict:
    """wafer_v02.py 의 P = dict(...)"""
    node = _assign(_tree(), "P")
    if isinstance(node, ast.Call) and getattr(node.func, "id", None) == "dict":
        return {kw.arg: ast.literal_eval(kw.value) for kw in node.keywords}
    return ast.literal_eval(node)


def truth_states(defects: dict[int, str]) -> dict[int, str]:
    """{1: '끊김'} → {1: 'OPEN', 2: 'OK', 3: 'OK', 4: 'OK'}"""
    return {d: LABEL_TO_STATE[defects.get(d, "정상")] for d in (1, 2, 3, 4)}


@lru_cache(maxsize=1)
def load_die_images() -> dict[str, np.ndarray]:
    """팀원 3배선 패턴 단일 다이 PNG (회색조, 1200×1200). 압축을 풀지 않고 zip 에서 바로 읽는다."""
    with zipfile.ZipFile(PATTERN_ZIP) as z:
        return {k: np.array(Image.open(io.BytesIO(z.read(f"단일다이_{k}.png"))).convert("L")) for k in DIE_KINDS}
