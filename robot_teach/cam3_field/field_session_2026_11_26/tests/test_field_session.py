"""Offline regression checks; does not connect to a camera, SSH, or robot."""
import json,math,sys,threading,time,unittest
from pathlib import Path
from types import SimpleNamespace
RUNTIME=Path(__file__).resolve().parents[1]/'runtime'
sys.path.insert(0,str(RUNTIME))
import r4_auto_cycle_pallet as core
import r4_pallets_ab as ab

class FieldSessionTests(unittest.TestCase):
    def test_final_profiles_have_matching_executed_route_records(self):
        config=ab.read_json(RUNTIME/'r4_pallets_ab.json')
        for name,spec in config['pallets'].items():
            profile=ab.read_json(RUNTIME/spec['profile']);checks=ab.read_json(RUNTIME/spec['checks'])
            self.assertTrue(core.Field(profile).certified(checks),name)
            self.assertEqual([x['slot'] for x in checks['latestPerSlotCycles']],list(core.SLOTS))

    def test_heartbeat_requires_new_camera_frames(self):
        clock=[100.];original=ab.time;ab.time=SimpleNamespace(monotonic=lambda:clock[0]);sent=[]
        relay=ab.CameraHeartbeatRelay(lambda:(SimpleNamespace(send=sent.append),))
        try:
            time.sleep(.3);self.assertFalse(sent)
            relay.frame_received();time.sleep(.3);self.assertTrue(sent)
            clock[0]=102.;time.sleep(.3);count=len(sent);time.sleep(.3);self.assertEqual(len(sent),count)
            relay.frame_received();time.sleep(.3);self.assertGreater(len(sent),count)
        finally:relay.close();ab.time=original

    def test_concurrent_pipe_writes_remain_complete_commands(self):
        chunks=[]
        def write(s):time.sleep(.001);chunks.append(s)
        from r4_link_transport import CommandWriter
        link=core.Link.__new__(core.Link)
        link.process=SimpleNamespace(stdin=SimpleNamespace(write=write,flush=lambda:None))
        link.writer=CommandWriter(link.process.stdin,lambda reason:self.fail(reason))
        threads=[threading.Thread(target=link.send,args=({'action':'status','n':i},)) for i in range(8)]
        for t in threads:t.start()
        for t in threads:t.join()
        until=time.monotonic()+2
        while len(chunks)<8 and time.monotonic()<until:time.sleep(.01)
        link.writer.close()
        self.assertEqual({json.loads(x)['n'] for x in chunks},set(range(8)))

    def test_notch_solver_changes_only_j6_and_rejects_wrist_limit(self):
        class Fake:
            def angles_to_coords(self,a):return [0,0,0,180,0,-a[5]]
        class Helper:
            def validate_pose(self,a):
                if len(a)!=6 or not all(math.isfinite(v) for v in a):raise ValueError('Invalid pose')
                if abs(a[5])>180:raise RuntimeError('J6 outside documented limits')
        obj=SimpleNamespace(robot=Fake(),helper=Helper(),field=SimpleNamespace(pick_joints=[0]*6),bench=SimpleNamespace(error_check=lambda:None))
        for angle in (-170,-90,-10,135,179):
            seed=[10,20,-30,40,5,0]
            goal=core.PiRobot.aligned_wrist(obj,seed,{'notchAngleDeg':angle,'cameraAxes':[[1,0],[0,1]]})
            self.assertEqual(goal[:5],seed[:5])
            self.assertLess(abs((angle-goal[5]+90+180)%360-180),.2)
        goal=core.PiRobot.aligned_wrist(obj,[0]*6,{'notchAngleDeg':90,'cameraAxes':[[1,0],[0,1]]})
        self.assertAlmostEqual(abs(goal[5]),180,delta=.2)
        with self.assertRaises(RuntimeError):obj.helper.validate_pose([0,0,0,0,0,180.1])

if __name__=='__main__':unittest.main()
