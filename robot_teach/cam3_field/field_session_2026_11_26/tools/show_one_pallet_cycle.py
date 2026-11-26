"""Supervised single-pocket demonstration with live camera freshness heartbeats."""
import datetime,json,queue,sys,threading,time
from pathlib import Path
from types import SimpleNamespace
import cv2
root=Path(__file__).resolve().parents[1]/'runtime';sys.path.insert(0,str(root))
import r4_auto_cycle_pallet as core,r4_pallets_ab as ab,r4_ng_conveyor as ng
requested=sys.argv[1].upper() if len(sys.argv)>1 else 'A1'
name=requested[0] if requested[0] in ('A','B') else 'A'
slot=requested[-1]
if slot not in core.SLOTS:raise ValueError('Invalid slot')
spec=ab.read_json(root/'r4_pallets_ab.json')['pallets'][name]
profile=ab.read_json(root/spec['profile'])
args=SimpleNamespace(brightness=85,camera=1,backend='DSHOW',host='r4-pi',pi_folder=core.PI_FOLDER)
record=ab.PalletRecord(name,spec,root,cv2,args,(1920,1080))
branch=r'''
    elif action=='one_pick':
     idle();empty()
     robot.wafer_alignment=cmd['alignment']
     for seed in robot.field.slots[cmd['slot']]:
      corrected=robot.shifted_joints(seed,cmd['offset'])
      robot.aligned_wrist(corrected,robot.wafer_alignment)
     robot.pick(list(robot.field.pick.origin),False)
     event=('AT_PICK_ABOVE',{'angles':robot.bench.angles()})
    elif action=='one_place':
     idle()
     robot.place(cmd['slot'],False,cmd['offset'])
     if not robot.stop():raise RuntimeError('CENTER stop not confirmed')
     event=('AT_CENTER',{'angles':robot.bench.angles(),'moving':robot.robot.is_moving(),'gripper':robot.jaw_value()})
'''
needle="    else:raise ValueError('Unknown NG action.')";assert ng.WORKER.count(needle)==1
worker=ng.WORKER.replace(needle,branch+'\n'+needle);compile(worker,'single_cycle_worker','exec')
cv2.setNumThreads(2);cap=cv2.VideoCapture(1,cv2.CAP_DSHOW)
cap.set(cv2.CAP_PROP_FOURCC,cv2.VideoWriter_fourcc(*'MJPG'));cap.set(cv2.CAP_PROP_FRAME_WIDTH,1920);cap.set(cv2.CAP_PROP_FRAME_HEIGHT,1080)
cap.set(cv2.CAP_PROP_AUTOFOCUS,0);cap.set(cv2.CAP_PROP_FOCUS,332)
link=None;done=threading.Event();last_frame=[0.];events=[];state='PREPARE';ready=False;start=time.monotonic();verified=False
title='CAM3 '+name+slot+' ONE CYCLE | Q STOP'
def hb():
 while not done.wait(.25):
  if time.monotonic()-last_frame[0]>1.:continue
  try:link.send({'action':'heartbeat'})
  except (OSError,ValueError):return
try:
 cv2.namedWindow(title)
 while time.monotonic()-start<160:
  ok,frame=cap.read()
  if not ok:raise RuntimeError('USB camera unavailable')
  now=time.monotonic();last_frame[0]=now
  shown=core.fit_frame(cv2,frame)
  cv2.rectangle(shown,(0,0),(960,40),(20,20,20),-1)
  cv2.putText(shown,name+slot+' ONE CYCLE: '+state,(12,27),cv2.FONT_HERSHEY_SIMPLEX,.6,(255,255,255),1,cv2.LINE_AA)
  cv2.imshow(title,shown)
  if cv2.waitKey(1)&255 in (27,ord('q')):raise RuntimeError('Operator stopped')
  if state in ('PREPARE','VERIFY_TARGET'):
   scene=record.observe(frame,now)
   if not scene.pallet_visible or scene.slot_states[int(slot)-1]!=core.EMPTY or scene.pallet_offsets is None:continue
   if state=='PREPARE':
    if scene.pick_center is None or scene.wafer_alignment is None:continue
    if link is None:
     alignment=scene.wafer_alignment;offset=list(scene.pallet_offsets[int(slot)-1])
     link=ng.NGLink(args,profile,{},worker=worker)
     threading.Thread(target=hb,daemon=True).start();state='CONNECTING'
   else:
    offset=list(scene.pallet_offsets[int(slot)-1]);link.send({'action':'one_place','slot':slot,'offset':offset});state='PLACING'
    print(json.dumps({'event':'PLACE_REQUESTED','slot':slot,'offset':offset}),flush=True)
  if link is not None:
   try:
    while True:
     event=link.inbox.get_nowait();events.append(event);print(json.dumps(event),flush=True)
     if event['event']=='FAULT':raise RuntimeError(event['detail'])
     if event['event']=='READY':
      link.send({'action':'one_pick','slot':slot,'offset':offset,'alignment':alignment});state='PICKING'
     elif event['event']=='AT_PICK_ABOVE':
      record.vision.history.clear();state='VERIFY_TARGET'
     elif event['event']=='AT_CENTER':
      verified=True;state='CENTER DONE';break
   except queue.Empty:pass
  if verified:
   result={'pallet':name,'slot':slot,'events':events,'profileDigest':core.profile_digest(profile),'alignment':alignment,
           'offset':offset,'returnedToCenter':True,'operatorPlacementConfirmed':False,
           'utc':datetime.datetime.now(datetime.timezone.utc).isoformat()}
   (Path(__file__).resolve().parents[1]/'evidence'/('r4_'+name+slot+'_one_cycle_result.json')).write_text(json.dumps(result,indent=2)+'\n',encoding='utf-8')
   break
 else:raise RuntimeError('Single cycle timed out')
finally:
 done.set()
 if link:link.close()
 cap.release();cv2.destroyAllWindows()
