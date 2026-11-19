from pathlib import Path
import tempfile
import threading
import time
import queue
import unittest
import numpy as np
import cv2
from r5.geometry import Calibration,DIES,FIDS,pose_from_fids,transform,targets_for,validate_target
from r5.vision import detect,synthetic_frame,verify_marks
from r5.camera import Camera
from r5.plotter import Profile,FakePlotter,SerialPlotter,MotionError,parse_status
from r5.workflow import Runner,stable_capture


def fake_profile():return Profile('M5','M3 S90',-50,50,-50,50,-40,-35,900,.05,.1,True)


def fake_calibration(camera):
    pixels=np.array([[120,80],[880,80],[880,720],[120,720],[500,400.]])
    m=np.array([[1/17,0,-500/17],[0,-1/17,400/17],[0,0,1.]])
    c=Calibration.fit(pixels,transform(m,pixels),camera.binding(),[0,0,0]);c.check([600,400],transform(m,[[600,400]])[0]);return c


class GeometryTests(unittest.TestCase):
    def test_die_order(self):self.assertEqual(DIES['D3'],(5.25,-5.25));self.assertEqual(DIES['D4'],(-5.25,-5.25))
    def test_target_reject(self):
        for xy in ([20,5],[float('nan'),3],[-5,-5]):
            with self.assertRaises(ValueError):validate_target('D2',xy)
    def test_affine_roundtrip(self):
        for angle in range(-170,180,25):
            frame,m=synthetic_frame(angle=angle);found=pose_from_fids(transform(m,FIDS))
            self.assertLess(np.max(np.abs(transform(found,list(DIES.values()))-transform(m,list(DIES.values())))),.001)
    def test_calibration_and_independent_point(self):
        p=[[0,0],[200,0],[200,200],[0,200],[100,100]];w=np.array(p)*.1
        c=Calibration.fit(p,w,{'camera':1},[0,0,0]);self.assertFalse(c.usable({'camera':1},[0,0,0]));self.assertLess(c.check([50,70],[5,7]),.001)
        self.assertTrue(c.usable({'camera':1},[0,0,0]));self.assertFalse(c.usable({'camera':2},[0,0,0]));self.assertFalse(c.usable({'camera':1},[1,0,0]))
    def test_calibration_hull(self):
        p=[[0,0],[200,0],[200,200],[0,200]];c=Calibration.fit(p,np.array(p)*.1,{},[0,0,0])
        with self.assertRaises(ValueError):c.project([[300,100]])
        with self.assertRaises(ValueError):c.check([0,0],[0,0])
    def test_degenerate_fit(self):
        with self.assertRaises(ValueError):Calibration.fit([[0,0],[1,1],[2,2],[3,3]],[[0,0],[1,1],[2,2],[3,3]],{},[0,0,0])


