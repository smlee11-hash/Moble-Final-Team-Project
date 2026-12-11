from __future__ import annotations
import copy
from collections import deque
import queue
import threading
import time
import sys
import cv2
from .vision import synthetic_frame


def fourcc_name(value):
    value = int(value)
    return ''.join(chr((value >> (8*i)) & 255) for i in range(4)).strip('\x00') or 'unknown'


class Camera:
    def __init__(self):
        self.lock=threading.Lock();self.frame=None;self.timestamp=0.;self.source='none';self.error=''
        self.stop_event=threading.Event();self.thread=None;self.index=None;self.ink=[];self.circles=[]
        self.requests=queue.Queue();self.metadata={};self.revision=0;self.frame_times=deque(maxlen=61)
        self.virtual_wafer_present=True
        self.frame_observer=None

    def start(self, simulated=True, index=0, width=1920, height=1080,
              backend='DSHOW', pixel_format='MJPG', autofocus=True, fps=30, specimen=None, *, focus=None, exposure=None):
        if backend not in ('MSMF','DSHOW','AUTO') or pixel_format not in ('AUTO','MJPG','YUY2'):
            raise ValueError('지원하지 않는 카메라 연결 설정입니다.')
        self.close();self.stop_event.clear();self.source='simulated' if simulated else 'usb';self.index=index;self.error=''
        self.requests=queue.Queue();self.metadata={};self.revision=int(focus is not None);self.frame_times.clear()
        self.virtual_wafer_present=True
        self.thread=threading.Thread(target=self._loop,args=(simulated,index,width,height,backend,pixel_format,autofocus,fps,specimen,focus,exposure),daemon=True)
        self.thread.start()

    def _set(self, cap, prop, value):
        try:
            accepted=bool(cap.set(prop,value));read=float(cap.get(prop))
            return {'requested':value,'accepted':accepted,'read':read}
        except Exception as error:return {'requested':value,'accepted':False,'error':str(error)}

    def _open(self,index,width,height,backend,pixel_format,autofocus,fps=0,*,focus=None):
        choices=([cv2.CAP_MSMF,cv2.CAP_DSHOW] if backend=='AUTO' else
                 [cv2.CAP_MSMF if backend=='MSMF' else cv2.CAP_DSHOW]) if sys.platform=='win32' else [cv2.CAP_ANY]
        failures=[]
        for api in choices:
            cap=cv2.VideoCapture(index,api)
            try:
                if not cap.isOpened():raise RuntimeError('장치를 열지 못함')
                settings={}
                # Pixel format is negotiated by the driver unless explicitly selected.
                if pixel_format!='AUTO':settings['format']=self._set(cap,cv2.CAP_PROP_FOURCC,cv2.VideoWriter_fourcc(*pixel_format))
                settings['width']=self._set(cap,cv2.CAP_PROP_FRAME_WIDTH,width)
                settings['height']=self._set(cap,cv2.CAP_PROP_FRAME_HEIGHT,height)
                if fps>0:settings['fps']=self._set(cap,cv2.CAP_PROP_FPS,fps)
                if focus is not None:
                    settings['autofocus']=self._set(cap,cv2.CAP_PROP_AUTOFOCUS,0)
                    settings['focus']=self._set(cap,cv2.CAP_PROP_FOCUS,focus)
                elif autofocus:
                    settings['autofocus']=self._set(cap,cv2.CAP_PROP_AUTOFOCUS,1)
                # Some DirectShow drivers reset FOURCC to YUY2 when width/height
                # or FPS changes. Reassert the selected format LAST and verify it.
                if pixel_format!='AUTO':settings['format_final']=self._set(cap,cv2.CAP_PROP_FOURCC,cv2.VideoWriter_fourcc(*pixel_format))
                ok,frame=cap.read()
                if not ok or frame is None:raise RuntimeError('첫 영상 수신 실패')
                metadata={'requested_backend':backend,'backend':cap.getBackendName(),
                          'requested_format':pixel_format,'fourcc':fourcc_name(cap.get(cv2.CAP_PROP_FOURCC)),
                          'requested_resolution':[width,height],'actual_resolution':[frame.shape[1],frame.shape[0]],
                          'fps_read':float(cap.get(cv2.CAP_PROP_FPS)),'startup_settings':settings,
                          'requested_fps':fps,'measured_fps':0.,
                          'autofocus_read':float(cap.get(cv2.CAP_PROP_AUTOFOCUS)),
                          'focus_read':float(cap.get(cv2.CAP_PROP_FOCUS)),
                          'fallback_messages':failures,'control_results':[]}
                return cap,frame,metadata
            except Exception as error:
                failures.append(f'{api}: {error}');cap.release()
        raise RuntimeError('카메라 연결 실패: '+'; '.join(failures)+' · 다른 카메라 앱을 종료하거나 연결 방식을 바꿔보세요.')

    def _loop(self,simulated,index,width,height,backend,pixel_format,autofocus,fps,specimen,focus,exposure):
        cap=None
        manual_exposure=False
        try:
            if not simulated:
                cap,frame,metadata=self._open(index,width,height,backend,pixel_format,autofocus,fps,focus=focus)
                if exposure is not None and metadata['backend'] == 'DSHOW':
                    manual_exposure = bool(cap.set(cv2.CAP_PROP_EXPOSURE, exposure))
                    observed = float(cap.get(cv2.CAP_PROP_EXPOSURE))
                    applied = manual_exposure and observed == exposure
                    metadata['startup_settings']['exposure'] = {
                        'requested': exposure, 'accepted': applied, 'read': observed,
                    }
                    if manual_exposure and not applied:
                        manual_exposure = not bool(cap.set(cv2.CAP_PROP_AUTO_EXPOSURE, 1))
                    if applied:
                        # Wait for frames captured after the exposure change before publishing video.
                        for _ in range(8):
                            ok, frame = cap.read()
                            if not ok or frame is None:
                                raise RuntimeError('노출 설정 후 카메라 영상을 받지 못했습니다.')
                with self.lock:self.metadata=metadata;self.frame=frame;self.timestamp=time.monotonic()
            while not self.stop_event.is_set():
                if simulated:
                    with self.lock:
                        ink, circles, present = list(self.ink), list(self.circles), self.virtual_wafer_present
                    frame,_=synthetic_frame(ink,specimen=specimen,wafer_present=present,circles=circles)
                    if self.stop_event.wait(.04):break
                else:
                    # VideoCapture operations stay on the capture thread.
                    while not self.requests.empty():
                        action,value=self.requests.get_nowait()
                        if action=='settings':result=self._set(cap,cv2.CAP_PROP_SETTINGS,1)
                        elif action=='autofocus':result=self._set(cap,cv2.CAP_PROP_AUTOFOCUS,value)
                        elif action=='focus':
                            result={'auto_off':self._set(cap,cv2.CAP_PROP_AUTOFOCUS,0),
                                    **self._set(cap,cv2.CAP_PROP_FOCUS,value)}
                        with self.lock:
                            self.metadata['control_results']=(self.metadata.get('control_results',[])+[{'action':action,**result}])[-10:]
                            self.metadata['autofocus_read']=float(cap.get(cv2.CAP_PROP_AUTOFOCUS))
                            self.metadata['focus_read']=float(cap.get(cv2.CAP_PROP_FOCUS))
                    ok,frame=cap.read()
                    if not ok or frame is None:raise RuntimeError('카메라 영상 수신이 끊겼습니다.')
                with self.lock:
                    self.frame=frame;self.timestamp=time.monotonic();self.frame_times.append(self.timestamp)
                    stamp = self.timestamp
                    if len(self.frame_times)>1:
                        self.metadata['measured_fps']=(len(self.frame_times)-1)/max(.001,self.frame_times[-1]-self.frame_times[0])
                    self.metadata['actual_resolution']=[frame.shape[1],frame.shape[0]]
                observer = self.frame_observer
                if observer is not None:
                    observer(frame, stamp)
        except Exception as e:self.error=str(e)
        finally:
            if cap is not None:
                if manual_exposure:
                    self._set(cap, cv2.CAP_PROP_AUTO_EXPOSURE, 1)
                cap.release()

    def control(self,action,value=0):
        if self.source!='usb' or not self.thread or not self.thread.is_alive() or self.error:
            raise RuntimeError('실제 카메라의 정상 연결이 필요합니다.')
        if action not in ('settings','autofocus','focus'):raise ValueError('알 수 없는 카메라 설정')
        if action=='settings' and self.details().get('backend')!='DSHOW':
            raise ValueError('드라이버 설정 창은 DirectShow 연결에서 지원됩니다. 연결 방식을 변경하고 다시 연결하세요.')
        if action=='focus' and not 0<=float(value)<=10000:raise ValueError('초점 입력 범위 확인')
        with self.lock:self.revision+=1;self.frame=None;self.timestamp=0.
        self.requests.put((action,value))

    def snapshot(self,copy_frame=True):
        # Capture publishes fresh arrays and never mutates an already published frame.
        with self.lock:return (None if self.frame is None else self.frame.copy() if copy_frame else self.frame),self.timestamp

    def details(self):
        with self.lock:return copy.deepcopy(self.metadata)

    def binding(self):
        with self.lock:
            return {'source':self.source,'index':self.index,'width':self.frame.shape[1] if self.frame is not None else 0,
                    'height':self.frame.shape[0] if self.frame is not None else 0,'processing':'raw-bgr-v1',
                    'backend':self.metadata.get('backend','simulated' if self.source=='simulated' else ''),
                    'fourcc':self.metadata.get('fourcc',''),'optics_revision':self.revision}

    def add_ink(self,xy):
        with self.lock:self.ink.append(list(xy))

    def add_circle(self, path):
        with self.lock:self.circles.append(path)

    def clear_ink(self):
        with self.lock:
            self.ink.clear()
            self.circles.clear()

    def toggle_virtual_wafer(self):
        with self.lock:
            self.virtual_wafer_present=not self.virtual_wafer_present
            self.ink.clear()
            self.circles.clear()
            return self.virtual_wafer_present

    def close(self):
        self.stop_event.set()
        if self.thread and self.thread.is_alive():self.thread.join(timeout=1.5)
        if self.thread and self.thread.is_alive():raise RuntimeError('카메라 종료 대기 중입니다. 장치를 중복으로 열지 않습니다.')
        with self.lock:self.frame=None;self.timestamp=0.
        self.source='none'
