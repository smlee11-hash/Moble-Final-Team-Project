"""Camera-window controls for supervised, fixed-pose NG conveyor teaching."""
import base64
import copy
import hashlib
import json
from pathlib import Path
import queue
import shlex
import subprocess
import threading
import time

import r4_auto_cycle_pallet as core

BUTTONS = ()


def digest(profile, data):
    return hashlib.sha256(json.dumps({'center':profile['centerJoints'],
        'pickupAbove':profile['aboveJoints'],'pickup':profile['pickJoints'],
        'poses':data.get('poses',{})},sort_keys=True).encode()).hexdigest()


def validate_route(profile, data):
    field=core.Field(profile)
    poses=data.get('poses',{})
    if set(poses)!={'PLACE','ABOVE'}:
        raise ValueError('Teach and save NG PLACE and ABOVE first.')
    for pose in poses.values():
        values=core.vector(pose,6)
        limits=((-168,168),(-140,140),(-150,150),(-150,150),(-155,160),(-180,180))
        if any(not lo<=v<=hi for v,(lo,hi) in zip(values,limits)):
            raise ValueError('NG pose outside robot joint limits.')
    coords=data.get('measuredCoords',{})
    if set(coords)!={'PLACE','ABOVE'} or coords['ABOVE'][2]<=coords['PLACE'][2]:
        raise ValueError('Saved NG ABOVE must be higher than PLACE.')
    return field


RESET_PLANNER = r'''def reset_path(current, center, routes, tolerance=2.5):
    def near(a,b):return len(a)==len(b)==6 and max(abs(x-y) for x,y in zip(a,b))<=tolerance
    if near(current,center):return []
    for route in routes:
        if near(current,route['above']):return [center]
        if near(current,route['place']):return [route['above'],center]
    raise ValueError('Current pose is between known endpoints; inspect and recover manually. No opening or homing sent.')
'''
exec(RESET_PLANNER)

