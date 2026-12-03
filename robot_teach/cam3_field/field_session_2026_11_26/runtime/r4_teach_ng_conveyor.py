"""Separate console-only NG teaching; not exposed by the camera application."""
TEACH_WORKER = "\nimport base64,contextlib,fcntl,json,queue,statistics,sys,threading,time\nfrom pathlib import Path\ndef emit(event,**values):print(json.dumps(dict(event=event,**values)),file=sys.__stdout__,flush=True)\ninit=json.loads(sys.stdin.readline())\nnamespace={'__name__':'ng_shared_core'}\nexec(base64.b64decode(init['core']),namespace)\ninbox=queue.Queue();cancel=threading.Event();heartbeat=[time.monotonic()]\ndef reader():\n try:\n  for line in sys.stdin:\n   cmd=json.loads(line);heartbeat[0]=time.monotonic()\n   if cmd['action']=='stop':break\n   if cmd['action']!='heartbeat':inbox.put(cmd)\n finally:cancel.set();inbox.put(None)\nthreading.Thread(target=reader,daemon=True).start()\ndata=init['teaching'];released=False;pose_key=None;robot=None\nwith Path('.cam3_pallet_a_cycle.lock').open('a') as lock:\n fcntl.flock(lock,fcntl.LOCK_EX|fcntl.LOCK_NB)\n try:\n  with contextlib.redirect_stdout(sys.stderr):\n   robot=namespace['PiRobot'](namespace['Field'](init['profile']),cancel,heartbeat)\n  heartbeat[0]=time.monotonic();emit('READY')\n  def hold():\n   global released\n   if robot.robot.focus_all_servos()!=1 or robot.robot.is_all_servo_enable()!=1:\n    raise RuntimeError('Joint hold unconfirmed. Keep supporting arm.')\n   released=False\n  def idle():\n   robot.ready()\n   if robot.robot.is_moving()!=0:raise RuntimeError('Robot is moving.')\n  def empty():\n   if robot.jaw_references is None:raise RuntimeError('Measured jaw references required.')\n   if abs(robot.jaw_value()-robot.jaw_references[1])>5:raise RuntimeError('Empty open gripper required.')\n  def route():\n   poses=data['poses']\n   if set(poses)!={'PLACE','ABOVE'}:raise RuntimeError('Teach both NG poses first.')\n   for values in poses.values():robot.helper.validate_pose(values)\n   if data['measuredCoords']['ABOVE'][2]<=data['measuredCoords']['PLACE'][2]:raise RuntimeError('ABOVE must be higher than PLACE.')\n   return poses['ABOVE'],poses['PLACE']\n  while not cancel.is_set():\n   try:cmd=inbox.get(timeout=.2)\n   except queue.Empty:\n    robot.check_cancel();continue\n   if cmd is None:break\n   action=cmd['action']\n   with contextlib.redirect_stdout(sys.stderr):\n    if action=='teach':\n     idle()\n     if cmd.get('open_gripper'):\n      if not cmd.get('supported'):raise RuntimeError('Support confirmation required before opening gripper.')\n      if robot.robot.is_all_servo_enable()!=1:raise RuntimeError('Joint hold required before opening.')\n      before=robot.bench.angles()\n      robot.engaged=True\n      if robot.robot.stop()!=1 or robot.robot.clear_queue()!=1:raise RuntimeError('Stop/queue clear unconfirmed.')\n      if robot.helper.delta(robot.bench.angles(),before)>.5:raise RuntimeError('Pose changed before resume.')\n      if robot.robot.resume()!=1 or robot.robot.is_paused()!=0:raise RuntimeError('Resume unconfirmed.')\n      if robot.robot.is_moving()!=0 or robot.helper.delta(robot.bench.angles(),before)>.5:raise RuntimeError('Pose changed after resume.')\n      robot.gripper(False)\n     empty()\n     if released:raise RuntimeError('Already teaching; lock joints first.')\n     if not cmd.get('supported'):raise RuntimeError('Support confirmation required.')\n     pose_key=cmd['pose']\n     if pose_key not in ('PLACE','ABOVE'):raise ValueError('Invalid NG teaching pose.')\n     released=True\n     if robot.robot.release_all_servos()!=1:raise RuntimeError('Release unconfirmed; keep supporting arm.')\n     event=('RELEASED',{'pose':pose_key})\n    elif action=='lock':\n     idle();hold();event=('LOCKED',{'pose':pose_key})\n    elif action=='save':\n     idle()\n     if released or robot.robot.is_all_servo_enable()!=1 or pose_key is None:raise RuntimeError('LOCK joints before SAVE.')\n     samples=[]\n     for _ in range(3):samples.append(robot.bench.angles());time.sleep(.12)\n     if max(robot.helper.delta(samples[0],row) for row in samples)>.5:raise RuntimeError('Pose is still changing.')\n     angles=[statistics.median(row[i] for row in samples) for i in range(6)]\n     robot.helper.validate_pose(angles);coords=robot.robot.angles_to_coords(angles)\n     if not robot.helper.valid(coords):raise RuntimeError('NG forward coordinates unavailable.')\n     data.setdefault('poses',{})[pose_key]=angles\n     data.setdefault('measuredCoords',{})[pose_key]=coords\n     data.pop('routeVerifiedDigest',None)\n     path=Path('r4_ng_conveyor_teaching.json');pending=path.with_suffix('.tmp')\n     pending.write_text(json.dumps(data,indent=2));pending.replace(path)\n     event=('SAVED',{'pose':pose_key,'teaching':data})\n    elif action=='center':\n     idle();empty()\n     if released or robot.robot.is_all_servo_enable()!=1:raise RuntimeError('LOCK joints first.')\n     above=data.get('poses',{}).get('ABOVE')\n     current=robot.bench.angles()\n     if above is None or robot.helper.delta(current,above)>robot.field.pose_deg:\n      raise RuntimeError('Manually teach ABOVE first; CENTER return starts only at saved ABOVE.')\n     robot.engaged=True\n     if robot.robot.stop()!=1 or robot.robot.clear_queue()!=1 or robot.robot.resume()!=1:raise RuntimeError('Queue clear/resume unconfirmed.')\n     robot.field.near_speed=10\n     robot.move(robot.field.center,near=True)\n     event=('AT_CENTER',{})\n    elif action in ('dry','load'):\n     idle()\n     if released or robot.robot.is_all_servo_enable()!=1:raise RuntimeError('LOCK joints first.')\n     above,place=route()\n     if action=='dry':empty()\n     robot.pick([0,0],dry=action=='dry')\n     emit('AT_PICK_ABOVE')\n     robot.move(above,near=True)\n     robot.move(place,near=True)\n     if action=='load':robot.gripper(False)\n     robot.move(above,near=True)\n     robot.move(robot.field.center,near=True)\n     event=('DRY_DONE' if action=='dry' else 'LOAD_DONE',{'angles':robot.bench.angles(),'moving':robot.robot.is_moving()})\n    else:raise ValueError('Unknown NG action.')\n   emit(event[0],**event[1])\n except Exception as exc:emit('FAULT',detail=str(exc))\n finally:\n  if robot is not None:\n   if released:\n    with contextlib.suppress(Exception):hold()\n   with contextlib.suppress(Exception):robot.stop()\n"

