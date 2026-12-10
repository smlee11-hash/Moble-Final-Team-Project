"""Execute the real R1 Pi command loop against a fake SDK, without serial I/O."""
import json
from pathlib import Path
import sys
from types import SimpleNamespace

import pytest

RUNTIME=Path(__file__).resolve().parents[1]/'runtime'
sys.path.insert(0,str(RUNTIME))
import r4_auto_cycle_pallet as core


@pytest.mark.parametrize('source',['PICK','NG','SAG','SAG_UNCONFIRMED'])
def test_r1_center_command_uses_known_retreat_and_opens_only_at_center(monkeypatch,tmp_path,capsys,source):
    folder=RUNTIME.parent.parent/'field_session_2026_12_01'
    data=folder/'data/12-01-12'
    profiles={d:json.loads((data/f'r4_feed_profile_{d}_saved.json').read_text()) for d in 'AB'}
    checks={d:json.loads((data/f'r4_route_checks_{d}.json').read_text()) for d in 'AB'}
    ng=json.loads((RUNTIME/'r4_ng_conveyor_teaching.json').read_text())['poses']
    recovery=(folder/'r4_center_recovery.py').read_text()
    calls=[]
    initial=(profiles['A']['centerJoints'][:] if source.startswith('SAG') else
             profiles['A']['pickJoints'] if source=='PICK' else ng['PLACE'])
    if source.startswith('SAG'):initial[3]-=16.17
    speeds=[]

    class FakePi:
        def __init__(self,field,*args):
            self.field,self.engaged=field,False
            self.current=initial[:];self.open=False
            self.jaw_references=(5,97)
            self.helper=SimpleNamespace(validate_pose=lambda p:None)
            self.bench=SimpleNamespace(angles=lambda:self.current[:])
            self.robot=SimpleNamespace(is_all_servo_enable=lambda:1,is_moving=lambda:0,stop=lambda:1,
                clear_queue=lambda:1,resume=lambda:1)
        def ready(self):pass
        def move(self,pose):
            speeds.append(self.field.travel_speed)
            self.current=list(pose);calls.append(('move',self.current))
        def jaw_value(self):return 98
        def gripper(self,close):self.open=not close;calls.append(('gripper',close))
        def stop(self):return True
        def at_line_standby(self):return self.open and self.current==self.field.center

    def commands(inbox,cancel,heartbeat):
        inbox.put({'action':'init','profile':profiles['A'],'checks':checks['A'],'dry':False,
            'ordered':False,'nextIndex':0,'lineRoutes':{'B':{'profile':profiles['B'],'checks':checks['B']},'NG':ng},
            'centerRecoverySource':recovery})
        inbox.put({'action':'center','nearCenterConfirmed':source=='SAG'})
        inbox.put({'action':'status'})
        inbox.put(None)

    monkeypatch.setitem(sys.modules,'fcntl',SimpleNamespace(LOCK_EX=1,LOCK_NB=2,flock=lambda *a:None))
    monkeypatch.setattr(core,'PiRobot',FakePi)
    monkeypatch.setattr(core,'read_commands',commands)
    monkeypatch.setattr(core.signal,'signal',lambda *a:None)
    monkeypatch.chdir(tmp_path)
    core.pi_worker('test-device-no-serial')
    events=[json.loads(l) for l in capsys.readouterr().out.splitlines()]
    if source=='SAG_UNCONFIRMED':
        assert [e['event'] for e in events]==['READY','FAULT']
        assert 'Unrecognized arm pose' in events[-1]['detail'] and not calls
        return
    assert [e['event'] for e in events]==['READY','CENTER_RECOVERED','STATUS']
    assert events[-1]['atStandby'] is True
    if source=='SAG':
        assert calls==[('move',profiles['A']['centerJoints']),('gripper',False)]
        assert speeds==[10]
        return
    expected=(profiles['A']['aboveJoints'] if source=='PICK' else ng['ABOVE'])[:]
    expected[5]=initial[5]
    assert calls==[('move',expected),('move',profiles['A']['centerJoints']),('gripper',False)]
    assert speeds==[10,10]
