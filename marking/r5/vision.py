from __future__ import annotations
from dataclasses import dataclass
from itertools import combinations
import math
import time
import numpy as np
import cv2
from .geometry import FIDS, DIES, pose_from_fids, transform, die_polygon


@dataclass
class Detection:
    pose: np.ndarray
    fiducials: np.ndarray
    score: float


def _bright_regions(gray):
    """Locate bright wafer/paper regions before thresholding their dark marks."""
    h,w=gray.shape
    scale=min(1.,800/max(h,w))
    small=cv2.resize(gray,None,fx=scale,fy=scale,interpolation=cv2.INTER_AREA) if scale<1 else gray
    _,mask=cv2.threshold(cv2.GaussianBlur(small,(3,3),0),0,255,cv2.THRESH_BINARY+cv2.THRESH_OTSU)
    mask=cv2.morphologyEx(mask,cv2.MORPH_CLOSE,np.ones((3,3),np.uint8))
    contours,_=cv2.findContours(mask,cv2.RETR_EXTERNAL,cv2.CHAIN_APPROX_SIMPLE)
    regions=[]
    for contour in contours:
        x,y,rw,rh=cv2.boundingRect(contour);area=cv2.contourArea(contour)
        if min(rw,rh)<24 or area<small.size*.0008 or not .55<rw/rh<1.8:continue
        if area/(rw*rh)<.45:continue
        pad=max(3,round(max(rw,rh)*.04))
        x0=max(0,int((x-pad)/scale));y0=max(0,int((y-pad)/scale))
        x1=min(w,int((x+rw+pad)/scale)+1);y1=min(h,int((y+rh+pad)/scale)+1)
        regions.append((area,(x0,y0,x1,y1)))
    return [r for _,r in sorted(regions,reverse=True)[:12]]


