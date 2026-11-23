import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


class Cam2AlignmentTests(unittest.TestCase):
    def test_saved_profile_restores_only_under_matching_work_offsets(self):
        marking = Path(__file__).resolve().parents[1]
        with tempfile.TemporaryDirectory() as folder:
            subprocess.run([sys.executable, str(marking / 'cam2/align_test.py'), '--self-test', folder],
                           cwd=marking, check=True, timeout=50)
            result = json.loads((Path(folder) / 'self_test.json').read_text(encoding='utf-8'))
            self.assertTrue(result['profile_survives_window_restart'])
            self.assertTrue(result['changed_wco_rejected_without_motion'])
            self.assertTrue(result['automatic_detect_mark_raise_park_and_verify'])
