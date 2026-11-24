"""Select PR suites and summarize the checks for one tested merge commit."""

import json
import os
from pathlib import Path, PurePosixPath
import subprocess
import sys

import hyeop_docs


SUITES = {
    "r1": "R1 빌드·모의 통합",
    "r2": "R2 UNO 컴파일·타이밍",
    "inspection": "R3 CAM1 검사",
    "robot": "R4 로봇",
    "marking": "R5 마킹",
    "mes": "R6 MES·배차",
    "agv": "AGV Python 가상 주행",
    "wpf": "R7 WPF",
    "interop": "R1·MES 연동",
}

PREFIX_CHECKS = {
    "line_controller/": {"r1", "mes", "wpf", "interop"},
    "tests/line_integration/": {"r1"},
    "firmware/arduino/": {"r2"},
    "inspection/": {"inspection"},
    "inspection/r3/": {"r1", "interop"},
    "robot_teach/": {"robot"},
    "marking/": {"marking"},
    "marking/cam2/r1_link.py": {"r1", "interop"},
    "mes/": {"mes", "interop"},
    "agv/dispatcher/": {"mes"},
    "agv/": {"agv"},
    "wpf_hmi/": {"wpf"},
    "contracts/": {"r1", "mes", "wpf", "interop"},
    "contracts/messages/": {"inspection", "marking"},
    "tests/merge_readiness/test_cam1_readiness.py": {"inspection"},
    "tests/merge_readiness/arduino/": {"r2"},
    "tests/merge_readiness/interop/": {"interop"},
}


def make_plan(paths, cpp_available=False):
    selected, uncovered = set(), []
    changes_protocol = False
    for path in paths:
        if path.startswith("contracts/"):
            changes_protocol = True
        parts = PurePosixPath(path).parts
        if "docs" in parts[:-1] or path.lower().endswith(".md"):
            continue
        if path == "pytest.ini":
            selected.update(("inspection", "robot", "marking", "agv"))
            continue
        if path.startswith((".github/", "tests/merge_readiness/")) and not any(
            path.startswith(prefix) for prefix in PREFIX_CHECKS
        ):
            selected.update(SUITES)
            continue
        if path in (".gitattributes", ".gitignore"):
            selected.update(SUITES)
            continue
        matches = set().union(*(
            suites for prefix, suites in PREFIX_CHECKS.items() if path.startswith(prefix)
        ))
        if matches:
            selected.update(matches)
        else:
            uncovered.append(path)

    return {
        "suites": [suite for suite in SUITES if suite in selected],
        "cpp": cpp_available and "inspection" in selected,
        "uncovered": sorted(uncovered),
        "contracts": changes_protocol,
    }


def cam1_cpp_available(project=Path(".")):
    folder = project / "inspection" / "cpp_pass_lab"
    has_build = (folder / "build.bat").is_file()
    if not has_build and any(folder.glob("*.cpp")):
        raise RuntimeError("CAM1 C++ 소스에 필요한 build.bat를 찾을 수 없습니다.")
    return has_build


def git(*args):
    return subprocess.check_output(("git", *args))


def tested_merge_parents(merge, event_head, current_base, current_head):
    parents = git("rev-list", "--parents", "-n", "1", "HEAD").decode().split()
    if len(parents) != 3 or parents[0] != merge:
        raise RuntimeError("체크아웃한 커밋이 이 실행의 PR 병합 시험본과 일치하지 않습니다.")
    _, base, head = parents
    if head != event_head:
        raise RuntimeError("병합 시험본의 두 번째 부모가 이 실행의 PR 커밋과 일치하지 않습니다.")
    if (base, head) != (current_base, current_head):
        raise RuntimeError("병합 시험본의 부모가 현재 main·PR 커밋과 일치하지 않습니다.")
    return base, head