WORKER = r'''
import base64,contextlib,fcntl,json,queue,statistics,sys,threading,time
from pathlib import Path
def emit(event,**values):print(json.dumps(dict(event=event,**values)),file=sys.__stdout__,flush=True)
init=json.loads(sys.stdin.readline())
namespace={'__name__':'ng_shared_core'}
exec(base64.b64decode(init['core']),namespace)
inbox=queue.Queue();cancel=threading.Event();heartbeat=[time.monotonic()]
def reader():
 try:
  for line in sys.stdin:
   cmd=json.loads(line);heartbeat[0]=time.monotonic()
   if cmd['action']=='stop':break
   if cmd['action']!='heartbeat':inbox.put(cmd)
 finally:cancel.set();inbox.put(None)
threading.Thread(target=reader,daemon=True).start()
data=init['teaching'];released=False;pose_key=None;robot=None
with Path('.cam3_pallet_a_cycle.lock').open('a') as lock:
 fcntl.flock(lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
 try:
  with contextlib.redirect_stdout(sys.stderr):
   robot=namespace['PiRobot'](namespace['Field'](init['profile']),cancel,heartbeat)
  heartbeat[0]=time.monotonic();emit('READY')
  def hold():
   global released
   if robot.robot.focus_all_servos()!=1 or robot.robot.is_all_servo_enable()!=1:
    raise RuntimeError('Joint hold unconfirmed. Keep supporting arm.')
   released=False
  def idle():
   robot.ready()
   if robot.robot.is_moving()!=0:raise RuntimeError('Robot is moving.')
  def empty():
   if robot.jaw_references is None:raise RuntimeError('Measured jaw references required.')
   if abs(robot.jaw_value()-robot.jaw_references[1])>5:raise RuntimeError('Empty open gripper required.')
  def route():
   poses=data['poses']
   if set(poses)!={'PLACE','ABOVE'}:raise RuntimeError('Teach both NG poses first.')
   for values in poses.values():robot.helper.validate_pose(values)
   if data['measuredCoords']['ABOVE'][2]<=data['measuredCoords']['PLACE'][2]:raise RuntimeError('ABOVE must be higher than PLACE.')
   return poses['ABOVE'],poses['PLACE']
  while not cancel.is_set():
   try:cmd=inbox.get(timeout=.2)
   except queue.Empty:
    robot.check_cancel();continue
   if cmd is None:break
   action=cmd['action']
   with contextlib.redirect_stdout(sys.stderr):
    if action in ('dry','load'):
     idle()
     if released or robot.robot.is_all_servo_enable()!=1:raise RuntimeError('LOCK joints first.')
     above,place=route()
     if action=='dry':empty()
     robot.pick([0,0],dry=action=='dry')
     emit('AT_PICK_ABOVE')
     robot.field.travel_speed=65
     robot.move(above)
     robot.move(place,near=True)
     if action=='load':robot.gripper(False)
     robot.move(above,near=True)
     robot.move(robot.field.center)
     event=('DRY_DONE' if action=='dry' else 'LOAD_DONE',{'angles':robot.bench.angles(),'moving':robot.robot.is_moving()})
    elif action=='reset':
     idle()
     robot.field.near_speed=10
     if robot.robot.is_all_servo_enable()!=1:raise RuntimeError('Joints must be locked for reset.')
     routes=[{'above':robot.field.above,'place':robot.field.pick_joints}]
     if set(data.get('poses',{}))=={'PLACE','ABOVE'}:
      routes.append({'above':data['poses']['ABOVE'],'place':data['poses']['PLACE']})
     routes.extend(cmd.get('routes',[]))
     for pair in routes:
      robot.helper.validate_pose(pair['above']);robot.helper.validate_pose(pair['place'])
     current=robot.bench.angles()
     try:waypoints=reset_path(current,robot.field.center,routes,robot.field.pose_deg)
     except ValueError:
      correction=cmd.get('corrected')
      if not correction:raise
      offset=namespace['vector'](correction['offset'],2)
      if max(abs(v) for v in offset)>30:raise RuntimeError('Recovery offset exceeds requested limits.')
      routes.append({'above':robot.shifted_joints(correction['above'],offset),'place':robot.shifted_joints(correction['place'],offset)})
      waypoints=reset_path(current,robot.field.center,routes,robot.field.pose_deg)
     robot.engaged=True
     if robot.robot.stop()!=1 or robot.robot.clear_queue()!=1:raise RuntimeError('Reset queue clear unconfirmed.')
     if robot.helper.delta(robot.bench.angles(),current)>.5:raise RuntimeError('Pose changed before reset.')
     if robot.robot.resume()!=1 or robot.robot.is_paused()!=0:raise RuntimeError('Reset resume unconfirmed.')
     if robot.helper.delta(robot.bench.angles(),current)>.5:raise RuntimeError('Pose changed during reset resume.')
     robot.gripper(False)
     for goal in waypoints:robot.move(goal,near=True)
     event=('RESET_DONE',{'angles':robot.bench.angles(),'moving':robot.robot.is_moving()})
    else:raise ValueError('Unknown NG action.')
   emit(event[0],**event[1])
 except Exception as exc:emit('FAULT',detail=str(exc))
 finally:
  if robot is not None:
   if released:
    with contextlib.suppress(Exception):hold()
   with contextlib.suppress(Exception):robot.stop()
'''


WORKER = RESET_PLANNER + '\n' + WORKER


