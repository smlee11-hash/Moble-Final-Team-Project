"""Supervised local eight-wafer trial for the saved 12-01-12 teaching set."""
import base64
from datetime import datetime
import json
from pathlib import Path
import queue
import subprocess
import sys
import threading
import time
from types import SimpleNamespace

HERE = Path(__file__).resolve().parent
RUNTIME = HERE.parent/'field_session_2026_11_26/runtime'
ROOT = RUNTIME.parents[3]
BUNDLE = HERE/'data/12-01-12'
LOCAL = ROOT/'local_data/r4_120112'
sys.path[:0] = [str(RUNTIME), str(RUNTIME.parents[3])]
import r4_auto_cycle_pallet as core
import r4_pallets_ab as ab


WORKER = r'''
import base64,contextlib,fcntl,json,queue,sys,threading,time
from pathlib import Path
n={'__name__':'supervised_120112'}
init=json.loads(sys.stdin.readline())
exec(base64.b64decode(init['core']),n)
planner={'__name__':'pickup_orientation'}
exec(base64.b64decode(init['planner']),planner)
recovery={'__name__':'center_recovery'}
exec(base64.b64decode(init['recovery']),recovery)
cancel=threading.Event(); inbox=queue.Queue(); heartbeat=[time.monotonic()]
threading.Thread(target=n['read_commands'],args=(inbox,cancel,heartbeat),daemon=True).start()
def emit(event,**fields):
 print(json.dumps(dict(event=event,**fields)),file=sys.__stdout__,flush=True)
r=None
with Path('.cam3_pallet_a_cycle.lock').open('a') as lock:
 fcntl.flock(lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
 try:
  fields={k:n['Field'](v) for k,v in init['profiles'].items()}
  with contextlib.redirect_stdout(sys.stderr):
   r=n['PiRobot'](fields['A'],cancel,heartbeat,serial_device=init['serialDevice'])
   if init.get('recoverCenter'):
    route=recovery['recover_center'](r,fields)
    emit('CENTER_RECOVERED',route=[label for label,_ in route],gripper='OPEN')
    raise SystemExit(0)
   if not r.at_line_standby():raise RuntimeError('CENTER and open empty gripper unconfirmed')
  for f in fields.values():
   if (f.center,f.above,f.pick_joints)!=(fields['A'].center,fields['A'].above,fields['A'].pick_joints):
    raise ValueError('A/B pickup teaching differs')
   for route in f.slots.values():
    for pose in route:r.helper.validate_pose(pose)
  heartbeat[0]=time.monotonic();emit('READY')
  sequence=[(dock,slot) for dock in ('A','B') for slot in ('1','2','3','4')]
  index=int(init.get('startIndex',0));state='WAIT'
  if not 0<=index<8:raise ValueError('Invalid resume index')
  while not cancel.is_set():
   try:cmd=inbox.get(timeout=.2)
   except queue.Empty:r.check_cancel();continue
   if cmd is None:break
   if cmd['action']=='pick' and state=='WAIT' and index<len(sequence):
    dock,slot=sequence[index]
    if (cmd['dock'],cmd['plannedSlot'])!=(dock,slot):raise ValueError('Unexpected trial destination')
    with contextlib.redirect_stdout(sys.stderr):
     r.field=fields[dock]
     if not r.at_line_standby():raise RuntimeError('CENTER or open jaw changed')
     offset=cmd['plannedOffset'];r.field.corrected_place(slot,offset)
     r.wafer_alignment=cmd['waferAlignment']
     plan=planner['plan_pickup'](r,init['profiles'][dock],n['Field'],slot,offset,r.wafer_alignment)
     emit('PICKUP_PLAN',dock=dock,slot=slot,shiftDeg=plan['shiftDeg'],routeKey=plan['routeKey'],
          targetJ6=[p[5] for p in plan['targets']],attempts=plan['attempts'])
     if plan['shiftDeg'] and plan['routeKey'] not in init.get('checkedPickupRoutes',[]):
      raise RuntimeError('Alternate pickup route requires empty-gripper contact check: '+plan['routeKey'])
     r.field=n['Field'](plan['profile'])
     r.pick(cmd['pixel'])
    state='HOLD';emit('AT_PICK_ABOVE')
   elif cmd['action']=='place' and state=='HOLD':
    if cmd['slot']!=sequence[index][1]:raise ValueError('Reserved slot changed')
    with contextlib.redirect_stdout(sys.stderr):r.place(cmd['slot'],offset=cmd['offset'])
    if not r.stop():raise RuntimeError('CENTER stop unconfirmed')
    index+=1;state='WAIT';emit('AT_CENTER')
   else:raise ValueError('Unexpected trial command')
 except Exception as e:
  if r is not None:
   with contextlib.suppress(Exception):r.stop()
  emit('FAULT',detail=str(e))
 finally:
  if r is not None:r.stop()
'''


