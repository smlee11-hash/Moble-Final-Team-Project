from pathlib import Path
from tempfile import TemporaryDirectory
import subprocess
import unittest

from hyeop_docs import check, github_open_requests
from merge_ready import evaluate, make_plan


HEADER = "> 상태: 참고 · 담당: R4 김상원 · 최종 수정: 2026-11-24\n> 시작자: R1 · 회신자: R4 · 요청 ID: `H-001-R4-1`\n\n# 회신\n"
REQUEST = "docs/협의/2026-11-24_수동점검/요청.md"
REPLY = "docs/협의/2026-11-24_수동점검/회신_R5.md"


def no_open_requests():
    return {}


def unreachable():
    raise AssertionError("요청.md가 시험본에 있으면 열린 PR을 조회하지 않아야 합니다.")


class HyeopDocsTests(unittest.TestCase):
    def setUp(self):
        self._directory = TemporaryDirectory()
        self.project = Path(self._directory.name)

    def tearDown(self):
        self._directory.cleanup()

    def write(self, path, text=HEADER):
        file = self.project / path
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_text(text, encoding="utf-8")
        return path

    def run_check(self, *paths, open_requests=no_open_requests):
        return check(paths, self.project, open_requests)

    def test_valid_request_and_replies_pass(self):
        paths = [
            self.write(REQUEST),
            self.write("docs/협의/2026-11-24_수동점검/회신_R4.md"),
            self.write("docs/협의/2026-11-24_수동점검/회신_R4_2026-11-26.md"),
            self.write("docs/협의/2026-11-24_수동점검/회신_R1_2026-11-26.md"),
            self.write("docs/협의/2026-11-24_수동점검/README.md", "# 안내\n"),
        ]
        self.assertEqual(self.run_check(*paths), ([], [], []))

    def test_old_root_files_list_and_templates_are_not_checked(self):
        paths = [
            self.write("docs/협의/R1_R4_운전설계_초안.md", "# 예전 문서\n"),
            self.write("docs/협의/목록.md", "# 목록\n"),
            self.write("docs/협의/_양식/회신.md", "# 양식\n"),
            self.write("docs/결정사항.md", "# 결정\n"),
        ]
        self.assertEqual(self.run_check(*paths), ([], [], []))

    def test_bad_folder_and_file_names_fail(self):
        for path in (
            "docs/협의/수동점검/요청.md",
            "docs/협의/2026-11-24/요청.md",
            "docs/협의/2026-11-24_수동점검/회신_R8.md",
            "docs/협의/2026-11-24_수동점검/회신R4.md",
            "docs/협의/2026-11-24_수동점검/회신_R4_11-26.md",
            "docs/협의/2026-11-24_수동점검/메모.md",
            "docs/협의/2026-11-24_수동점검/첨부/요청.md",
        ):
            with self.subTest(path=path):
                self.write(REQUEST)
                errors, _, _ = self.run_check(self.write(path))
                self.assertTrue(errors)

    def test_request_id_must_be_in_first_ten_lines(self):
        late = "\n" * 10 + "요청 ID: H-001-R4-1\n"
        for text in ("# 회신\n요청 ID 없음\n", "H-1-R4-1\n", late):
            with self.subTest(text=text[:20]):
                errors, _, _ = self.run_check(self.write(REQUEST, text))
                self.assertTrue(errors)

    def test_deleted_paths_are_ignored(self):
        self.assertEqual(self.run_check("docs/협의/잘못된폴더/메모.md"), ([], [], []))

    # 회신의 요청.md 찾기: main(병합 시험본) / 열린 PR / 어디에도 없음 / API 실패

    def test_request_in_merge_checkout_needs_no_lookup(self):
        self.write(REQUEST)
        result = self.run_check(self.write(REPLY), open_requests=unreachable)
        self.assertEqual(result, ([], [], []))

    def test_request_in_open_pr_is_information(self):
        result = self.run_check(self.write(REPLY), open_requests=lambda: {REQUEST: {57}})
        self.assertEqual(result[:2], ([], []))
        self.assertEqual(len(result[2]), 1)
        self.assertIn("요청 PR #57 병합 대기", result[2][0])

    def test_request_nowhere_warns_about_folder_name(self):
        other = {"docs/협의/2026-11-24_수동 점검/요청.md": {57}}
        errors, warnings, notes = self.run_check(self.write(REPLY), open_requests=lambda: other)
        self.assertEqual((errors, notes), ([], []))
        self.assertEqual(len(warnings), 1)
        self.assertIn("폴더 이름 오타 가능", warnings[0])

    def test_lookup_failure_falls_back_to_warning(self):
        def broken():
            raise subprocess.CalledProcessError(1, "gh api")

        errors, warnings, notes = self.run_check(self.write(REPLY), open_requests=broken)
        self.assertEqual((errors, notes), ([], []))
        self.assertEqual(len(warnings), 1)
        self.assertIn("폴더 이름 오타 가능", warnings[0])

    def test_github_lookup_maps_request_paths_and_skips_current_pr(self):
        files = {
            "55": ["docs/협의/2026-11-24_수동점검/요청.md"],
            "57": ["docs/협의/2026-11-24_수동점검/요청.md", "docs/협의/목록.md", "README.md"],
            "58": ["docs/협의/2026-11-25_다른건/요청.md", "docs/협의/2026-11-25_다른건/회신_R4.md"],
        }

        def api(endpoint, jq):
            if "/files" not in endpoint:
                return list(files)
            return files[endpoint.split("/pulls/")[1].split("/")[0]]

        self.assertEqual(
            github_open_requests("team/repo", current_pr="55", api=api),
            {
                "docs/협의/2026-11-24_수동점검/요청.md": {57},
                "docs/협의/2026-11-25_다른건/요청.md": {58},
            },
        )

    def test_rule_errors_block_merge_but_warnings_and_notes_do_not(self):
        plan = {**make_plan(["docs/협의/x/요청.md"]), "base": "base", "head": "head"}
        quiet = {**plan, "hyeop_warnings": ["경고"], "hyeop_notes": ["정보"]}
        self.assertEqual(evaluate(quiet, {}, "base", "head"), [])
        self.assertTrue(evaluate({**plan, "hyeop_errors": ["오류"]}, {}, "base", "head"))


if __name__ == "__main__":
    unittest.main()