class VisionTests(unittest.TestCase):
    def test_synthetic_trace_has_sticker_steps_and_square_pads(self):
        frame,pose=synthetic_frame(angle=0)
        die=np.array(DIES['D1'])
        def dark(offset):
            px=transform(pose,[die+offset])[0].round().astype(int)
            return int(frame[px[1],px[0]].mean())<90
        self.assertTrue(dark([-2.5,2.65]))
        self.assertTrue(dark([2.5,1.75]))
        self.assertFalse(dark([2.5,2.65]))
        self.assertTrue(dark([-2.5,-2.65]))
        self.assertTrue(dark([2.5,-1.75]))
        self.assertFalse(dark([-2.5,-1.75]))
        self.assertTrue(dark([-3.1+.45,2.65+.4]))
    def test_user_sample04_with_trimmed_paper_border(self):
        sample=Path(__file__).resolve().parents[1]/'samples'/'sample04_photo.png'
        frame=cv2.imdecode(np.frombuffer(sample.read_bytes(),np.uint8),cv2.IMREAD_COLOR)
        d=detect(frame);self.assertIsNotNone(d)
        xy=transform(np.linalg.inv(d.pose),[[126,125]])[0]
        self.assertLess(np.linalg.norm(xy-DIES['D1']),.15)
        validate_target('D1',xy)
    def test_rotated_detector(self):
        for angle in [-175,-90,-28,0,14,85,170]:
            with self.subTest(angle=angle):
                frame,m=synthetic_frame(angle=angle,shift=(12,-9));d=detect(frame);self.assertIsNotNone(d)
                self.assertLess(np.max(np.linalg.norm(transform(d.pose,FIDS)-transform(m,FIDS),axis=1)),1.5)
    def test_blank_unknown(self):self.assertIsNone(detect(np.full((800,1000,3),255,np.uint8)))
    def test_new_ink_not_old_pattern(self):
        a,m=synthetic_frame();targets=targets_for(m,['D2','D4']);r=verify_marks(a,m,a,m,targets);self.assertFalse(any(v['verified'] for v in r))
    def test_correct_new_ink(self):
        a,m=synthetic_frame();b,_=synthetic_frame(ink=[DIES['D2'],DIES['D4']]);r=verify_marks(a,m,b,m,targets_for(m,['D2','D4']))
        self.assertTrue(all(v['verified'] for v in r),r)
    def test_wrong_die_not_verified(self):
        a,m=synthetic_frame();b,_=synthetic_frame(ink=[DIES['D3']]);r=verify_marks(a,m,b,m,targets_for(m,['D2']));self.assertFalse(r[0]['verified'])


class Emulator:
    """No physical serial port is opened."""
    def __init__(self,**kwargs):self.rx=queue.Queue();self.writes=[];self.xy=[0.,0.];self.wco=[0.,0.,0.];self.port=None;self.dtr=None;self.rts=None;self.closed=False;self.error_command=None;self.run_status=False
    def open(self):pass
    def write(self,data):
        self.writes.append(data)
        if data==b'?':self.rx.put(f"<{'Run' if self.run_status else 'Idle'}|MPos:{self.xy[0]},{self.xy[1]},0|WCO:0,0,0>\n".encode())
        elif data==b'!':pass
        else:
            cmd=data.decode().strip()
            if cmd=='$$':self.rx.put(b'$13=0\n')
            if cmd=='$G':self.rx.put(b'[GC:G0 G54 G17 G21 G90]\n')
            if cmd.startswith('G1 X'):
                parts=cmd.split();self.xy=[float(parts[1][1:]),float(parts[2][1:])]
            self.rx.put(b'error:2\n' if cmd==self.error_command else b'ok\n')
        return len(data)
    def readline(self):
        try:return self.rx.get(timeout=.02)
        except queue.Empty:return b''
    def close(self):self.closed=True


class PlotterTests(unittest.TestCase):
    def test_status_work_offset(self):self.assertEqual(parse_status('<Idle|MPos:13,24,0|WCO:10,20,0>')['xy'],[3,4])
    def test_profile_no_guessed_commands(self):
        with self.assertRaises(MotionError):Profile().validate()
        p=fake_profile();p.pen_down='G1 X200'
        with self.assertRaises(MotionError):p.validate()
    def test_profile_bounds(self):
        p=fake_profile();p.validate()
        with self.assertRaises(MotionError):p.bounds([51,0])
    def test_real_driver_reads_and_moves_emulator(self):
        serial=Emulator();p=SerialPlotter('EMULATOR',serial_factory=lambda **_:serial)
        try:
            status=p.ready();self.assertEqual(status['xy'],[0,0]);self.assertFalse(any(x.startswith(b'M') or b'$H' in x or b'$X' in x for x in serial.writes))
            p.send('G21 G90');p.move([3,4],fake_profile());self.assertEqual(p.query()['xy'],[3,4])
        finally:p.close()
    def test_error_and_hold(self):
        serial=Emulator();p=SerialPlotter('EMULATOR',serial_factory=lambda **_:serial)
        try:
            serial.error_command='M5'
            with self.assertRaises(MotionError):p.pen(True,fake_profile())
            p.stop();self.assertIn(b'!',serial.writes)
            with self.assertRaises(MotionError):p.send('G1 X2')
        finally:p.close()
    def test_ok_is_not_motion_complete(self):
        serial=Emulator();p=SerialPlotter('EMULATOR',serial_factory=lambda **_:serial)
        try:
            p.ready();serial.run_status=True;p.send('G1 X1 Y1')
            with self.assertRaises(MotionError):p.idle(timeout=.1,expected=[1,1])
            self.assertIn(b'!',serial.writes)
        finally:p.close()
    def test_controller_restart_invalidates_armed_session(self):
        serial=Emulator();p=SerialPlotter('EMULATOR',serial_factory=lambda **_:serial)
        try:
            p.ready();p.expected_epoch=p.epoch;serial.rx.put(b'Grbl 1.1h ready\n')
            deadline=time.monotonic()+1
            while p.epoch==p.expected_epoch and time.monotonic()<deadline:time.sleep(.01)
            with self.assertRaises(MotionError):p.send('M5')
        finally:p.close()


