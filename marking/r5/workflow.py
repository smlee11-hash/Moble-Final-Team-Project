from __future__ import annotations
from dataclasses import asdict
from pathlib import Path
import hashlib
import json
import time
import uuid
import threading
import cv2
import numpy as np
from .geometry import Calibration,targets_for
from .vision import detect,pose_drift_mm,verify_marks
from .plotter import MotionError,Cancelled
from .defects import Inspection,inspect_wafer


REFERENCE_DRIFT_LIMIT_MM = .35


def write_image(path,image):
    ok,data=cv2.imencode('.png',image)
    if not ok:raise RuntimeError('사진 저장 실패')
    Path(path).write_bytes(data.tobytes())


def stable_capture(camera, timeout=3., reference=None, stop=None, newer_than=0., *,
                   detector=None, min_stable_s=0., on_reference_drift=None):
    if detector is None:
        detector = detect
    deadline = time.monotonic() + timeout
    first_pose, first_stamp, frame_count = None, 0., 0
    last_stamp = newer_than
    while time.monotonic() < deadline:
        if stop and stop.is_set():
            raise Cancelled('중지됨')
        frame, stamp = camera.snapshot()
        if frame is None or time.monotonic() - stamp > .65:
            raise MotionError('카메라 최신 영상이 없습니다.')
        if stamp <= last_stamp:
            time.sleep(.02)
            continue
        if min_stable_s and stamp - last_stamp > .65:
            first_pose = None
        last_stamp = stamp
        detection = detector(frame)
        if detection is None:
            first_pose = None
            time.sleep(.02)
            continue
        if reference is not None:
            drift = pose_drift_mm(reference, detection.pose)
            if drift > REFERENCE_DRIFT_LIMIT_MM:
                if on_reference_drift is not None:
                    on_reference_drift(frame, stamp, detection, drift)
                raise MotionError(f'원판이 이동했습니다. 기준점 이동 {drift:.3f} mm '
                                  f'(허용 {REFERENCE_DRIFT_LIMIT_MM:.2f} mm 초과).')
        if first_pose is None or pose_drift_mm(first_pose, detection.pose) > .2:
            first_pose, first_stamp, frame_count = detection.pose, stamp, 0
        frame_count += 1
        if frame_count >= 4 and stamp - first_stamp >= min_stable_s:
            return frame, stamp, detection
    raise MotionError('원판 기준점/정지 상태를 안정적으로 확인하지 못했습니다.')


def stable_inspection(camera, frame, stamp, detection, stop, *, detector=None):
    reference=detection.pose
    first=inspect_wafer(frame,reference)
    if first.state=='REVIEW_REQUIRED':
        return first,frame,detection
    points={die:[point] for die,point in first.targets.items()}
    expected=[(item['id'],item['state']) for item in first.rows]
    for _ in range(2):
        frame,stamp,detection=stable_capture(camera,reference=reference,stop=stop,newer_than=stamp,
                                             detector=detector)
        result=inspect_wafer(frame,detection.pose)
        observed=[(item['id'],item['state']) for item in result.rows]
        if (result.state!=first.state or observed!=expected or result.targets.keys()!=points.keys() or
                any(np.linalg.norm(np.asarray(point)-points[die][0])>.4 for die,point in result.targets.items())):
            return Inspection('REVIEW_REQUIRED',result.rows,{},'프레임 간 불량 유형 또는 위치가 달라 마킹을 보류했습니다.'),frame,detection
        for die,point in result.targets.items():points[die].append(point)
    targets={die:np.median(values,axis=0).tolist() for die,values in points.items()}
    return Inspection(first.state,result.rows,targets),frame,detection