class TrialLink:
    def __init__(self, profiles, options, start_index=0, checked_routes=(), recover_center=False):
        self.inbox = queue.Queue()
        self.send_lock = threading.Lock()
        loader = 'import base64,sys;exec(base64.b64decode(sys.stdin.buffer.readline()))'
        import shlex
        remote = 'cd '+shlex.quote(options.pi_folder)+' && python3 -B -u -c '+shlex.quote(loader)
        self.process = subprocess.Popen(['ssh','-T','-o','BatchMode=yes','-o','ConnectTimeout=5',options.host,remote],
                                        stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding='utf-8')
        self.process.stdin.write(base64.b64encode(WORKER.encode()).decode() + '\n')
        self.send({'core': base64.b64encode(Path(core.__file__).read_bytes()).decode(),
                   'planner':base64.b64encode((HERE/'r4_pickup_orientation.py').read_bytes()).decode(),
                   'recovery':base64.b64encode((HERE/'r4_center_recovery.py').read_bytes()).decode(),
                   'recoverCenter':recover_center,'serialDevice':options.serial_device,
                   'profiles': profiles, 'startIndex':start_index,'checkedPickupRoutes':list(checked_routes)})
        threading.Thread(target=self.read, daemon=True).start()

    def read(self):
        try:
            for line in self.process.stdout:
                self.inbox.put(json.loads(line))
        finally:
            self.inbox.put({'event':'FAULT','detail':'Pi connection closed'})

    def send(self, cmd):
        with self.send_lock:
            self.process.stdin.write(json.dumps(cmd)+'\n')
            self.process.stdin.flush()

    def stop(self):
        try:self.send({'action':'stop'})
        except (OSError,ValueError):pass

    def close(self):
        self.stop()
        try:self.process.wait(timeout=5)
        except subprocess.TimeoutExpired:self.process.terminate()


class Destination:
    def __init__(self, link, dock):
        self.link, self.dock = link, dock

    def send(self, cmd):
        self.link.send(dict(cmd,dock=self.dock) if cmd['action']=='pick' else cmd)

    def stop(self):self.link.stop()


