from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from hyeop_docs import check
from merge_ready import evaluate, make_plan


HEADER = "> 상태: 참고 · 담당: R4 김상원 · 최종 수정: 2026-11-24\n> 시작자: R1 · 회신자: R4 · 요청 ID: `H-001-R4-1`\n\n# 회신\n"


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

    def run_check(self, *paths):
        return check(paths, self.project)

    def test_valid_request_and_replies_pass(self):
        paths = [
            self.write("docs/협의/2026-11-24_수동점검/요청.md"),
            self.write("docs/협의/2026-11-24_수동점검/회신_R4.md"),
            self.write("docs/협의/2026-11-24_수동점검/회신_R4_2026-11-26.md"),
            self.write("docs/협의/2026-11-24_수동점검/README.md", "# 안내\n"),
        ]
        self.assertEqual(self.run_check(*paths), ([], []))

    def test_old_root_files_list_and_templates_are_not_checked(self):
        paths = [
            self.write("docs/협의/R1_R4_운전설계_초안.md", "# 예전 문서\n"),
            self.write("docs/협의/목록.md", "# 목록\n"),
            self.write("docs/협의/_양식/회신.md", "# 양식\n"),
            self.write("docs/결정사항.md", "# 결정\n"),
        ]
        self.assertEqual(self.run_check(*paths), ([], []))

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
                self.write("docs/협의/2026-11-24_수동점검/요청.md")
                errors, _ = self.run_check(self.write(path))
                self.assertTrue(errors)

    def test_request_id_must_be_in_first_ten_lines(self):
        late = "\n" * 10 + "요청 ID: H-001-R4-1\n"
        for text in ("# 회신\n요청 ID 없음\n", "H-1-R4-1\n", late):
            with self.subTest(text=text[:20]):
                errors, _ = self.run_check(self.write("docs/협의/2026-11-24_수동점검/요청.md", text))
                self.assertTrue(errors)

    def test_reply_without_request_only_warns(self):
        errors, warnings = self.run_check(self.write("docs/협의/2026-11-24_수동점검/회신_R5.md"))
        self.assertEqual(errors, [])
        self.assertEqual(len(warnings), 1)
        self.assertIn("요청 PR 병합 전이거나 폴더 이름 오타", warnings[0])

    def test_reply_finds_request_already_in_merge_checkout(self):
        self.write("docs/협의/2026-11-24_수동점검/요청.md")
        self.assertEqual(self.run_check(self.write("docs/협의/2026-11-24_수동점검/회신_R5.md")), ([], []))

    def test_deleted_paths_are_ignored(self):
        self.assertEqual(self.run_check("docs/협의/잘못된폴더/메모.md"), ([], []))

    def test_rule_errors_block_merge_but_warnings_do_not(self):
        plan = {**make_plan(["docs/협의/x/요청.md"]), "base": "base", "head": "head"}
        self.assertEqual(evaluate({**plan, "hyeop_warnings": ["경고"]}, {}, "base", "head"), [])
        self.assertTrue(evaluate({**plan, "hyeop_errors": ["오류"]}, {}, "base", "head"))


if __name__ == "__main__":
    unittest.main()
