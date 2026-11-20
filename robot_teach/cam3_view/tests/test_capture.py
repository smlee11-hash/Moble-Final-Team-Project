import threading
import unittest
import numpy as np
from robot_teach.cam3_view.capture import Camera


class CaptureTests(unittest.TestCase):
    def test_open_failure_is_unknown_and_releases_capture(self):
        class Closed:
            released = False

            def isOpened(self):
                return False

            def release(self):
                self.released = True

        cap = Closed()
        camera = Camera(0, "any", (640, 480), factory=lambda *args: cap)
        camera.start()
        camera.thread.join(timeout=2)
        frame, received, seq, healthy, reason = camera.snapshot()
        self.assertIsNone(frame)
        self.assertIsNone(received)
        self.assertFalse(healthy)
        self.assertIn("열 수 없습니다", reason)
        self.assertTrue(cap.released)

    def test_frame_copies_are_independent_and_disconnect_invalidates_health(self):
        waiting, release = threading.Event(), threading.Event()

        class FakeCapture:
            image = np.full((30, 40, 3), 120, np.uint8)
            reads = 0
            released = False

            def isOpened(self):
                return True

            def set(self, *args):
                pass

            def read(self):
                self.reads += 1
                if self.reads == 1:
                    return True, self.image
                waiting.set()
                release.wait(timeout=2)
                return False, None

            def release(self):
                self.released = True

        cap = FakeCapture()
        camera = Camera(0, "any", (640, 480), factory=lambda *args: cap)
        camera.start()
        try:
            self.assertTrue(waiting.wait(timeout=2))
            frame, received, seq, healthy, reason = camera.snapshot()
            self.assertTrue(healthy)
            self.assertEqual(seq, 1)
            frame[:] = 0
            self.assertEqual(int(camera.snapshot()[0][0, 0, 0]), 120)
            self.assertEqual(int(cap.image[0, 0, 0]), 120)
        finally:
            camera.done.set()
            release.set()
            self.assertTrue(camera.close())
        self.assertFalse(camera.snapshot()[3])
        self.assertTrue(cap.released)


if __name__ == "__main__":
    unittest.main()
