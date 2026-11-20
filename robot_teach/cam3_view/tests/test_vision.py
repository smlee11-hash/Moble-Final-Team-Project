import threading
import time
import unittest
import numpy as np

from robot_teach.cam3_view.detection import DetectorSettings
from robot_teach.cam3_view.vision import VisionJob, VisionWorker


def job(sequence):
    return VisionJob(1, sequence, False, np.zeros((30, 30, 3), np.uint8),
                     {"PICK": (0, 0, 30, 30)}, DetectorSettings(), time.monotonic())


def wait_for(predicate, timeout=2):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        result = predicate()
        if result:
            return result
        time.sleep(0.005)
    raise AssertionError("worker result timeout")


class WorkerTests(unittest.TestCase):
    def test_processing_uses_worker_thread_and_queue_returns_same_frame(self):
        seen = []
        owner = threading.get_ident()
        def detector(frame, regions, settings):
            seen.append(threading.get_ident())
            return {"marker": frame}
        worker = VisionWorker(detector)
        worker.start()
        request = job(2)
        try:
            worker.submit(request)
            completed, result = wait_for(worker.take_latest)
            self.assertIs(completed, request)
            self.assertIs(result["marker"], request.frame)
            self.assertNotEqual(seen[0], owner)
        finally:
            worker.close()

    def test_pending_frames_are_coalesced_without_building_a_backlog(self):
        entered, release = threading.Event(), threading.Event()
        seen = []
        def detector(frame, regions, settings):
            seen.append(int(frame[0, 0, 0]))
            if len(seen) == 1:
                entered.set()
                release.wait(timeout=2)
            return {}
        worker = VisionWorker(detector)
        worker.start()
        try:
            request = job(1)
            request.frame[:] = 1
            worker.submit(request)
            self.assertTrue(entered.wait(timeout=2))
            for sequence in (2, 3):
                request = job(sequence)
                request.frame[:] = sequence
                worker.submit(request)
            release.set()
            wait_for(lambda: len(seen) == 2)
            self.assertEqual(seen, [1, 3])
        finally:
            release.set()
            worker.close()

    def test_exception_returns_unknown_and_close_rejects_late_jobs(self):
        def broken(*args):
            raise ValueError("test failure")
        worker = VisionWorker(broken)
        worker.start()
        try:
            worker.submit(job(1))
            _, result = wait_for(worker.take_latest)
            self.assertEqual(result["PICK"].state, "UNKNOWN")
        finally:
            worker.close()
        self.assertFalse(worker.submit(job(2)))


if __name__ == "__main__":
    unittest.main()
