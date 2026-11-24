"""Check new consultation folders under docs/협의/ (D-004 folder rules)."""

import os
from pathlib import Path, PurePosixPath
import re
import subprocess


ROOT = ("docs", "협의")
SKIP_FOLDERS = {"_양식"}
FOLDER = re.compile(r"^\d{4}-\d{2}-\d{2}_.+$")
FILE = re.compile(r"^(요청|회신_R[1-7]|회신_R[1-7]_\d{4}-\d{2}-\d{2})\.md$")
GUIDE = "README.md"
REQUEST_ID = re.compile(r"H-\d{3}-R[1-7]-\d+")
HEAD_LINES = 10


def check(paths, project=Path("."), open_requests=None):
    """Return (errors, warnings, notes) for added or modified files in consultation folders.

    Files directly under docs/협의/ (the old 17 documents and 목록.md) and the
    _양식 folder are not checked. Deleted paths are ignored. A reply whose
    요청.md is not in the merge checkout is looked up in open PRs: found gives
    a note, not found or a failed lookup gives a warning. Neither fails the check.
    """
    open_requests = open_requests or globals()["open_requests"]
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

    missing = [
        folder for folder in sorted(reply_folders)
        if not (project / Path(*ROOT) / folder / "요청.md").is_file()
    ]
    notes = []
    if missing:
        try:
            requests = open_requests()
        except Exception as error:  # 조회 실패는 검사를 실패시키지 않고 기존 경고로 처리한다.
            requests = None
            print(f"::notice::열린 PR의 요청.md 조회 실패, 기존 경고로 처리: {error}")
        for folder in missing:
            path = "/".join((*ROOT, folder, "요청.md"))
            numbers = sorted((requests or {}).get(path, ()))
            if numbers:
                prs = ", ".join(f"#{number}" for number in numbers)
                notes.append(f"docs/협의/{folder}/: 요청 PR {prs} 병합 대기 (요청.md가 열린 PR에 있음).")
            else:
                warnings.append(
                    f"docs/협의/{folder}/: 요청.md가 병합 시험본에 없습니다. "
                    "경고: 요청 PR 병합 전이거나 폴더 이름 오타 가능."
                )
    return errors, warnings, notes


def github_open_requests(repository=None, current_pr=None, api=None):
    """Map docs/협의/*/요청.md paths to open PR numbers that add or change them."""
    repository = repository or os.environ["GITHUB_REPOSITORY"]
    current_pr = current_pr if current_pr is not None else os.environ.get("PR_NUMBER")
    api = api or _gh_api
    requests = {}
    for number in api(f"repos/{repository}/pulls?state=open&per_page=100", ".[].number"):
        if str(number) == str(current_pr):
            continue
        for path in api(f"repos/{repository}/pulls/{number}/files?per_page=100", ".[].filename"):
            parts = PurePosixPath(path).parts
            if parts[:2] == ROOT and len(parts) == 4 and parts[3] == "요청.md":
                requests.setdefault(path, set()).add(int(number))
    return requests


def _gh_api(endpoint, jq):
    output = subprocess.run(
        ("gh", "api", "--paginate", endpoint, "--jq", jq),
        check=True, capture_output=True, text=True, encoding="utf-8", timeout=60,
    ).stdout
    return [line for line in output.splitlines() if line]


open_requests = github_open_requests
