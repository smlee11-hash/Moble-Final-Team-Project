"""Build an unverified B grid from B1 teaching and shared pallet dimensions."""
import argparse
import base64
import copy
import json
import math
from pathlib import Path
import shlex
import subprocess
import time
from types import SimpleNamespace

import r4_auto_cycle_pallet as core
from r4_pallets_ab import PalletField, atomic_json, read_json


def reference_data(path, frame, camera, backend):
    import cv2
    import numpy as np
    with np.load(path, allow_pickle=False) as archive:
        metadata = json.loads(str(archive['metadata'].item()))
    vision = core.CamVision(cv2, track_shift=True, fixed_pick=True)
    core.load_camera_references(path, vision, frame, camera, backend)
    pallet = vision.bench.pallets.get('A')
    if pallet is None or pallet.anchors is None or len(pallet.anchors.patches) != 4:
        raise ValueError('Four pallet corners and four pocket centers must be registered.')
    return vision, metadata, vision.pallet_tracking.reference_centers(pallet)


def grid_offsets(a_profile, a_centers, b_centers, pitch=None):
    """Use B1 as a physical anchor; do not extrapolate A's translation limit."""
    import cv2
    import numpy as np
    mapping = core.RelativePalletMapping(a_profile['palletCorrection']['plane'])
    a = np.asarray(a_centers, dtype=np.float64)
    b = np.asarray(b_centers, dtype=np.float64)
    if a.shape != (4, 2) or b.shape != (4, 2) or not np.isfinite(b).all():
        raise ValueError('Two sets of four finite pocket centers are required.')
    if np.max(np.linalg.norm(a-mapping.pixels, axis=1)) > 1:
        raise ValueError('A camera reference and its robot plane do not match.')
    measured = np.float64(a_profile['palletCorrection']['plane']['referencePoints'])[:, 2:]
    row = ((measured[1]-measured[0])+(measured[3]-measured[2]))/2
    column = ((measured[2]-measured[0])+(measured[3]-measured[1]))/2
    inferred = (float(np.linalg.norm(row)), float(np.linalg.norm(column)))
    pitch = inferred if pitch is None else tuple(float(value) for value in pitch)
    if len(pitch) != 2 or any(not math.isfinite(value) or not 10 <= value <= 150 for value in pitch):
        raise ValueError('Pocket pitch must be between 10 and 150 mm on each axis.')
    world = cv2.perspectiveTransform(b.reshape(-1, 1, 2), mapping.matrix).reshape(4, 2)
    u = ((world[1]-world[0])+(world[3]-world[2]))/2
    observed_v = ((world[2]-world[0])+(world[3]-world[1]))/2
    if not np.isfinite(world).all() or min(np.linalg.norm(u),np.linalg.norm(observed_v)) < 1:
        raise ValueError('B image geometry is degenerate in the A reference plane.')
    u /= np.linalg.norm(u)
    v = np.array([-u[1], u[0]])
    if float(v @ observed_v) < 0:
        v = -v
    if abs(float(v @ observed_v)) / np.linalg.norm(observed_v) < .5:
        raise ValueError('B row and column directions cannot be separated reliably.')
    offsets = np.array([[0,0],u*pitch[0],v*pitch[1],u*pitch[0]+v*pitch[1]])
    return offsets.tolist(), {'pitchMm':list(pitch),'pitchSource':'explicit' if pitch != inferred else 'estimated-from-A',
        'unitRow':u.tolist(),'unitColumn':v.tolist(),
        'method':'B1 anchor + same-spec rectangular grid; candidate requires physical route checks'}


