"""Capture negotiation checks use fake drivers, never a physical camera."""
import sys
import threading
import time
import unittest
from unittest.mock import patch
import cv2
import numpy as np
from r5.camera import Camera


class Driver:
    def __init__(self, api=cv2.CAP_MSMF, opened=True, readable=True):
        self.api=api;self.opened=opened;self.readable=readable;self.released=False
        self.calls=[];self.props={};self.threads=[]
        self.image=np.full((240,320,3),72,np.uint8)

    def isOpened(self):return self.opened
    def set(self,prop,value):
        self.calls.append((prop,value));self.threads.append(threading.get_ident())
        self.props[prop]=value
        return prop not in (cv2.CAP_PROP_FOCUS,cv2.CAP_PROP_AUTOFOCUS)
    def get(self,prop):
        self.threads.append(threading.get_ident());return self.props.get(prop,0)
    def getBackendName(self):return 'MSMF' if self.api==cv2.CAP_MSMF else 'DSHOW'
    def read(self):
        self.threads.append(threading.get_ident());time.sleep(.003)
        return self.readable,self.image.copy() if self.readable else None
    def release(self):self.released=True


class CameraQualityTests(unittest.TestCase):
    def test_default_no_forced_codec_and_actual_dimensions(self):
        driver=Driver();camera=Camera()
        with patch('r5.camera.cv2.VideoCapture',return_value=driver),patch('r5.camera.sys.platform','win32'):
            cap,frame,meta=camera._open(0,1920,1080,'MSMF','AUTO',True)
        self.assertNotIn(cv2.CAP_PROP_FOURCC,[p for p,v in driver.calls])
        self.assertIn((cv2.CAP_PROP_AUTOFOCUS,1),driver.calls)
        self.assertFalse(meta['startup_settings']['autofocus']['accepted'])
        self.assertEqual(meta['actual_resolution'],[320,240])
        self.assertEqual(meta['requested_resolution'],[1920,1080])
        self.assertEqual(frame.shape,(240,320,3));cap.release()

    def test_explicit_codec_before_dimensions_no_exposure_override(self):
        driver=Driver();camera=Camera()
        with patch('r5.camera.cv2.VideoCapture',return_value=driver):
            cap,_,_=camera._open(0,640,480,'DSHOW','MJPG',False)
        self.assertEqual(driver.calls[0][0],cv2.CAP_PROP_FOURCC)
        self.assertEqual([p for p,v in driver.calls],[cv2.CAP_PROP_FOURCC,cv2.CAP_PROP_FRAME_WIDTH,cv2.CAP_PROP_FRAME_HEIGHT,cv2.CAP_PROP_FOURCC])
        cap.release()

    def test_auto_fallback_releases_failed_first_driver(self):
        bad=Driver(readable=False);good=Driver(api=cv2.CAP_DSHOW);camera=Camera()
        with patch('r5.camera.sys.platform','win32'),patch('r5.camera.cv2.VideoCapture',side_effect=[bad,good]):
            cap,_,meta=camera._open(0,640,480,'AUTO','AUTO',False)
        self.assertTrue(bad.released);self.assertEqual(meta['backend'],'DSHOW')
        self.assertEqual(len(meta['fallback_messages']),1);cap.release()

    def test_explicit_backend_does_not_silently_switch(self):
        bad=Driver(opened=False)
        with patch('r5.camera.cv2.VideoCapture',return_value=bad) as factory:
            with self.assertRaises(RuntimeError):Camera()._open(0,640,480,'MSMF','AUTO',True)
        self.assertEqual(factory.call_count,1);self.assertTrue(bad.released)

    def test_controls_run_on_capture_thread_and_invalidate_binding(self):
        driver=Driver();camera=Camera()
        with patch('r5.camera.cv2.VideoCapture',return_value=driver):
            camera.start(False,backend='MSMF',pixel_format='AUTO')
            try:
                deadline=time.monotonic()+3
                while not camera.details() and time.monotonic()<deadline:time.sleep(.01)
                before=camera.binding()
                camera.control('focus',33)
                while not camera.details().get('control_results') and time.monotonic()<deadline:time.sleep(.01)
                self.assertEqual(camera.binding()['optics_revision'],before['optics_revision']+1)
                result=camera.details()['control_results'][-1]
                self.assertEqual(result['action'],'focus');self.assertFalse(result['accepted'])
                self.assertEqual(len(set(driver.threads)),1)
                self.assertNotEqual(driver.threads[0],threading.get_ident())
                with self.assertRaises(ValueError):camera.control('settings')
            finally:camera.close()
        self.assertTrue(driver.released)

    def test_manual_focus_is_requested_before_the_first_frame(self):
        driver = Driver(api=cv2.CAP_DSHOW)
        camera = Camera()
        first_read = driver.read

        def read_after_focus():
            self.assertIn((cv2.CAP_PROP_AUTOFOCUS, 0), driver.calls)
            self.assertIn((cv2.CAP_PROP_FOCUS, 33), driver.calls)
            return first_read()

        with patch('r5.camera.cv2.VideoCapture', return_value=driver), patch.object(driver, 'read', read_after_focus):
            cap, _, metadata = camera._open(0, 1920, 1080, 'DSHOW', 'MJPG', False, 30, focus=33)
        self.addCleanup(cap.release)
        self.assertEqual(metadata['startup_settings']['focus']['requested'], 33)
        self.assertFalse(metadata['startup_settings']['focus']['accepted'])

    def test_selected_exposure_is_applied_and_auto_is_restored_on_close(self):
        driver = Driver(api=cv2.CAP_DSHOW)
        camera = Camera()
        with patch('r5.camera.cv2.VideoCapture', return_value=driver):
            try:
                camera.start(False, exposure=-7)
                deadline = time.monotonic() + 3
                while not camera.details() and time.monotonic() < deadline:
                    time.sleep(.01)
                exposure = camera.details()['startup_settings']['exposure']
                self.assertEqual(exposure, {'requested': -7, 'accepted': True, 'read': -7})
                self.assertIsNotNone(camera.snapshot(False)[0])
            finally:
                camera.close()
        self.assertIn((cv2.CAP_PROP_EXPOSURE, -7), driver.calls)
        self.assertEqual(driver.calls[-1], (cv2.CAP_PROP_AUTO_EXPOSURE, 1))
        self.assertTrue(driver.released)

    def test_codec_is_reasserted_after_fps_to_prevent_yuy2_reset(self):
        driver=Driver();camera=Camera()
        with patch('r5.camera.cv2.VideoCapture',return_value=driver):
            cap,_,meta=camera._open(0,1920,1080,'DSHOW','MJPG',True,30)
        self.assertEqual(driver.calls[-1],(cv2.CAP_PROP_FOURCC,cv2.VideoWriter_fourcc(*'MJPG')))
        self.assertIn((cv2.CAP_PROP_FPS,30),driver.calls)
        self.assertEqual(meta['fourcc'],'MJPG');cap.release()


if __name__=='__main__':unittest.main()