class NGLink:
    def __init__(self,args,profile,data,worker=None):
        self.inbox=queue.Queue();self.send_lock=threading.Lock()
        loader='import base64,sys;exec(base64.b64decode(sys.stdin.buffer.readline()))'
        remote='cd '+shlex.quote(args.pi_folder)+' && python3 -B -u -c '+shlex.quote(loader)
        self.process=subprocess.Popen(['ssh','-T','-o','BatchMode=yes','-o','ConnectTimeout=5',args.host,remote],
            stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True,encoding='utf-8')
        self.process.stdin.write(base64.b64encode((WORKER if worker is None else worker).encode()).decode()+'\n')
        self.send({'core':base64.b64encode(Path(core.__file__).read_bytes()).decode(),
                   'profile':profile,'teaching':data})
        threading.Thread(target=self.read,daemon=True).start()
    def read(self):
        try:
            for line in self.process.stdout:self.inbox.put(json.loads(line))
        finally:self.inbox.put({'event':'FAULT','detail':'NG connection closed; physical state must be checked.'})
    def send(self,command):
        with self.send_lock:
            self.process.stdin.write(json.dumps(command)+'\n');self.process.stdin.flush()
    def close(self):
        try:self.send({'action':'stop'});self.process.stdin.close()
        except (OSError,ValueError):pass
        try:self.process.wait(timeout=5)
        except subprocess.TimeoutExpired:self.process.terminate()


