import json
from pathlib import Path
from types import SimpleNamespace
import unittest
import sys
sys.path.insert(0,str(Path(__file__).resolve().parents[1]))
from r4_center_recovery import center_route, recover_center

class Recovery(unittest.TestCase):
    def setUp(self):
        folder=Path(__file__).resolve().parents[1]/'data/12-01-12'
        self.fields={}
        for dock in 'AB':
            p=json.loads((folder/f'r4_feed_profile_{dock}_saved.json').read_text(encoding='utf-8'))
            self.fields[dock]=SimpleNamespace(travel_speed=65,center=p['centerJoints'],above=p['aboveJoints'],
                pick_joints=p['pickJoints'],slots={k:(v['above'],v['place']) for k,v in p['slots'].items()})

    def test_pick_retreat_precedes_center(self):
        f=self.fields['A'];route=center_route(f.pick_joints,self.fields)
        self.assertEqual(route[0][1][:5],f.above[:5])
        self.assertEqual(route[-1][1],f.center)

    def test_all_slot_retreats_retain_aligned_wrist(self):
        for field in self.fields.values():
            for above,place in field.slots.values():
                current=place[:];current[5]=168.
                route=center_route(current,self.fields)
                self.assertEqual(route[0][1][:5],above[:5])
                self.assertEqual(route[0][1][5],168.)

    def test_unknown_pose_never_produces_route(self):
        with self.assertRaises(ValueError):center_route([0]*6,self.fields)

    def test_open_happens_after_center(self):
        calls=[];f=self.fields['A']
        def ack(label):calls.append(label);return 1
        sdk=SimpleNamespace(is_all_servo_enable=lambda:1,stop=lambda:ack('stop'),
                            clear_queue=lambda:ack('clear'),resume=lambda:ack('resume'))
        r=SimpleNamespace(ready=lambda:None,robot=sdk,bench=SimpleNamespace(angles=lambda:f.pick_joints),
            helper=SimpleNamespace(validate_pose=lambda p:None),move=lambda p:calls.append(('move',p)),
            gripper=lambda close:calls.append(('gripper',close)),at_line_standby=lambda:True,stop=lambda:True)
        recover_center(r,self.fields)
        self.assertEqual(calls[-2],('move',f.center))
        self.assertEqual(calls[-1],('gripper',False))

    def robot_at(self, angles, *, jaw=98, moving=0, servo=1):
        calls=[];f=self.fields['A']
        def ack(label):calls.append(label);return 1
        sdk=SimpleNamespace(is_all_servo_enable=lambda:servo,is_moving=lambda:moving,
            stop=lambda:ack('stop'),clear_queue=lambda:ack('clear'),resume=lambda:ack('resume'))
        r=SimpleNamespace(ready=lambda:None,robot=sdk,field=f,
            bench=SimpleNamespace(angles=lambda:angles),jaw_references=(5,97),jaw_value=lambda:jaw,
            helper=SimpleNamespace(validate_pose=lambda p:None),
            move=lambda p:calls.append(('move',p,f.travel_speed)),
            gripper=lambda close:calls.append(('gripper',close)),
            at_line_standby=lambda:True,stop=lambda:ack('final-stop'))
        return r,calls

    def test_power_on_sag_requires_local_confirmation_and_returns_slowly(self):
        current=self.fields['A'].center[:];current[3]-=16.17
        r,calls=self.robot_at(current)
        with self.assertRaises(ValueError):recover_center(r,self.fields)
        self.assertEqual(calls,[])
        recover_center(r,self.fields,allow_near_center=True)
        self.assertEqual([c for c in calls if isinstance(c,tuple) and c[0]=='move'],
                         [('move',self.fields['A'].center,10)])
        self.assertEqual(calls[-2],('gripper',False))
        self.assertEqual(self.fields['A'].travel_speed,65)

    def test_far_closed_moving_disabled_or_invalid_feedback_never_moves(self):
        for delta,kwargs in ((20.01,{}),(16,{'jaw':5}),(16,{'moving':1}),(16,{'servo':0}),
                             (float('nan'),{}),(float('inf'),{})):
            with self.subTest(delta=delta,kwargs=kwargs):
                current=self.fields['A'].center[:];current[3]-=delta
                r,calls=self.robot_at(current,**kwargs)
                with self.assertRaises((ValueError,RuntimeError)):
                    recover_center(r,self.fields,allow_near_center=True)
                self.assertEqual(calls,[])

    def test_confirmed_c_keeps_pick_retreat_before_center_at_speed_ten(self):
        r,calls=self.robot_at(self.fields['A'].pick_joints)
        recover_center(r,self.fields,allow_near_center=True)
        moves=[c for c in calls if isinstance(c,tuple) and c[0]=='move']
        self.assertEqual(moves[0][1][:5],self.fields['A'].above[:5])
        self.assertEqual(moves[-1],('move',self.fields['A'].center,10))
        self.assertEqual([c[2] for c in moves],[10,10])
        self.assertEqual(self.fields['A'].travel_speed,65)

    def test_motion_failure_restores_speed_and_never_opens(self):
        r,calls=self.robot_at(self.fields['A'].pick_joints)
        def fail(_):raise RuntimeError('motion stopped')
        r.move=fail
        with self.assertRaisesRegex(RuntimeError,'motion stopped'):
            recover_center(r,self.fields,allow_near_center=True)
        self.assertEqual(self.fields['A'].travel_speed,65)
        self.assertNotIn(('gripper',False),calls)

if __name__=='__main__':unittest.main()
