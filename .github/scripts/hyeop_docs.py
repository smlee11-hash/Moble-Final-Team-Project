"""Check new consultation folders under docs/협의/ (D-004 folder rules)."""

from pathlib import Path, PurePosixPath
import re


ROOT = ("docs", "협의")
SKIP_FOLDERS = {"_양식"}
FOLDER = re.compile(r"^\d{4}-\d{2}-\d{2}_.+$")
FILE = re.compile(r"^(요청|회신_R[1-7]|회신_R[1-7]_\d{4}-\d{2}-\d{2})\.md$")
GUIDE = "README.md"
REQUEST_ID = re.compile(r"H-\d{3}-R[1-7]-\d+")
HEAD_LINES = 10


def check(paths, project=Path(".")):
    """Return (errors, warnings) for added or modified files in consultation folders.

    Files directly under docs/협의/ (the old 17 documents and 목록.md) and the
    _양식 folder are not checked. Deleted paths are ignored.
    """
    errors, warnings = [], []
    reply_folders = set()
    for path in sorted(set(paths)):
        parts = PurePosixPath(path).parts
        if parts[:2] != ROOT or len(parts) < 4 or parts[2] in SKIP_FOLDERS:
            continue
        file = project / path
        if not file.is_file():
            continue
        folder = parts[2]
        if not FOLDER.match(folder):
            errors.append(f"{path}: 폴더 이름은 'YYYY-MM-DD_주제' 형식이어야 합니다.")
        if len(parts) > 4:
            errors.append(f"{path}: 협의 폴더 안에 하위 폴더를 만들지 않습니다.")
            continue
        name = parts[3]
        if name == GUIDE:
            continue
        if not FILE.match(name):
            errors.append(
                f"{path}: 파일 이름은 요청.md, 회신_Rn.md, 회신_Rn_YYYY-MM-DD.md 중 하나여야 합니다."
            )
            continue
        with file.open(encoding="utf-8", errors="replace") as text:
            head = "".join(line for _, line in zip(range(HEAD_LINES), text))
        if not REQUEST_ID.search(head):
            errors.append(f"{path}: 앞 {HEAD_LINES}줄 안에 요청 ID(H-001-R5-1 형식)가 없습니다.")
        if name.startswith("회신_"):
            reply_folders.add(folder)

    for folder in sorted(reply_folders):
        if not (project / Path(*ROOT) / folder / "요청.md").is_file():
            warnings.append(
                f"docs/협의/{folder}/: 요청.md가 병합 시험본에 없습니다. "
                "경고: 요청 PR 병합 전이거나 폴더 이름 오타입니다."
            )
    return errors, warnings
