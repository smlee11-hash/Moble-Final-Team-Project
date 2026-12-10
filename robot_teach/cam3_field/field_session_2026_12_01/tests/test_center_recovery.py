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
            self.fields[dock]=SimpleNamespace(center=p['centerJoints'],above=p['aboveJoints'],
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

if __name__=='__main__':unittest.main()
