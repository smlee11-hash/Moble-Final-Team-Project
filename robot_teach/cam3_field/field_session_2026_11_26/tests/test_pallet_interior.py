import sys
from pathlib import Path
from types import SimpleNamespace
import cv2
import numpy as np
import pytest
sys.path.insert(0,str(Path(__file__).resolve().parents[1]/'runtime'))
from cam3_view.pallet_interior import InteriorSearch, interior_corners


def scene():
    rng=np.random.default_rng(24)
    gray=rng.integers(110,140,(640,700),dtype=np.uint8)
    patches=[]
    for i,(x,y) in enumerate(((150,130),(470,130),(470,450),(150,450))):
        tile=np.full((73,73),210,np.uint8)
        # Distinct inward corner features; outside background will be replaced.
        ix=36 if i in (0,3) else 0;iy=36 if i in (0,1) else 0
        tile[iy:iy+37,ix:ix+37]=cv2.GaussianBlur(rng.integers(25,245,(37,37),dtype=np.uint8),(3,3),.7)
        gray[y:y+73,x:x+73]=tile
        patches.append((x,y,tile.copy(),np.ones((73,73),np.uint8)))
        changed = np.full_like(tile, 85)
        changed[iy:iy+37,ix:ix+37] = tile[iy:iy+37,ix:ix+37]
        gray[y:y+73,x:x+73] = changed
    return SimpleNamespace(anchors=SimpleNamespace(patches=patches)),cv2.cvtColor(gray,cv2.COLOR_GRAY2BGR)


@pytest.mark.parametrize('angle',[0,14,-28])
def test_fresh_corners_register_rotation_and_ignore_outside_background(angle):
    pallet,frame=scene()
    transform=cv2.getRotationMatrix2D((346,326),angle,1);transform[:,2]+=[-35,8]
    moved=cv2.warpAffine(frame,transform,(700,640))
    search=InteriorSearch();motion=None
    for _ in range(33):
        motion=search.observe(pallet,moved)
        if motion is not None:break
    assert motion is not None
    points=np.float64([[220,210],[470,210],[220,450],[470,450]])
    expected=points@transform[:,:2].T+transform[:,2]
    assert np.max(np.linalg.norm(motion.points(points)-expected,axis=1))<1.6
    # A previous success is a search hint only, never fresh evidence.
    assert search.observe(pallet,np.zeros_like(frame)) is None


@pytest.mark.parametrize('scale,angle',[(1.08,0),(1,34)])
def test_outside_existing_scale_or_rotation_limit_is_rejected(scale,angle):
    pallet,frame=scene();M=cv2.getRotationMatrix2D((346,326),angle,scale)
    assert interior_corners(pallet,cv2.warpAffine(frame,M,(700,640)),angle) is None


def test_missing_corner_cannot_be_filled_from_other_three_or_cached_pose():
    pallet,frame=scene();assert interior_corners(pallet,frame) is not None
    frame[125:210,145:230]=0
    assert interior_corners(pallet,frame) is None

