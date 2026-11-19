import unittest
import cv2
import numpy as np
from r5.vision import detect, synthetic_frame
from r5.geometry import FIDS, transform

class RecognitionTests(unittest.TestCase):
    def test_enclosing_paper_outline_at_cardinal_angles(self):
        for angle in (0,90,180,270):
            with self.subTest(angle=angle):
                f,pose=synthetic_frame(angle=angle)
                paper=transform(pose,[[-12,12],[12,12],[12,-12],[-12,-12]]).round().astype(np.int32)
                cv2.polylines(f,[paper],True,(70,70,70),2)
                found=detect(f)
                self.assertIsNotNone(found)
                self.assertLess(np.max(np.linalg.norm(found.fiducials-transform(pose,FIDS),axis=1)),1.5)
    def test_small_rotated_frame(self):
        for angle in (0,90,180,270):
            f,pose=synthetic_frame(angle=angle);small=cv2.resize(f,(400,320),interpolation=cv2.INTER_AREA)
            found=detect(small);self.assertIsNotNone(found)
            self.assertLess(np.max(np.linalg.norm(found.fiducials-transform(pose,FIDS)*.4,axis=1)),1.5)
    def test_two_independent_wafers_are_ambiguous(self):
        f,_=synthetic_frame(angle=90)
        self.assertIsNone(detect(np.hstack([f,f])))
    def test_ring_removed_cannot_keep_previous_pose(self):
        f,pose=synthetic_frame(angle=180);self.assertIsNotNone(detect(f))
        xy=transform(pose,[FIDS[0]])[0].round().astype(int)
        cv2.circle(f,tuple(xy),16,(255,255,252),-1)
        self.assertIsNone(detect(f))
