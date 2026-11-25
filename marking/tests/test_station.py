from pathlib import Path
import tempfile
import threading
import time
import queue
import unittest
from unittest.mock import patch
import numpy as np
import cv2
from r5.geometry import Calibration,DIES,FIDS,pose_from_fids,transform,targets_for,validate_target
from r5.vision import detect,synthetic_frame,verify_marks
from r5.camera import Camera
from r5.defects import Inspection, inspect_wafer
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
    def test_sticker_v02_2_sample04_is_normal_and_sample06_has_d1_open(self):
        root=Path(__file__).resolve().parents[1]
        samples=[
            (root/'tests'/'fixtures'/'sticker_v02_2_sample04.png', 'NO_DEFECT', ['OK']*4, []),
            (root/'samples'/'sticker_v02_2_sample06.png', 'NG', ['OPEN','OK','OK','OK'], ['D1']),
        ]
        for path,state,die_states,targets in samples:
            with self.subTest(sample=path.name):
                frame=cv2.imdecode(np.frombuffer(path.read_bytes(),np.uint8),cv2.IMREAD_COLOR)
                detection=detect(frame)
                self.assertIsNotNone(detection)
                inspection=inspect_wafer(frame,detection.pose)
                self.assertEqual(inspection.state,state,inspection.reason)
                self.assertEqual([row['state'] for row in inspection.rows],die_states)
                self.assertEqual(list(inspection.targets),targets)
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
    grbl_units='$13=0'
    fluidnc_units=None
    wco_delay=0
    z=0.0
    pin_state=''
    pin_on_jog=''
    z_config={}
    state='Idle'
    y_config=None
    home_wrong_pin=False
    home_alarm=None

    def open(self):pass
    def write(self,data):
        self.writes.append(data)
        if data==b'?':
            wco='|WCO:0,0,0' if self.writes.count(b'?')>self.wco_delay else ''
            self.rx.put(f"<{'Run' if self.run_status else self.state}|MPos:{self.xy[0]},{self.xy[1]},{self.z}{wco}{self.pin_state}>\n".encode())
        elif data==b'!':pass
        else:
            cmd=data.decode().strip()
            if cmd=='$$' and self.grbl_units:self.rx.put((self.grbl_units+'\n').encode())
            if cmd=='$/report_inches' and self.fluidnc_units is not None:
                self.rx.put((f'$/report_inches={self.fluidnc_units}\n').encode())
            if cmd in self.z_config:self.rx.put(f'{cmd}={self.z_config[cmd]}\n'.encode())
            if self.y_config is not None:
                if cmd==SerialPlotter.Y_TRAVEL+'=50':self.y_config[SerialPlotter.Y_TRAVEL]='50.000'
                if cmd in self.y_config:self.rx.put(f'{cmd}={self.y_config[cmd]}\n'.encode())
                if cmd=='$HY':
                    if self.home_wrong_pin:
                        self.state='Home';self.pin_state='|Pn:X'
                    elif self.home_alarm:
                        self.state='Alarm'
                        self.rx.put(f'{self.home_alarm}\n'.encode())
                    else:self.rx.put(b'[MSG:Homed:Y]\n')
            if cmd.startswith('G53 G1 Z'):self.z=float(cmd.split()[2][1:])
            if cmd.startswith('$J=G91 G21 '):
                for coordinate in cmd.split()[2:-1]:
                    self.xy['XY'.index(coordinate[0])]+=float(coordinate[1:])
                self.pin_state=self.pin_on_jog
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
    def test_usb_read_failure_blocks_further_serial_commands(self):
        class LostPort(Emulator):
            def readline(self):
                while not self.writes and not self.closed:time.sleep(.01)
                raise PermissionError('ClearCommError failed')

        serial=LostPort()
        plotter=SerialPlotter('EMULATOR',serial_factory=lambda **_:serial)
        try:
            with self.assertRaisesRegex(MotionError,'USB 읽기 실패'):
                plotter.read_status()
            self.assertTrue(plotter.cancel.is_set())
            with self.assertRaisesRegex(MotionError,'USB 읽기 실패'):
                plotter.send('G1 X1')
            self.assertEqual(serial.writes,[b'?'])
        finally:
            plotter.close()
    def test_status_query_retries_after_corrupted_reply(self):
        class CorruptFirstReply(Emulator):
            def write(self,data):
                if data==b'?' and not self.writes:
                    self.writes.append(data)
                    self.rx.put(b'\xff'*60+b':0,0>\r\n')
                    return len(data)
                return super().write(data)

        serial=CorruptFirstReply()
        serial.state='Alarm'
        logs=[]
        plotter=SerialPlotter('EMULATOR',log=logs.append,serial_factory=lambda **_:serial)
        try:
            self.assertEqual(plotter.read_status(timeout=.9)['state'],'Alarm')
            self.assertEqual(serial.writes,[b'?',b'?'])
            self.assertTrue(any('손상된 응답' in line for line in logs))
            self.assertFalse(any('\ufffd' in line for line in logs))
        finally:
            plotter.close()
    def test_status_reader_keeps_partial_line_until_newline(self):
        class SplitReply(Emulator):
            def write(self,data):
                if data==b'?':
                    self.writes.append(data)
                    self.rx.put(b'<partial|MPos:0,0,0>\r\n')
                    self.rx.put(b'<Alarm|MPos:0,')
                    self.rx.put(b'0,0|Pn:Y>\r\n')
                    return len(data)
                return super().write(data)

        serial=SplitReply()
        plotter=SerialPlotter('EMULATOR',serial_factory=lambda **_:serial)
        try:
            self.assertEqual(plotter.read_status()['pins'],'Y')
            self.assertEqual(plotter.corrupt_replies,1)
            self.assertEqual(serial.writes,[b'?'])
        finally:
            plotter.close()
    def test_alarm_allows_read_only_diagnostics_and_blocks_motion(self):
        serial=Emulator()
        serial.state='Alarm'
        serial.wco_delay=2
        plotter=SerialPlotter('EMULATOR',serial_factory=lambda **_:serial)
        try:
            self.assertEqual(plotter.read_status()['state'],'Alarm')
            serial.pin_state='|Pn:X'
            self.assertIn('|Pn:X',plotter.read_status()['raw'])
            with self.assertRaisesRegex(MotionError,'Alarm'):
                plotter.ready()
            with self.assertRaisesRegex(MotionError,'Alarm'):
                plotter.send('G1 X1')
            self.assertEqual(serial.writes,[b'?',b'?'])
        finally:
            plotter.close()
    def test_y_trial_applies_only_requested_temporary_setting_then_homes_y(self):
        serial=Emulator();serial.state='Alarm'
        serial.y_config={SerialPlotter.Y_TRAVEL:'1000.000',SerialPlotter.Y_SEEK_SCALER:'1.100',
                         SerialPlotter.Y_SINGLE_AXIS:'true'}
        plotter=SerialPlotter('EMULATOR',serial_factory=lambda **_:serial)
        try:
            with self.assertRaisesRegex(MotionError,'50 mm'):
                plotter.home_y_trial()
            self.assertNotIn(b'$HY\n',serial.writes)
            self.assertEqual(plotter.apply_y_trial()[1:],(50,1.1))
            self.assertNotIn(b'$HY\n',serial.writes)
            self.assertEqual(plotter.home_y_trial()['state'],'Alarm')
            movement=[line for line in serial.writes if line.startswith(b'$H')]
            self.assertEqual(movement,[b'$HY\n'])
            self.assertNotIn(b'\x18',serial.writes)
        finally:
            plotter.close()
    def test_y_trial_resets_when_wrong_switch_activates(self):
        serial=Emulator();serial.state='Alarm';serial.home_wrong_pin=True
        serial.y_config={SerialPlotter.Y_TRAVEL:'50.000',SerialPlotter.Y_SEEK_SCALER:'1.1',
                         SerialPlotter.Y_SINGLE_AXIS:'true'}
        plotter=SerialPlotter('EMULATOR',serial_factory=lambda **_:serial)
        try:
            with self.assertRaisesRegex(MotionError,'다른 축'):
                plotter.home_y_trial()
            self.assertEqual(serial.writes[-1],b'\x18')
        finally:
            plotter.close()
    def test_y_trial_failure_keeps_diagnostics_available(self):
        serial=Emulator();serial.state='Alarm';serial.home_alarm='ALARM:9'
        serial.y_config={SerialPlotter.Y_TRAVEL:'50.000',SerialPlotter.Y_SEEK_SCALER:'1.1',
                         SerialPlotter.Y_SINGLE_AXIS:'true'}
        plotter=SerialPlotter('EMULATOR',serial_factory=lambda **_:serial)
        try:
            with self.assertRaisesRegex(MotionError,'ALARM:9.*Y 스위치'):
                plotter.home_y_trial()
            self.assertTrue(plotter.cancel.is_set())
            self.assertEqual(plotter.read_y_trial()[1:],(50,1.1))
            before=list(serial.writes)
            for operation in (plotter.apply_y_trial,plotter.home_y_trial):
                with self.assertRaisesRegex(MotionError,'중지됨'):
                    operation()
            self.assertEqual(serial.writes,before)
        finally:
            plotter.close()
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
    def test_fluidnc_mm_and_periodic_work_offset(self):
        serial=Emulator();serial.grbl_units=None;serial.fluidnc_units='false';serial.wco_delay=2
        plotter=SerialPlotter('EMULATOR',serial_factory=lambda **_:serial)
        try:
            self.assertEqual(plotter.ready()['xy'],[0,0])
            self.assertEqual(serial.writes,[b'$$\n',b'$/report_inches\n',b'$G\n',b'?',b'?',b'?'])
        finally:plotter.close()
    def test_fluidnc_rejects_inches_or_missing_units(self):
        for units in ('true',None):
            with self.subTest(units=units):
                serial=Emulator();serial.grbl_units=None;serial.fluidnc_units=units
                plotter=SerialPlotter('EMULATOR',serial_factory=lambda **_:serial)
                try:
                    with self.assertRaisesRegex(MotionError,'mm'):plotter.ready()
                finally:plotter.close()
    def test_fluidnc_pen_trial_only_moves_z_and_rejects_active_switch(self):
        serial=Emulator();serial.grbl_units=None;serial.fluidnc_units='false'
        serial.z_config={
            '$/axes/z/max_travel_mm':'5.0',
            '$/axes/z/homing/mpos_mm':'0.0',
            '$/axes/z/homing/positive_direction':'true',
            '$/axes/z/motor0/rc_servo/output_pin':'gpio.27',
        }
        plotter=SerialPlotter('EMULATOR',serial_factory=lambda **_:serial)
        try:
            self.assertEqual(plotter.test_pen_z(-1)['MPos'],[0,0,-1])
            with self.assertRaisesRegex(MotionError,'1 mm'):plotter.test_pen_z(-3)
            self.assertEqual(plotter.test_pen_z(-1.5)['MPos'],[0,0,-1.5])
            serial.pin_state='|Pn:X'
            with self.assertRaisesRegex(MotionError,'스위치'):plotter.test_pen_z(-1)
            serial.pin_state=''
            self.assertEqual(plotter.test_pen_z(-1)['MPos'],[0,0,-1])
            self.assertEqual(plotter.test_pen_z(0)['MPos'],[0,0,0])
            gcode=[line for line in serial.writes if line.startswith(b'G')]
            self.assertEqual(gcode,[code for z in ('-1','-1.5','-1','0')
                                   for code in (b'G21 G90 G94\n',f'G53 G1 Z{z} F100\n'.encode())])
        finally:plotter.close()
    def test_manual_xy_jog_is_relative_and_stops_on_switch(self):
        serial=Emulator();serial.xy=[2.0,2.0]
        plotter=SerialPlotter('EMULATOR',serial_factory=lambda **_:serial)
        try:
            with self.assertRaisesRegex(MotionError,'±50 mm'):plotter.jog_xy(50.01,0,60)
            with self.assertRaisesRegex(MotionError,'30~600'):plotter.jog_xy(1,0,601)
            self.assertEqual(plotter.jog_xy(1,-.5,600)['MPos'],[3,1.5,0])
            with patch.object(plotter,'idle',wraps=plotter.idle) as idle:
                self.assertEqual(plotter.jog_xy(50,-50,30)['MPos'],[53,-48.5,0])
                self.assertGreater(idle.call_args.kwargs['timeout'],60*np.hypot(50,50)/30)
            serial.pin_on_jog='|Pn:X'
            with self.assertRaisesRegex(MotionError,'이동을 중지'):plotter.jog_xy(-1,0,60)
            self.assertEqual([line for line in serial.writes if line.startswith(b'$J=')],
                             [b'$J=G91 G21 X1.000 Y-0.500 F600.00\n',
                              b'$J=G91 G21 X50.000 Y-50.000 F30.00\n',
                              b'$J=G91 G21 X-1.000 Y0.000 F60.00\n'])
            self.assertIn(b'!',serial.writes)
        finally:plotter.close()
    def test_limit_release_performs_one_step_after_software_stop(self):
        serial=Emulator()
        serial.fluidnc_units='false'
        serial.y_config={
            '$/axes/x/motor0/hard_limits':'false',
            '$/axes/x/motor0/limit_all_pin':'NO_PIN',
            '$/axes/x/motor0/limit_neg_pin':'gpio.5:low:pu',
            '$/axes/x/motor0/limit_pos_pin':'NO_PIN',
        }
        serial.pin_on_jog='|Pn:X'
        plotter=SerialPlotter('EMULATOR',serial_factory=lambda **_:serial)
        try:
            with self.assertRaises(MotionError):
                plotter.jog_xy(-1,0,60)
            with self.assertRaisesRegex(MotionError,'리미트 쪽'):
                plotter.release_limit('X',-1,plotter.epoch)
            serial.pin_on_jog=''
            result=plotter.release_limit('X',1,plotter.epoch)
            self.assertEqual(result['MPos'],[-.5,0,0])
            self.assertNotIn('pins',result)
            self.assertFalse(plotter.cancel.is_set())
            self.assertEqual([value for value in serial.writes if value.startswith(b'$J=')],
                             [b'$J=G91 G21 X-1.000 Y0.000 F60.00\n',b'$J=G91 G21 X0.500 F30\n'])
        finally:plotter.close()
    def test_limit_release_refuses_hard_limit_and_operator_stop(self):
        serial=Emulator()
        serial.pin_state='|Pn:X'
        serial.y_config={'$/axes/x/motor0/hard_limits':'true'}
        plotter=SerialPlotter('EMULATOR',serial_factory=lambda **_:serial)
        try:
            with self.assertRaisesRegex(MotionError,'하드 리미트'):
                plotter.release_limit('X',1,plotter.epoch)
            plotter.stop()
            with self.assertRaisesRegex(MotionError,'중지 상태'):
                plotter.release_limit('X',1,plotter.epoch)
            self.assertFalse(any(value.startswith(b'$J=') for value in serial.writes))
        finally:plotter.close()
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
    def test_auto_reference_blocks_changed_wafer_before_motion(self):
        _,reference=synthetic_frame(shift=(20,0))
        with self.assertRaisesRegex(MotionError,'원판이 이동'):
            self.runner.run(['D2'],permit=True,session_confirmed=True,reference_pose=reference)
        self.assertEqual(self.p.commands,[])
    def test_auto_normal_wafer_does_not_move_plotter(self):
        inspection=Inspection('NO_DEFECT',[],{})
        with patch('r5.workflow.inspect_wafer',return_value=inspection):
            record,folder=self.runner.run([],permit=True,session_confirmed=True,automatic=True)
        self.assertEqual(record['state'],'NO_DEFECT')
        self.assertFalse(record['release_ready'])
        self.assertEqual(self.p.commands,[])
        self.assertTrue((folder/'result.json').is_file())
    def test_auto_disagreement_does_not_move_plotter(self):
        first=Inspection('NG',[{'id':'D1','state':'OPEN'}],{'D1':[-5.25,5.25]})
        second=Inspection('NG',[{'id':'D1','state':'OPEN'}],{'D1':[-4.5,5.25]})
        with patch('r5.workflow.inspect_wafer',side_effect=[first,second]):
            record,_=self.runner.run([],permit=True,session_confirmed=True,automatic=True)
        self.assertEqual(record['state'],'REVIEW_REQUIRED')
        self.assertEqual(record['targets'],[])
        self.assertFalse(record['release_ready'])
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