IK_WORKER = r'''
import fcntl,json,math,runpy,sys
from pathlib import Path
from pymycobot import MyCobot280
request=json.loads(sys.stdin.readline())
trial=runpy.run_path('16_box_to_pallet.py');h=trial['load_helper']()
with Path('.cam3_pallet_a_cycle.lock').open('a') as lock:
    fcntl.flock(lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
    robot=MyCobot280('/dev/ttyAMA0',1000000)
    trial['require_idle'](h.Bench(robot),allow_paused=True)
    if robot.is_all_servo_enable()!=1:raise RuntimeError('Servo hold unconfirmed')
    poses={};coordinates={};errors={}
    for slot in ('1','2','3','4'):
        poses[slot]={};coordinates[slot]={}
        for kind,teaching in (('above','B1_ABOVE'),('place','B1_PLACE')):
            try:
                seed=request['teaching']['poses'][teaching];h.validate_pose(seed)
                target=robot.angles_to_coords(seed)
                if not h.valid(target):raise ValueError('B1 forward kinematics unavailable')
                offset=request['offsets'][int(slot)-1]
                target[0]+=offset[0];target[1]+=offset[1]
                solution=seed if slot=='1' else robot.solve_inv_kinematics(target,seed)
                h.validate_pose(solution)
                if seed[2]*solution[2]<0 and min(abs(seed[2]),abs(solution[2]))>3:
                    raise ValueError('Elbow branch changed')
                actual=robot.angles_to_coords(solution)
                if not h.valid(actual) or math.dist(actual[:3],target[:3])>.5:
                    raise ValueError('IK position round-trip failed')
                if max(abs((actual[i]-target[i]+180)%360-180) for i in range(3,6))>1:
                    raise ValueError('IK orientation round-trip failed')
                poses[slot][kind]=solution;coordinates[slot][kind]=actual
            except Exception as exc:errors[slot+'_'+kind]=str(exc)
    print(json.dumps({'slots':poses,'coordinates':coordinates,'errors':errors}),flush=True)
'''


def solve_b(args, teaching, offsets):
    loader = "import base64;exec(base64.b64decode(" + repr(base64.b64encode(IK_WORKER.encode()).decode()) + "))"
    remote = 'cd ' + shlex.quote(args.pi_folder) + ' && python3 -B -u -c ' + shlex.quote(loader)
    response = subprocess.run(['ssh','-T','-o','BatchMode=yes','-o','ConnectTimeout=5',args.host,remote],
        input=json.dumps({'teaching':teaching,'offsets':offsets})+'\n',
        text=True,encoding='utf-8',capture_output=True,timeout=40)
    if response.returncode:
        raise RuntimeError('Read-only B IK calculation failed: '+response.stderr.strip())
    solved=json.loads(response.stdout)
    if solved['errors']:
        raise ValueError('Unreachable/unverified B targets: '+json.dumps(solved['errors']))
    return solved


def make_profile(a_profile, b_centers, solved, geometry):
    profile=copy.deepcopy(a_profile)
    profile['palletName']='B'
    profile['slots']=solved['slots']
    correction=profile['palletCorrection']
    correction['poses']=solved['coordinates']
    correction['plane']={'frame':profile['frame'],'referencePoints':[
        [float(point[0]),float(point[1]),*solved['coordinates'][str(i)]['place'][:2]]
        for i,point in enumerate(b_centers,1)]}
    profile['calibration']={'kind':'B1-anchored-grid','geometry':geometry,
        'validation':'candidate; route checks are stored separately'}
    field=PalletField(profile,'B')
    for slot,(above,drop) in field.pallet_poses.items():
        if above[2]-drop[2]<10:
            raise ValueError('B%s approach is less than 10mm above the placement height.'%slot)
    return profile


