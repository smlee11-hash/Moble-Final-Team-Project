import threading
import time
import unittest
import cv2
import numpy as np
from r5.preview import PreviewDetector,detect_preview
from r5.vision import synthetic_frame
from r5.geometry import FIDS,transform


class PreviewTests(unittest.TestCase):
    def test_large_frame_detection_returns_original_pixels(self):
        frame,pose=synthetic_frame(angle=85)
        big=cv2.resize(frame,(3000,2400))
        found=detect_preview(big)
        self.assertIsNotNone(found)
        expected=transform(pose,FIDS)*3
        self.assertLess(np.max(np.linalg.norm(found.fiducials-expected,axis=1)),3)

    def test_slow_worker_replaces_pending_frames_without_queue_backlog(self):
        entered=threading.Event();release=threading.Event();seen=[]
        def slow(frame):
            seen.append(frame)
            if frame==1:entered.set();release.wait(2)
            return frame
        worker=PreviewDetector(slow)
        try:
            worker.submit(1,1);self.assertTrue(entered.wait(1))
            for n in range(2,50):worker.submit(n,n)
            release.set();deadline=time.monotonic()+2
            while (worker.latest() is None or worker.latest()[0]!=49) and time.monotonic()<deadline:time.sleep(.01)
            self.assertEqual(seen,[1,49]);self.assertEqual(worker.latest()[1],49)
        finally:release.set();worker.close()

    def test_invalidated_inflight_result_cannot_reappear(self):
        entered=threading.Event();release=threading.Event()
        def slow(frame):entered.set();release.wait(2);return frame
        worker=PreviewDetector(slow)
        try:
            worker.submit(1,1);self.assertTrue(entered.wait(1));worker.invalidate();release.set();time.sleep(.05)
            self.assertIsNone(worker.latest())
        finally:release.set();worker.close()

    def test_error_is_reported_without_killing_worker(self):
        def fail(frame):raise ValueError('test failure')
        worker=PreviewDetector(fail)
        try:
            worker.submit(1,1);deadline=time.monotonic()+1
            while worker.latest() is None and time.monotonic()<deadline:time.sleep(.01)
            self.assertEqual(worker.latest()[3],'test failure')
        finally:worker.close()