def main():
    import argparse,json,queue,threading,time
    from pathlib import Path
    import r4_auto_cycle_pallet as core
    from r4_ng_conveyor import NGLink
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('pose',choices=('PLACE','ABOVE'))
    parser.add_argument('--host',default='r4-pi')
    parser.add_argument('--pi-folder',default=core.PI_FOLDER)
    parser.add_argument('--profile',default=str(Path(__file__).with_name('r4_feed_profile_relative.json')))
    parser.add_argument('--file',default=str(Path(__file__).with_name('r4_ng_conveyor_teaching.json')))
    parser.add_argument('--open-gripper',action='store_true',help='After support confirmation, open empty gripper before releasing joints.')
    args=parser.parse_args()
    path=Path(args.file);profile=json.loads(Path(args.profile).read_text(encoding='utf-8'))
    data=json.loads(path.read_text(encoding='utf-8')) if path.is_file() else {'schema':1,'poses':{},'measuredCoords':{}}
    link=NGLink(args,profile,data,worker=TEACH_WORKER)
    done=threading.Event()
    def keepalive():
        while not done.wait(.3):
            try:link.send({'action':'heartbeat'})
            except (OSError,ValueError):return
    threading.Thread(target=keepalive,daemon=True).start()
    def wait(expected):
        deadline=time.monotonic()+20
        while time.monotonic()<deadline:
            try:event=link.inbox.get(timeout=.5)
            except queue.Empty:continue
            if event['event']=='FAULT':raise RuntimeError(event['detail'])
            if event['event']==expected:return event
        raise RuntimeError('NG teaching response timed out; check robot state.')
    try:
        wait('READY')
        print('Separate NG teaching:',args.pose,'; EMPTY OPEN gripper, belts stopped.')
        print('Support arm AND gripper; keep fingers out of jaws and joint gaps.')
        if args.open_gripper:print('EMPTY gripper only. Keep fingers outside jaws; gripper will OPEN before joints release.')
        if input('Type SUPPORTED to release joints: ').strip()!='SUPPORTED':return
        link.send({'action':'teach','pose':args.pose,'supported':True,'open_gripper':args.open_gripper});wait('RELEASED')
        while input('Set pose while supporting arm. Type LOCK to hold: ').strip()!='LOCK':pass
        link.send({'action':'lock'});wait('LOCKED')
        if input('Verify hold, remove hands. Type SAVE to store pose: ').strip()!='SAVE':return
        link.send({'action':'save'});event=wait('SAVED')
        temporary=path.with_suffix('.tmp');temporary.write_text(json.dumps(event['teaching'],indent=2),encoding='utf-8');temporary.replace(path)
        print('SAVED',args.pose,'to',str(path))
        if args.pose=='ABOVE':
            if input('Hands clear, empty gripper, path clear. Type CENTER for slow return, or Enter to stay: ').strip()=='CENTER':
                link.send({'action':'center'});wait('AT_CENTER');print('AT CENTER')
    finally:
        done.set();link.close()

if __name__=='__main__':main()