def _fid_candidates(gray, adaptive=False):
    blur=cv2.GaussianBlur(gray,(3,3),0)
    if adaptive:
        block=min(51,min(gray.shape)//2*2-1)
        if block<7:return []
        binary=cv2.adaptiveThreshold(blur,255,cv2.ADAPTIVE_THRESH_GAUSSIAN_C,cv2.THRESH_BINARY_INV,block,9)
    else:
        _,binary=cv2.threshold(blur,0,255,cv2.THRESH_BINARY_INV+cv2.THRESH_OTSU)
    contours,hierarchy=cv2.findContours(binary,cv2.RETR_TREE,cv2.CHAIN_APPROX_SIMPLE)
    if hierarchy is None:return []
    rings=[];circles=[];h=hierarchy[0]
    for i,c in enumerate(contours):
        area=cv2.contourArea(c);perimeter=cv2.arcLength(c,True)
        if not 8<area<gray.size*.04 or perimeter==0:continue
        x,y,w,hh=cv2.boundingRect(c)
        circularity=4*math.pi*area/perimeter**2
        if not .60<w/hh<1.67 or circularity<.60:continue
        # A paper outline may enclose ALL real marks. Only reject a mark's own
        # hole (small immediate parent), not every nested contour as v0.4.1 did.
        parent=h[i][3]
        if parent!=-1 and cv2.contourArea(contours[parent])<area*8:continue
        m=cv2.moments(c)
        if not m['m00']:continue
        item=(np.array([m['m10']/m['m00'],m['m01']/m['m00']]),area)
        child=h[i][2]
        hole=0 if child==-1 else cv2.contourArea(contours[child])/area
        if .12<hole<.80:rings.append(item)
        elif child==-1 or hole<.08:circles.append(item)
    candidates=[]
    for r,ra in rings:
        nearby=[(c,a) for c,a in circles if .40<a/ra<2.3]
        for (pt,pa),(q,qa) in combinations(nearby,2):
            v,u=pt-r,q-r;l1,l2=np.linalg.norm(v),np.linalg.norm(u)
            if min(l1,l2)<25 or abs(l1-l2)/max(l1,l2)>.24:continue
            cosine=abs(float(np.dot(v,u)/(l1*l2)))
            if cosine>.24:continue
            # Fiducials have a small, consistent diameter relative to spacing.
            if not .025<math.sqrt(ra/math.pi)*2/min(l1,l2)<.19:continue
            if min(pa,qa)/max(pa,qa)<.55:continue
            cross=v[0]*u[1]-v[1]*u[0]
            tr,bl=(pt,q) if cross>0 else (q,pt)
            points=np.array([r,tr,bl]);pose=pose_from_fids(points)
            score=cosine+abs(l1-l2)/max(l1,l2)+.08*abs(pa-qa)/max(pa,qa)
            candidates.append(Detection(pose,points,score))
    return candidates


def detect(frame):
    """Rotation independent ring + two disks, with local background separation.

    Each frame is measured independently: an old pose is never returned after
    marks disappear. Distant, independently supported wafers remain ambiguous.
    """
    if frame is None or frame.ndim!=3:return None
    gray=cv2.cvtColor(frame,cv2.COLOR_BGR2GRAY);height,width=gray.shape
    regions=_bright_regions(gray)
    # Keep cropped reference pictures and less contrasted backgrounds supported.
    if not regions:regions=[(0,0,width,height)]
    candidates=[]
    for x0,y0,x1,y1 in regions:
        roi=gray[y0:y1,x0:x1]
        scale=2. if max(roi.shape)<500 else 1.
        local=cv2.resize(roi,None,fx=scale,fy=scale,interpolation=cv2.INTER_CUBIC) if scale>1 else roi
        found=_fid_candidates(local)
        if not found:found=_fid_candidates(local,adaptive=True)
        back=np.array([[1/scale,0,x0],[0,1/scale,y0],[0,0,1.]])
        for item in found:
            pose=back@item.pose;points=transform(back,item.fiducials)
            corners=transform(pose,[[-9.5,9.5],[9.5,9.5],[9.5,-9.5],[-9.5,-9.5]])
            if np.any(corners[:,0]<0) or np.any(corners[:,0]>=width) or np.any(corners[:,1]<0) or np.any(corners[:,1]>=height):continue
            candidates.append(Detection(pose,points,item.score))
    if not candidates:return None
    candidates.sort(key=lambda item:item.score)
    best=candidates[0];center=transform(best.pose,[[0,0]])[0]
    span=np.linalg.norm(best.fiducials[1]-best.fiducials[0])
    for other in candidates[1:]:
        other_center=transform(other.pose,[[0,0]])[0]
        other_span=np.linalg.norm(other.fiducials[1]-other.fiducials[0])
        # Alternate contour triples on the SAME wafer are not separate wafers.
        # Do not silently choose one when two spatially independent poses exist.
        if np.linalg.norm(other_center-center)>.55*max(span,other_span):return None
    return best


def pose_drift_mm(a,b):
    pixels_a=transform(a,FIDS);pixels_b=transform(b,FIDS)
    scale=max(.1,np.linalg.norm(a[:2,0]))
    return float(np.max(np.linalg.norm(pixels_a-pixels_b,axis=1))/scale)


def synthetic_frame(ink=(), angle=14, shift=(0,0)):
    image=np.full((800,1000,3),(233,239,236),np.uint8)
    center=np.array([500+shift[0],400+shift[1]],float);scale=17.
    theta=math.radians(angle)
    pose=np.array([[scale*math.cos(theta),scale*math.sin(theta),center[0]],
                   [scale*math.sin(theta),-scale*math.cos(theta),center[1]],[0,0,1.]])
    def p(xy):return tuple(np.rint(transform(pose,[xy])[0]).astype(int))
    cv2.circle(image,tuple(center.astype(int)),340,(248,249,243),-1,cv2.LINE_AA)
    cv2.fillConvexPoly(image,transform(pose,[[-12.5,12.5],[12.5,12.5],[12.5,-12.5],[-12.5,-12.5]]).astype(int),(255,255,252))
    for die,(x,y) in DIES.items():
        cv2.polylines(image,[transform(pose,die_polygon(die)).astype(int)],True,(196,204,201),1)
        # Educational sticker topology: upper trace steps down near the left,
        # middle trace stays straight, lower trace steps up near the right.
        # These are normal reference traces, not automatic defect detections.
        paths=[
            [(-3.1,2.65),(-1.6,2.65),(-1.6,1.75),(3.1,1.75)],
            [(-3.1,0),(3.1,0)],
            [(-3.1,-2.65),(1.6,-2.65),(1.6,-1.75),(3.1,-1.75)],
        ]
        wire_color=(35,41,38)
        for path in paths:
            points=np.array([p((x+dx,y+dy)) for dx,dy in path],dtype=np.int32)
            cv2.polylines(image,[points],False,wire_color,round(.57*scale),cv2.LINE_AA)
            # Square pads at both ends, matching the printed sticker shape.
            for dx,dy in (path[0],path[-1]):
                pad=[(x+dx+px,y+dy+py) for px,py in [(-.6,.55),(.6,.55),(.6,-.55),(-.6,-.55)]]
                cv2.fillConvexPoly(image,transform(pose,pad).round().astype(np.int32),wire_color,cv2.LINE_AA)
    for i,f in enumerate(FIDS):
        cv2.circle(image,p(f),11,(15,20,18),-1,cv2.LINE_AA)
        if i==0:cv2.circle(image,p(f),6,(255,255,252),-1,cv2.LINE_AA)
    for xy in ink:cv2.circle(image,p(xy),10,(15,20,18),-1,cv2.LINE_AA)
    return image,pose


def rectify(frame,pose):
    # px/mm = 20, pattern +Y points upward.
    canonical=np.array([[20,0,300],[0,-20,300],[0,0,1.]])
    h=canonical@np.linalg.inv(pose)
    return cv2.warpPerspective(frame,h,(600,600))


def verify_marks(before,before_pose,after,after_pose,targets,tolerance=1.):
    a=rectify(before,before_pose);b=rectify(after,after_pose)
    ga=cv2.cvtColor(a,cv2.COLOR_BGR2GRAY);gb=cv2.cvtColor(b,cv2.COLOR_BGR2GRAY)
    diff=(ga.astype(np.int16)-gb.astype(np.int16)>32).astype(np.uint8)*255
    # Ignore outside the requested dies; no arbitrary forced 'success'.
    results=[]
    for t in targets:
        x,y=t['sticker_mm'];cx,cy=300+20*x,300-20*y
        mask=np.zeros(diff.shape,np.uint8);cv2.circle(mask,(round(cx),round(cy)),round(20*2),255,-1)
        delta=cv2.bitwise_and(diff,mask)
        n,labels,stats,centroids=cv2.connectedComponentsWithStats(delta)
        candidates=[]
        for i in range(1,n):
            area=int(stats[i,cv2.CC_STAT_AREA])
            if not 12 <= area <= 2000:continue
            px,py=centroids[i];xy=np.array([(px-300)/20,(300-py)/20]);err=float(np.linalg.norm(xy-t['sticker_mm']))
            if np.max(np.abs(xy-DIES[t['die']]))>4.25:continue
            candidates.append((err,area,xy))
        # Separate nearby components are combined only inside the same local ROI.
        if candidates:
            weights=np.array([c[1] for c in candidates]);xy=np.average([c[2] for c in candidates],axis=0,weights=weights)
            err=float(np.linalg.norm(xy-t['sticker_mm']));ok=err<=tolerance
            results.append({'die':t['die'],'verified':ok,'error_mm':err,'observed_sticker_mm':xy.tolist(),'reason':'NEW_INK_FOUND' if ok else 'OFFSET_EXCEEDED'})
        else:results.append({'die':t['die'],'verified':False,'error_mm':None,'reason':'NO_DISTINGUISHABLE_NEW_INK'})
    return results