class NGController:
    def __init__(self,args,folder,profile):
        self.args,self.profile=args,copy.deepcopy(profile)
        self.path=Path(folder)/'r4_ng_conveyor_teaching.json'
        self.data=json.loads(self.path.read_text(encoding='utf-8')) if self.path.is_file() else {'schema':1,'poses':{},'measuredCoords':{}}
        self.link=None;self.state='IDLE';self.message='Click NG once: wait for wafer, pick, place on conveyor, return CENTER.'
        self.pending=None;self.confirm=None;self.last_heartbeat=0;self.dry_completed=None;self.last_event=None
    def persist(self):
        temporary=self.path.with_suffix('.tmp');temporary.write_text(json.dumps(self.data,indent=2),encoding='utf-8');temporary.replace(self.path)
    def safe_to_leave(self):return self.link is None or self.state=='AT_CENTER'
    def close(self):
        if self.link:self.link.close()
        self.link=None
        if self.state=='WAIT_WAFER':self.state='IDLE'
    def arm(self):
        if not self.args.live:raise ValueError('NG automatic cycle requires --live.')
        if self.state in ('CONNECTING','WORKING','WAIT_WAFER'):
            self.message='NG cycle already active; waiting for wafer or CENTER return.'
            return False
        if self.state=='FAULT':raise ValueError('Check the stopped robot and RESET before starting NG again.')
        if not self.path.is_file():raise ValueError('Teach NG PLACE and ABOVE with the separate teaching tool first.')
        data=json.loads(self.path.read_text(encoding='utf-8'))
        validate_route(self.profile,data)
        self.close();self.data=data;self.pending=None;self.confirm=None;self.last_event=None
        self.state='WAIT_WAFER'
        self.message='NG armed: waiting for wafer. Automatic pickup -> conveyor -> CENTER.'
        return True
    def dispatch(self,command):
        if not self.args.live:raise ValueError('NG robot controls require --live.')
        if self.link is None:
            self.link=NGLink(self.args,self.profile,self.data);self.state='CONNECTING';self.pending=command
        else:self.link.send(command);self.state='WORKING'
        self.message='NG: travel 65 / pickup 40 / placement 50. Keep hands clear.'
    def action(self,name):
        if name=='load':return self.arm()
        if name not in ('reload','dry','accept','load'):
            raise ValueError('Teaching is available only in r4_teach_ng_conveyor.py.')
        if self.state in ('CONNECTING','WORKING','WAIT_WAFER'):
            self.message='Wait for the current NG action.';return
        if name=='reload':
            if not self.safe_to_leave():raise ValueError('Check robot state before restarting NG.')
            self.close()
            if not self.path.is_file():raise ValueError('NG teaching file missing. Run separate teaching tool first.')
            self.data=json.loads(self.path.read_text(encoding='utf-8'))
            validate_route(self.profile,self.data)
            self.state='IDLE';self.confirm=None;self.dry_completed=None
            self.message='Saved NG PLACE/ABOVE loaded. Start at CENTER.'
            return
        if self.state=='FAULT':
            self.message='NG fault: check physical state before restart.';return
        if name in ('dry','load'):
            validate_route(self.profile,self.data)
            if name=='load' and self.data.get('routeVerifiedDigest')!=digest(self.profile,self.data):
                raise ValueError('Run DRY TEST, inspect clearance, then ACCEPT ROUTE first.')
            if self.confirm!=name:
                self.confirm=name
                self.message='Belts stopped; route clear; remove hands. Press same button again to run.'
                return
            self.confirm=None
            if name=='load':self.state='WAIT_WAFER';self.message='NG armed: waiting for wafer at fixed pickup.'
            else:self.dispatch({'action':'dry'})
        elif name=='accept':
            if self.dry_completed!=digest(self.profile,self.data):raise ValueError('Complete a DRY TEST of the current poses first.')
            self.data['routeVerifiedDigest']=self.dry_completed;self.persist()
            self.message='NG route clearance accepted. PICK -> NG is available.'
    def tick(self,scene):
        now=time.monotonic()
        if self.link:
            try:
                if now-self.last_heartbeat>=.3:
                    self.link.send({'action':'heartbeat'});self.last_heartbeat=now
                while True:
                    event=self.link.inbox.get_nowait();kind=event['event'];self.last_event=kind
                    if kind=='READY':
                        self.link.send(self.pending);self.pending=None;self.state='WORKING'
                    elif kind=='AT_PICK_ABOVE':self.message='NG: pickup ABOVE reached; transferring to conveyor.'
                    elif kind in ('AT_CENTER','DRY_DONE','LOAD_DONE','RESET_DONE'):
                        self.state='AT_CENTER'
                        if kind=='RESET_DONE':self.message='RESET DONE: jaws open, at CENTER. Saved teaching unchanged.'
                        elif kind=='DRY_DONE':
                            self.dry_completed=digest(self.profile,self.data)
                            self.message='DRY completed at CENTER. If no contact and positions correct, press ACCEPT ROUTE.'
                        else:self.message=('NG cycle finished at CENTER. Click NG once for next wafer.' if kind=='LOAD_DONE' else 'At CENTER.')
                    elif kind=='FAULT':self.state='FAULT';self.message=event['detail']
            except queue.Empty:pass
            except (OSError,ValueError) as exc:self.state='FAULT';self.message=str(exc)
        if self.state=='WAIT_WAFER' and scene.pick_center is not None:
            self.dispatch({'action':'load'})


def paint(cv2,shown,ng):
    for index,(name,label) in enumerate(BUTTONS):
        x=8+index*118;y=46
        cv2.rectangle(shown,(x,y),(x+112,y+32),(40,40,40),-1)
        cv2.rectangle(shown,(x,y),(x+112,y+32),(230,230,230),1)
        cv2.putText(shown,label,(x+4,y+21),cv2.FONT_HERSHEY_SIMPLEX,.38,(255,255,255),1,cv2.LINE_AA)
    lines=['NG '+ng.state+': '+ng.message,'Saved: '+', '.join(sorted(ng.data.get('poses',{})))]
    for index,line in enumerate(lines):
        # Keep instructions in view without changing the camera image size.
        for row in range((len(line)+104)//105):
            text=line[row*105:(row+1)*105];y=96+index*36+row*16
            cv2.rectangle(shown,(6,y-13),(954,y+4),(15,15,15),-1)
            cv2.putText(shown,text,(10,y),cv2.FONT_HERSHEY_SIMPLEX,.4,(255,255,255),1,cv2.LINE_AA)
    return shown


def clicked(x,y):
    if 46<=y<=78:
        for i,(name,label) in enumerate(BUTTONS):
            if 8+i*118<=x<=120+i*118:return name
    return None