class WorkflowTests(unittest.TestCase):
    def setUp(self):
        self.camera=Camera();self.camera.start();deadline=time.monotonic()+3
        while self.camera.snapshot()[0] is None and time.monotonic()<deadline:time.sleep(.02)
        self.p=FakePlotter();self.temp=tempfile.TemporaryDirectory();self.runner=Runner(self.camera,self.p,fake_profile(),fake_calibration(self.camera),self.temp.name)
    def tearDown(self):self.camera.close();self.p.close();self.temp.cleanup()
    def test_full_cycle_and_evidence(self):
        record,folder=self.runner.run(['D2','D4'],permit=True,session_confirmed=True,tracking_id='test-1')
        self.assertEqual(record['state'],'VERIFIED');self.assertTrue(record['simulated']);self.assertTrue((folder/'before.png').is_file());self.assertTrue((folder/'after.png').is_file());self.assertTrue((folder/'result.json').is_file())
    def test_interlock_rejected_without_motion(self):
        with self.assertRaises(MotionError):self.runner.run(['D2'],permit=False,session_confirmed=True)
        self.assertEqual(self.p.commands,[])
    def test_unverified_session_rejected(self):
        with self.assertRaises(MotionError):self.runner.run(['D2'],permit=True,session_confirmed=False)
        self.assertEqual(self.p.commands,[])
    def test_calibration_changed_rejected(self):
        self.runner.calibration.binding['width']=5
        with self.assertRaises(MotionError):self.runner.run(['D2'],permit=True,session_confirmed=True)
        self.assertEqual(self.p.commands,[])
    def test_outside_workspace_rejected(self):
        self.runner.profile.xmax=1
        with self.assertRaises(MotionError):self.runner.run(['D2'],permit=True,session_confirmed=True)
        self.assertEqual(self.p.commands,[])
    def test_cancel_saves_fault_without_release(self):
        original=self.p.pen
        def cancel_on_down(up,profile):
            if not up:self.p.stop()
            return original(up,profile)
        self.p.pen=cancel_on_down
        with self.assertRaises(MotionError):self.runner.run(['D2'],permit=True,session_confirmed=True)
        import json
        record=json.loads(next(Path(self.temp.name).rglob('result.json')).read_text(encoding='utf-8'));self.assertFalse(record['release_ready']);self.assertEqual(record['state'],'CANCELLED')
    def test_camera_watchdog_holds_during_pen_action(self):
        original_pen=self.p.pen;original_snapshot=self.camera.snapshot
        def disconnect_on_down(up,profile):
            if not up:
                def stale():
                    image,_=original_snapshot();return image,time.monotonic()-2
                self.camera.snapshot=stale
                self.p.pause(.5)
            original_pen(up,profile)
        self.p.pen=disconnect_on_down
        with self.assertRaises(MotionError):self.runner.run(['D2'],permit=True,session_confirmed=True)
        self.assertTrue(self.p.cancel.is_set())