def verify_routes(args, spec, folder):
    field=PalletField(read_json(folder/spec['profile']),'B')
    # Invalidate any old certificate before the first physical dry movement.
    atomic_json(folder/spec['checks'],{})
    link_args=SimpleNamespace(host=args.host,pi_folder=args.pi_folder,sequence=True,resume_index=0)
    link=core.Link(link_args,field.data,{},dry=True)
    try:
        link.wait('READY',12)
        print('EMPTY jaws and empty B pockets required. Dry B1 -> B4 route test.',flush=True)
        for slot in core.SLOTS:
            print('DRY B'+slot,flush=True)
            link.send({'action':'pick','pixel':list(field.pick.origin[:2])})
            link.wait('AT_PICK_ABOVE' if field.direct_transfer else 'AT_HOLD',190)
            command={'action':'place','slot':slot}
            if field.pallet_correction is not None:command['offset']=[0,0]
            link.send(command);link.wait('AT_CENTER',130)
        confirmation=input('All four B routes had no contact and correct placement positions? Type CLEAR B: ')
        if confirmation.strip()!='CLEAR B':
            raise RuntimeError('B remains unverified; no certificate was saved.')
        nominal=dict(field.data);nominal.pop('palletCorrection',None)
        atomic_json(folder/spec['checks'],{'profile':core.profile_digest(nominal),
            'slots':list(core.SLOTS),'palletName':'B','nominalRoutesVerified':True,
            'operatorClearanceConfirmed':True,'verifiedAtUtc':time.strftime('%Y-%m-%dT%H:%M:%SZ',time.gmtime())})
        print('B route verification saved.',flush=True)
    finally:link.close()


def main(argv=None):
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--config',default='r4_pallets_ab.json')
    parser.add_argument('--teaching',default='r4_pallet_B_teaching.json')
    parser.add_argument('--pitch-mm',nargs=2,type=float,metavar=('ROW','COLUMN'))
    parser.add_argument('--host',default='r4-pi')
    parser.add_argument('--pi-folder',default=core.PI_FOLDER)
    parser.add_argument('--camera',type=int,default=1)
    parser.add_argument('--backend',default='DSHOW',choices=('DSHOW','MSMF','ANY'))
    parser.add_argument('--verify-routes',action='store_true')
    args=parser.parse_args(argv)
    try:
        config_path=Path(args.config).resolve();folder=config_path.parent;config=read_json(config_path)
        if not config:raise ValueError('Missing A/B configuration.')
        a_spec,b_spec=config['pallets']['A'],config['pallets']['B']
        if args.verify_routes:
            verify_routes(args,b_spec,folder);return 0
        a_profile=read_json(folder/a_spec['profile'])
        a_field=PalletField(a_profile,'A')
        if not a_field.certified(read_json(folder/a_spec['checks'],{})):
            raise ValueError('A source profile must retain its verified route record.')
        _,a_meta,a_centers=reference_data(folder/a_spec['references'],a_field.frame,args.camera,args.backend)
        b_vision,b_meta,b_centers=reference_data(folder/b_spec['references'],a_field.frame,args.camera,args.backend)
        if b_meta.get('palletName')!='B':raise ValueError('B camera reference identity is missing.')
        if a_meta.get('focus')!=b_meta.get('focus'):
            raise ValueError('A and B references must use the same fixed camera focus.')
        teaching=read_json(args.teaching)
        if not teaching or not {'B1_PLACE','B1_ABOVE'}<=set(teaching.get('poses',{})):
            raise ValueError('Teach and save both B1_PLACE and B1_ABOVE first.')
        offsets,geometry=grid_offsets(a_profile,a_centers,b_centers,args.pitch_mm)
        print('B candidate grid:',json.dumps(geometry),flush=True)
        solved=solve_b(args,teaching,offsets)
        profile=make_profile(a_profile,b_centers,solved,geometry)
        destination=folder/b_spec['profile']
        if destination.exists():
            backup=destination.with_name(destination.stem+'.before_'+time.strftime('%Y%m%d_%H%M%S')+'.json')
            backup.write_bytes(destination.read_bytes())
        atomic_json(destination,profile)
        atomic_json(folder/b_spec['checks'],{})
        print('Saved B candidate profile. B automatic motion stays disabled until route verification.',flush=True)
        return 0
    except (Exception,KeyboardInterrupt) as exc:
        print('B SETUP:',str(exc) or 'interrupted',flush=True);return 1


if __name__=='__main__':raise SystemExit(main())
