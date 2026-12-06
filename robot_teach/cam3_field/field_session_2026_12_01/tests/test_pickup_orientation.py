"""No hardware access: exercise the production J6 solver with analytic FK."""
import copy
import json
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest

SESSION=Path(__file__).resolve().parents[1]
RUNTIME=SESSION.parent/'field_session_2026_11_26/runtime'
sys.path[:0]=[str(SESSION),str(RUNTIME)]
import r4_auto_cycle_pallet as core
from r4_pickup_orientation import NoPickupPlan, pickup_variant, plan_pickup, route_key


class Kinematics:
    def angles_to_coords(self, joints):
        # Downward tool, with J6 controlling world yaw. No motion methods exist.
        return [joints[0], joints[1], joints[2], 180., 0., -joints[5]]


def validate(joints):
    if len(joints) != 6 or abs(joints[5]) > 180:
        raise ValueError('Invalid pose')


class Planning(unittest.TestCase):
    def setUp(self):
        folder=SESSION/'data/12-01-12'
        self.profiles={d:json.loads((folder/f'r4_feed_profile_{d}_saved.json').read_text()) for d in 'AB'}
        self.r=core.PiRobot.__new__(core.PiRobot)
        self.r.robot=Kinematics()
        self.r.bench=SimpleNamespace(error_check=lambda:None)
        self.r.helper=SimpleNamespace(validate_pose=validate)
        self.r.field=core.Field(self.profiles['A'])
        self.r.shifted_joints=lambda seed,offset:list(seed)

    def alignment(self, angle):
        return {'notchAngleDeg':angle,'cameraAxes':[[1.,0.],[0.,1.]]}

    def test_full_turn_all_eight_slots(self):
        alternatives=0
        original=copy.deepcopy(self.profiles)
        sentinel=self.r.field
        for dock,profile in self.profiles.items():
            for slot in core.SLOTS:
                for angle in range(-180,180):
                    with self.subTest(dock=dock,slot=slot,angle=angle):
                        p=plan_pickup(self.r,profile,core.Field,slot,[0.,0.],self.alignment(angle))
                        alternatives+=p['shiftDeg']!=0
                        self.assertIs(self.r.field,sentinel)
                        for seed,target in zip(profile['slots'][slot].values(),p['targets']):
                            self.assertEqual(seed[:5],target[:5])
                            self.assertLessEqual(abs(target[5]),180)
                        # Verify actual notch direction, not just numerical limits.
                        self.r.field=core.Field(p['profile'])
                        import math,numpy as np
                        def R(j):
                            a=math.radians(-j[5]);c,s=math.cos(a),math.sin(a)
                            return np.array([[c,s,0],[s,-c,0],[0,0,-1.]])
                        a=math.radians(angle)
                        local=R(p['profile']['pickJoints']).T@np.array([math.cos(a),math.sin(a),0.])
                        for target in p['targets']:
                            v=R(target)@local
                            error=(math.degrees(math.atan2(v[1],v[0]))+90+180)%360-180
                            self.assertLess(abs(error),.21)
                        self.r.field=sentinel
        # The documented full J6 range covers a full turn without regrasping.
        self.assertEqual(alternatives,0)
        self.assertEqual(self.profiles,original)

    def test_failure_restores_field_and_records_reasons(self):
        original=self.r.field
        self.r.aligned_wrist=lambda *_:(_ for _ in ()).throw(RuntimeError('blocked'))
        with self.assertRaisesRegex(NoPickupPlan,'blocked'):
            plan_pickup(self.r,self.profiles['A'],core.Field,'1',[0,0],self.alignment(0))
        self.assertIs(self.r.field,original)

    def test_route_check_expires_after_reteaching(self):
        p=self.profiles['A'];q=copy.deepcopy(p);q['aboveJoints'][2]+=1
        self.assertNotEqual(route_key(p,-180),route_key(q,-180))

    def test_no_wrapping_of_out_of_range_pickup(self):
        with self.assertRaises(ValueError):pickup_variant(self.profiles['A'],180)
        q=pickup_variant(self.profiles['A'],-180)
        self.assertEqual(q['pickJoints'][:5],self.profiles['A']['pickJoints'][:5])
        self.assertEqual(q['pickJoints'][5],self.profiles['A']['pickJoints'][5]-180)


if __name__=='__main__':unittest.main()
