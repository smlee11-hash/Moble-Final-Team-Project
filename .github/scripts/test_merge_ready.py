from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from merge_ready import cam1_cpp_available, evaluate, make_plan, tested_merge_parents


class MergeReadinessTests(unittest.TestCase):
    def test_documentation_does_not_start_device_jobs(self):
        plan = make_plan(["docs/문제목록.md", "firmware/arduino/README.md"], cpp_available=True)
        self.assertEqual(plan["suites"], [])
        self.assertFalse(plan["cpp"])

    def test_firmware_requests_uno_test(self):
        plan = make_plan(["firmware/arduino/R2_Main_Actuator_Test/R2_Main_Actuator_Test.ino"])
        self.assertEqual(plan["suites"], ["r2"])
        self.assertEqual(plan["uncovered"], [])

    def test_probe_interoperability_for_contract_and_r3_mqtt(self):
        for path, expected in (
            ("contracts/dotnet/LineMessages.cs", {"r1", "mes", "wpf", "interop"}),
            ("inspection/r3/mqtt_service.py", {"r1", "inspection", "interop"}),
        ):
            with self.subTest(path=path):
                self.assertEqual(set(make_plan([path], cpp_available=True)["suites"]), expected)
        self.assertTrue(make_plan(["inspection/r3/mqtt_service.py"], cpp_available=True)["cpp"])
        self.assertFalse(make_plan(["wpf_hmi/src/WpfHmi.App/Main.cs"], cpp_available=True)["cpp"])

    def test_cpp_source_requires_its_build_script(self):
        with TemporaryDirectory() as directory:
            project = Path(directory)
            folder = project / "inspection" / "cpp_pass_lab"
            self.assertFalse(cam1_cpp_available(project))
            folder.mkdir(parents=True)
            (folder / "pass_controller.cpp").touch()
            with self.assertRaises(RuntimeError):
                cam1_cpp_available(project)
            (folder / "build.bat").touch()
            self.assertTrue(cam1_cpp_available(project))

    def test_uses_actual_merge_parents_when_they_match_live_refs(self):
        with patch("merge_ready.git", return_value=b"merge live-base pr-head\n"):
            self.assertEqual(
                tested_merge_parents("merge", "pr-head", "live-base", "pr-head"),
                ("live-base", "pr-head"),
            )

    def test_rejects_wrong_checkout_or_pr_parent(self):
        for parents in (b"different base head\n", b"merge base\n", b"merge base head extra\n", b"merge head base\n"):
            with self.subTest(parents=parents), patch("merge_ready.git", return_value=parents):
                with self.assertRaises(RuntimeError):
                    tested_merge_parents("merge", "head", "base", "head")

    def test_rejects_main_or_pr_changed_before_planning(self):
        with patch("merge_ready.git", return_value=b"merge base head\n"):
            for base, head in (("new-base", "head"), ("base", "new-head")):
                with self.subTest(base=base, head=head), self.assertRaises(RuntimeError):
                    tested_merge_parents("merge", "head", base, head)

    def test_pr_reports_skipped_selected_suite_and_moved_main(self):
        plan = {**make_plan(["firmware/arduino/test.ino"]), "base": "base", "head": "head"}
        self.assertEqual(evaluate(plan, {"r2": "success"}, "base", "head"), [])
        for result in ("failure", "skipped", "cancelled"):
            with self.subTest(result=result):
                self.assertTrue(evaluate(plan, {"r2": result}, "base", "head"))
        self.assertTrue(evaluate(plan, {"r2": "success"}, "new-base", "head"))
        self.assertTrue(evaluate(plan, {"r2": "success"}, "base", "new-head"))

    def test_unassigned_code_cannot_pass_as_documentation(self):
        plan = {**make_plan(["future-device/driver.py"]), "base": "base", "head": "head"}
        self.assertEqual(plan["uncovered"], ["future-device/driver.py"])
        self.assertTrue(evaluate(plan, {}, "base", "head"))