class Runner:
    def __init__(self,camera,plotter,profile,calibration,folder,log=lambda _:None):
        self.camera=camera;self.plotter=plotter;self.profile=profile;self.calibration=calibration;self.folder=Path(folder);self.log=log

    def run(self,dies,custom=None,diameter=1,permit=False,session_confirmed=False,tracking_id='',reference_pose=None,
            automatic=False):
        p=self.plotter;pr=self.profile
        pr.validate()
        if not permit:raise MotionError('벨트 정지·로봇 이탈을 확인하세요. 이 확인은 벤치 시험용이며 R1 자동 인터록을 대신하지 않습니다.')
        if not session_confirmed:raise MotionError('이번 연결의 원점/별도 보정점 확인이 필요합니다.')
        if not p.simulated and self.camera.source!='usb':raise MotionError('실제 마킹은 실시간 USB 카메라에서만 가능합니다.')
        if p.simulated != (self.camera.source=='simulated'):raise MotionError('가상/실제 장치를 혼합해서 마킹할 수 없습니다.')
        status=p.ready();pr.bounds(status['xy']);binding=self.camera.binding()
        if automatic and '|Pn:' in status.get('raw',''):
            raise MotionError('리미트 스위치를 해제한 뒤 자동 마킹을 준비하세요.')
        if not self.calibration.usable(binding,status['wco']):raise MotionError('카메라·보정·WCO 조건이 바뀌었거나 별도 보정점 검증 전입니다.')
        epoch=p.epoch
        if hasattr(p,'expected_epoch'):p.expected_epoch=epoch
        before,stamp,d=stable_capture(self.camera,reference=reference_pose,stop=p.cancel)
        inspection=None
        if automatic:
            inspection,before,d=stable_inspection(self.camera,before,stamp,d,p.cancel)
            dies=list(inspection.targets)
            custom=inspection.targets
        targets=[]
        if not automatic or dies:
            targets=targets_for(d.pose,dies,custom,diameter)
            work=self.calibration.project([t['pixel'] for t in targets])
            for t,xy in zip(targets,work):pr.bounds(xy);t['work_mm']=xy.tolist()
        job_id=uuid.uuid4().hex
        job=self.folder/(time.strftime('%Y%m%d_%H%M%S')+'_'+job_id[:8]);job.mkdir(parents=True,exist_ok=False)
        record={'schema':'r5-station/job-v1','job_id':job_id,'tracking_id':tracking_id,'simulated':p.simulated,
                'state':'RUNNING','targets':targets,'commanded_dies':[],'verified_marks':[],'release_ready':False,
                'physical_pen_up_sensor':False,'calibration':asdict(self.calibration),'profile':asdict(pr)}
        if inspection:
            record['inspection']=asdict(inspection)
        write_image(job/'before.png',before)
        def save():
            temp=job/'result.tmp';temp.write_text(json.dumps(record,ensure_ascii=False,indent=2),encoding='utf-8');temp.replace(job/'result.json')
        save()
        if inspection and not targets:
            record['state']=inspection.state
            save()
            return record,job
        if inspection:self.log('CAM2 자동 검사 완료 → '+', '.join(dies))
        watch_done=threading.Event()
        def watch_camera():
            while not watch_done.wait(.1):
                _,last=self.camera.snapshot()
                if self.camera.error or time.monotonic()-last>.8:
                    self.log('카메라 영상 단절 → Feed Hold 요청');p.stop();return
        watcher=threading.Thread(target=watch_camera,daemon=True);watcher.start()
        try:
            p.send('G21 G90')
            p.pen(True,pr)
            for t in targets:
                p.check()
                if p.epoch!=epoch:raise MotionError('플로터가 재시작되었습니다. 원점과 보정을 다시 확인하세요.')
                stable_capture(self.camera,reference=d.pose,stop=p.cancel)
                latest=p.query()
                if not np.allclose(latest.get('wco',[])[:2],status['wco'][:2],atol=.02):raise MotionError('작업 오프셋이 바뀌었습니다.')
                if automatic and latest.get('pins'):
                    raise MotionError('리미트 또는 정지 입력이 감지되었습니다.')
                self.log(f"{t['die']} 이동: 작업좌표 {t['work_mm']}")
                p.move(t['work_mm'],pr)
                if automatic:
                    stable_capture(self.camera,reference=d.pose,stop=p.cancel)
                    latest=p.query()
                    if latest.get('pins') or not np.allclose(latest.get('wco',[])[:2],status['wco'][:2],atol=.02):
                        raise MotionError('이동 후 리미트 입력 또는 작업 오프셋 변화를 감지했습니다.')
                p.pen(False,pr);p.pause(pr.dwell);p.pen(True,pr)
                record['commanded_dies'].append(t['die']);save()
                if p.simulated:self.camera.add_ink(t['sticker_mm'])
            p.pen(True,pr);p.move([pr.park_x,pr.park_y],pr);p.idle()
            if p.epoch!=epoch:raise MotionError('플로터 재시작 감지')
            # Let the camera acquire a genuinely new post-mark frame.
            p.pause(.2)
            after,_,after_detection=stable_capture(self.camera,reference=d.pose,stop=p.cancel)
            checks=verify_marks(before,d.pose,after,after_detection.pose,targets)
            record['verified_marks']=checks;record['state']='VERIFIED' if all(c['verified'] for c in checks) else 'VERIFY_FAILED'
            record['release_ready']=record['state']=='VERIFIED'
            write_image(job/'after.png',after);save();self.log(record['state']+' / '+str(job))
            return record,job
        except Exception as e:
            p.stop();record['state']='CANCELLED' if isinstance(e,Cancelled) else 'FAULT';record['error']=str(e);record['release_ready']=False;save()
            self.log('FAULT: '+str(e)+' / 펜 상태 불명, 자동 배출/재마킹 금지')
            raise
        finally:
            watch_done.set();watcher.join(timeout=.5)