def write_plan():
    merge = os.environ["GITHUB_SHA"]
    base, head = tested_merge_parents(
        merge, os.environ["PR_HEAD"], os.environ["CURRENT_BASE"], os.environ["CURRENT_HEAD"]
    )
    subprocess.run(("git", "diff", "--check", base, merge, "--"), check=True)
    changes = git("diff", "--name-only", "--no-renames", "-z", base, merge, "--")
    paths = [os.fsdecode(path) for path in changes.split(b"\0") if path]
    plan = make_plan(paths)
    if "inspection" in plan["suites"]:
        plan["cpp"] = cam1_cpp_available()
    plan["hyeop_errors"], plan["hyeop_warnings"], plan["hyeop_notes"] = hyeop_docs.check(paths)
    for message in plan["hyeop_notes"]:
        print(f"::notice::협의 문서: {message}")
    for message in plan["hyeop_errors"]:
        print(f"::error::협의 문서: {message}")
    for message in plan["hyeop_warnings"]:
        print(f"::warning::협의 문서: {message}")
    plan.update(base=base, head=head, merge=merge)
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        print("plan=" + json.dumps(plan, ensure_ascii=True, separators=(",", ":")), file=output)


def evaluate(plan, outcomes, current_base, current_head):
    selected = plan["suites"]
    failures = [SUITES[key] + " 검사 미통과" for key in selected if outcomes.get(key) != "success"]
    if plan["uncovered"]:
        failures.append("자동 검사 대상에 등록되지 않은 파일이 있습니다.")
    if plan.get("hyeop_errors"):
        failures.append("협의 문서 폴더·파일 이름 또는 요청 ID 규칙을 지키지 않았습니다.")
    if current_base != plan["base"] or current_head != plan["head"]:
        failures.append("검사 중 main 또는 PR 커밋이 바뀌었습니다. 최신 조합으로 확인해야 합니다.")
    return failures


def write_report():
    needs = json.loads(os.environ["NEEDS_RESULTS"])
    scope = needs["scope"]
    with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as summary:
        print("## 병합 준비 검사\n", file=summary)
        if scope["result"] != "success":
            print("변경 범위나 PR 검사본을 확인하지 못했습니다.", file=summary)
            return 1

        plan = json.loads(scope["outputs"]["plan"])
        outcomes = {key: item["result"] for key, item in needs.items()}
        failures = evaluate(plan, outcomes, os.environ["CURRENT_BASE"], os.environ["CURRENT_HEAD"])
        print(f"- main `{plan['base']}` · PR `{plan['head']}`", file=summary)
        print(f"- 병합 시험본 `{plan['merge']}`", file=summary)
        if not plan["suites"] and not plan["uncovered"]:
            print("- 문서만 바뀌어 코드 시험은 생략했습니다.", file=summary)
        for suite in plan["suites"]:
            print(f"- {SUITES[suite]}: {outcomes.get(suite, 'missing')}", file=summary)
        if plan["cpp"]:
            print("- R3 Windows DLL과 C++ 시험을 포함했습니다.", file=summary)
        if plan["contracts"]:
            print("- 공용 계약 변경이 있습니다. 영향을 받는 담당자가 확인합니다.", file=summary)
        if plan["uncovered"]:
            print("\n등록되지 않은 경로:", file=summary)
            for path in plan["uncovered"]:
                print(f"- {path!r}", file=summary)
        if plan.get("hyeop_errors"):
            print("\n협의 문서 규칙 위반:", file=summary)
            for message in plan["hyeop_errors"]:
                print(f"- {message}", file=summary)
        if plan.get("hyeop_warnings"):
            print("\n협의 문서 경고 (실패 아님):", file=summary)
            for message in plan["hyeop_warnings"]:
                print(f"- {message}", file=summary)
        if plan.get("hyeop_notes"):
            print("\n협의 문서 정보:", file=summary)
            for message in plan["hyeop_notes"]:
                print(f"- {message}", file=summary)
        if failures:
            print("\n자동 검사 보류", file=summary)
            for reason in failures:
                print(f"- {reason}", file=summary)
            return 1

        print("\n자동 검사 통과", file=summary)
    return 0


if __name__ == "__main__":
    match sys.argv[1:]:
        case ["plan"]:
            write_plan()
        case ["report"]:
            sys.exit(write_report())
        case _:
            sys.exit("사용법: merge_ready.py plan | report")
