"""Three independent corner consensus and honest last-observed rendering."""
from types import SimpleNamespace
import math
import cv2
import numpy as np
import pytest
from test_r1_field_session import station
import r4_auto_cycle_pallet as core
from cam3_view import pallet_tracking as tracking
from r4_pallets_ab import paint


def match(monkeypatch,shifts,scores=(.9,.76,.74,.79)):
    centers=np.float64([[282,136],[664,145],[659,519],[274,518]])
    patches=[(int(x)-36,int(y)-36,np.zeros((73,73),np.uint8),np.ones((73,73),np.uint8)) for x,y in centers]
    pallet=SimpleNamespace(anchors=SimpleNamespace(patches=patches),centers=centers)
    answers=iter(zip(shifts,scores))
    def find(*args,**kw):
        (dx,dy),score=next(answers);out=np.full((97,97),-.9,np.float32);out[48+dy,48+dx]=score;return out
    monkeypatch.setattr(cv2,'matchTemplate',find)
    return core.track_relative_pallet(tracking,pallet,np.zeros((1080,1920,3),np.uint8)),centers


def test_joint_three_corner_fit_rejects_recorded_fourth_outlier(monkeypatch):
    motion,centers=match(monkeypatch,[(-34,-15),(-34,-37),(-15,-35),(2,-15)])
    assert motion is not None and motion.corners==3
    assert motion.angle==pytest.approx(-3.021793,abs=.001)
    actual=motion.points(centers)
    target=centers+np.float64([(-34,-15),(-34,-37),(-15,-35),(2,-15)])
    assert np.max(np.linalg.norm(actual[:3]-target[:3],axis=1))<=1.6
    assert np.linalg.norm(actual[3]-target[3])>10


def test_four_agreeing_corners_keep_normal_path(monkeypatch):
    motion,_=match(monkeypatch,[(4,-8)]*4)
    assert motion is not None and motion.corners==4 and abs(motion.angle)<.01


def test_two_confident_corners_never_certify_motion(monkeypatch):
    motion,_=match(monkeypatch,[(4,-8)]*4,scores=(.9,.9,.4,.4))
    assert motion is None


def test_existing_scale_limit_is_not_relaxed(monkeypatch):
    motion,_=match(monkeypatch,[(0,0),(16,0),(16,16),(0,16)])
    assert motion is None


def test_lost_motion_draws_last_pose_in_gray_and_does_not_feed_it_to_control(station,monkeypatch):
    session,_=station;records=session.records
    for r in records.values():
        r.scene.pallet_motion=SimpleNamespace(points=lambda p:np.asarray(p)+(20,10),angle=0)
        r.scene.pallet_offsets=[[0,0]]*4;r.scene.diagnostic='tracked'
    captured=[];labels=[]
    orig_poly,orig_text=cv2.polylines,cv2.putText
    def draw(frame,points,closed,color,*args,**kw):
        captured.append((points[0].copy(),color));return orig_poly(frame,points,closed,color,*args,**kw)
    def text(frame,label,*args,**kw):labels.append(label);return orig_text(frame,label,*args,**kw)
    monkeypatch.setattr(cv2,'polylines',draw);monkeypatch.setattr(cv2,'putText',text)
    frame=np.zeros((1080,1920,3),np.uint8)
    paint(cv2,frame,records,'A','idle','R1');previous=[p for p,c in captured];captured.clear();labels.clear()
    for r in records.values():r.scene.pallet_motion=None;r.scene.pallet_visible=False
    paint(cv2,frame,records,'A','idle','R1')
    assert all(np.array_equal(old,new) for old,(new,color) in zip(previous,captured))
    assert all(color==(150,150,150) for _,color in captured)
    assert any('LAST' in label for label in labels) and any('TRACKING HOLD' in label for label in labels)
    assert all(r.scene.pallet_motion is None for r in records.values())