def main():
    import argparse
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--host',required=True,help='Pi SSH alias or user@host; local setting')
    parser.add_argument('--pi-folder',required=True,help='Existing Pi helper folder')
    parser.add_argument('--serial-device',required=True,help='Pi robot serial device; local setting')
    parser.add_argument('--camera',type=int,default=0)
    parser.add_argument('--backend',default='DSHOW')
    parser.add_argument('--brightness',type=int,default=85)
    parser.add_argument('--start',action='store_true')
    parser.add_argument('--resume',action='store_true')
    parser.add_argument('--monitor-only',action='store_true')
    options=parser.parse_args()
    import cv2
    import numpy as np
    cv2.setNumThreads(2)
    restart_requested=False
    args=SimpleNamespace(config=HERE/'r4_pallets_ab.json',camera=options.camera,backend=options.backend,brightness=options.brightness)
    folder,size,records=ab.load_records(args)
    profiles={dock:ab.read_json(BUNDLE/f'r4_feed_profile_{dock}_saved.json') for dock in ('A','B')}
    for dock,record in records.items():record.field=ab.PalletField(profiles[dock],dock)
    marks=ab.load_alignment_marks(folder,size)
    stamp=datetime.now().strftime('%Y%m%d_%H%M%S')
    LOCAL.mkdir(parents=True,exist_ok=True)
    log=(LOCAL/f'auto_AB_{stamp}_{time.monotonic_ns()}.jsonl').open('x',encoding='utf-8')
    def record(data):
        log.write(json.dumps(dict(data,at=datetime.now().isoformat()),ensure_ascii=False)+'\n');log.flush()
        print(json.dumps(data,ensure_ascii=False),flush=True)
    camera=cv2.VideoCapture(options.camera,{'DSHOW':cv2.CAP_DSHOW,'MSMF':cv2.CAP_MSMF,'ANY':cv2.CAP_ANY}[options.backend])
    link=None;recovery_link=None;relay=ab.CameraHeartbeatRelay(lambda:(link,recovery_link))
    captures=queue.Queue(maxsize=1);capture_done=threading.Event();capture_thread=None
    def capture():
        while not capture_done.is_set():
            ok,img=camera.read();stamp=time.monotonic()
            if ok:relay.frame_received()
            try:captures.get_nowait()
            except queue.Empty:pass
            captures.put((ok,img,stamp))
            if not ok:break
    cycle=None;index=0;armed=False;wait_empty=False;baseline={};last_tick=None
    sequence=[(d,s) for d in ('A','B') for s in core.SLOTS]
    monitor_only='--monitor-only' in sys.argv
    message=('HOLD: previous trial stopped after PICK | MONITOR ONLY | Q: CLOSE'
             if monitor_only else '12-01-12 | C: CENTER + OPEN | G: START | R: RESUME | Q: STOP')
    title='CAM3 12-01-12 AUTO A1-B4 | G start | Q stop'
    try:
        if not camera.isOpened():raise RuntimeError('CAM3 unavailable')
        camera.set(cv2.CAP_PROP_FOURCC,cv2.VideoWriter_fourcc(*'MJPG'))
        camera.set(cv2.CAP_PROP_FRAME_WIDTH,size[0]);camera.set(cv2.CAP_PROP_FRAME_HEIGHT,size[1])
        camera.set(cv2.CAP_PROP_AUTOFOCUS,0)
        if not camera.set(cv2.CAP_PROP_FOCUS,332):raise RuntimeError('Saved focus restore failed')
        capture_thread=threading.Thread(target=capture,daemon=True);capture_thread.start()
        while True:
            # USB startup may take longer than a live frame interval. No robot
            # connection exists yet; retain the short timeout once running.
            try:ok,frame,now=captures.get(timeout=5 if last_tick is None and not armed else 1)
            except queue.Empty:raise RuntimeError('CAM3 capture timeout; trial stopped')
            if not ok or frame is None or frame.shape[:2]!=size[::-1]:raise RuntimeError('CAM3 frames unavailable')
            if armed and time.monotonic()-relay.last_frame>1:raise RuntimeError('CAM3 frame gap; trial stopped')
            last_tick=now
            moving=recovery_link is not None or (cycle is not None and cycle.state in ('PICKING','PLACING'))
            if not moving:
                for dock,r in records.items():
                    r.observe(frame,now)
                    if dock in baseline and r.scene.pallet_offsets is not None:
                        r.scene.pallet_offsets=(np.asarray(r.scene.pallet_offsets)-baseline[dock]).tolist()
            if time.monotonic()-now>1:
                if armed:raise RuntimeError('Vision result stale; trial stopped')
                continue
            if recovery_link is not None:
                try:recovery_event=recovery_link.inbox.get_nowait()
                except queue.Empty:recovery_event=None
                if recovery_event:
                    record(recovery_event)
                    if recovery_event['event'] in ('CENTER_RECOVERED','FAULT'):
                        recovery_link.close();recovery_link=None
                        message=('CENTER | GRIPPER OPEN | G: START | C: CENTER + OPEN'
                                 if recovery_event['event']=='CENTER_RECOVERED'
                                 else 'CENTER HOLD: '+recovery_event['detail'])
                        for r in records.values():r.vision.history.clear();r.notch_history.clear()
            if armed:
                event=None
                try:event=link.inbox.get_nowait()
                except queue.Empty:pass
                if event:
                    record(event)
                    if event['event']=='FAULT':raise RuntimeError(event['detail'])
                fresh=not event or event['event'] not in ('AT_PICK_ABOVE','AT_HOLD','AT_CENTER')
                if not fresh:
                    for r in records.values():r.vision.history.clear();r.notch_history.clear()
                if cycle is not None:
                    dock,slot=sequence[index]
                    if fresh or event:
                        cycle.tick(records[dock].scene,event=event,now=now)
                    message=f'{dock}{slot} | {cycle.message}'
                    if cycle.state=='FAULT':raise RuntimeError(cycle.message)
                    if cycle.state=='DONE':
                        record({'event':'SLOT_VERIFIED','slot':dock+slot,'state':'OCCUPIED'})
                        index+=1;cycle=None;wait_empty=True
                if index==len(sequence):
                    message='PALLETS A+B FULL | CENTER | Q: CLOSE'
                    if armed:record({'event':'PALLETS_FULL'});link.stop();armed=False
                elif cycle is None and fresh:
                    if wait_empty:
                        message='Remove any wafer from PICK; waiting for EMPTY before next wafer'
                        if records['A'].scene.pick_cleared:wait_empty=False
                    if not wait_empty:
                        dock,slot=sequence[index]
                        cycle=core.Cycle(records[dock].field,Destination(link,dock))
                        cycle.arm(True,target_slot=slot)
                        message=f'{dock}{slot} waiting for wafer; place one then clear hands'
            selected=sequence[min(index,7)][0]
            canvas=ab.paint(cv2,frame,records,selected,message,'R1',marks)
            cv2.rectangle(canvas,(10,8),(min(canvas.shape[1]-10,1150),54),(20,20,20),-1)
            cv2.putText(canvas,'C: CENTER + OPEN | G: START | R: RESUME | Q: STOP',(18,40),cv2.FONT_HERSHEY_SIMPLEX,.8,(255,255,255),2,cv2.LINE_AA)
            cv2.imshow(title,canvas)
            key=cv2.waitKey(1)&255
            if key in (27,ord('q'),ord('Q')):break
            if key in (ord('r'),ord('R')) and not monitor_only:
                if recovery_link is not None or (cycle is not None and cycle.state not in ('WAIT','DONE')):
                    message='RESUME blocked during active motion; stop first'
                else:
                    restart_requested=True;break
            if key in (ord('c'),ord('C')) and recovery_link is None:
                if cycle is not None and cycle.state not in ('WAIT','DONE'):
                    message='CENTER blocked during active cycle; stop first'
                elif not monitor_only:
                    armed=False;cycle=None
                    if link is not None:link.close();link=None
                    recovery_link=TrialLink(profiles,options,recover_center=True)
                    message='Returning via ABOVE to CENTER, then opening gripper'
            if (key in (ord('g'),ord('G')) or '--start' in sys.argv) and link is None and recovery_link is None and not monitor_only:
                if any(not r.scene.pallet_visible or r.scene.pallet_offsets is None for r in records.values()):
                    message='Need both stable visible pallets before G';continue
                states=tuple(state for d in ('A','B') for state in records[d].scene.slot_states)
                if '--resume' in sys.argv:
                    index=0
                    while index<8 and states[index]==core.OCCUPIED:index+=1
                    if index==8 or states[index:]!=(core.EMPTY,)*(8-index):
                        message='Need occupied prefix followed by verified EMPTY slots';continue
                elif states!=(core.EMPTY,)*8:
                    message='Need both stable EMPTY pallets before G';continue
                baseline={dock:np.asarray(r.scene.pallet_offsets) for dock,r in records.items()}
                record({'event':'START','startIndex':index,'profiles':profiles,'teachingBaselineOffsets':{k:v.tolist() for k,v in baseline.items()}})
                checked=ab.read_json(LOCAL/'pickup_route_checks.json',{}).get('contactFreeRouteKeys',[])
                link=TrialLink(profiles,options,index,checked);armed=True;last_tick=None
    except (Exception,KeyboardInterrupt) as exc:
        message='HOLD: '+str(exc);record({'event':'HOLD','reason':str(exc)})
        print(message,flush=True)
        # Stop motion immediately, but retain the reason on screen for the operator.
        if link is not None:link.close();link=None
        if recovery_link is not None:recovery_link.close();recovery_link=None
        if 'frame' in locals():
            while True:
                try:
                    ok,latest,_=captures.get_nowait()
                    if ok:frame=latest
                except queue.Empty:pass
                if recovery_link is not None:
                    try:recovery_event=recovery_link.inbox.get_nowait()
                    except queue.Empty:recovery_event=None
                    if recovery_event:
                        record(recovery_event)
                        if recovery_event['event'] in ('CENTER_RECOVERED','FAULT'):
                            recovery_link.close();recovery_link=None
                            message=('CENTER | GRIPPER OPEN | Reopen window to resume'
                                     if recovery_event['event']=='CENTER_RECOVERED'
                                     else 'CENTER HOLD: '+recovery_event['detail'])
                cv2.imshow(title,ab.paint(cv2,frame,records,'A',message+' | C: CENTER + OPEN | R: RESUME | Q: CLOSE','R1',marks))
                key=cv2.waitKey(50)&255
                if key in (27,ord('q'),ord('Q')):break
                if key in (ord('r'),ord('R')) and recovery_link is None and not monitor_only:
                    restart_requested=True;break
                if key in (ord('c'),ord('C')) and recovery_link is None and not monitor_only:
                    recovery_link=TrialLink(profiles,options,recover_center=True)
                    message='Returning via ABOVE to CENTER, then opening gripper'
                if cv2.getWindowProperty(title,cv2.WND_PROP_VISIBLE)<1:break
    finally:
        relay.close()
        if link is not None:link.close()
        if recovery_link is not None:recovery_link.close()
        capture_done.set()
        if capture_thread is not None:capture_thread.join(timeout=2)
        camera.release();cv2.destroyAllWindows();log.close()
    if restart_requested:
        for flag in ('--resume','--start'):
            if flag not in sys.argv:sys.argv.append(flag)
    return restart_requested


if __name__=='__main__':
    while main():pass
