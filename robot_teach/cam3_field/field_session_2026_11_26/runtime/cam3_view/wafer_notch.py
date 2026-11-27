"""Conservative notch measurement in camera coordinates; contains no robot commands."""
from dataclasses import dataclass
import math

import cv2
import numpy as np


def angle_delta(target, observed):
    return (float(target)-float(observed)+180.)%360.-180.


@dataclass(frozen=True)
class Notch:
    center: tuple
    point: tuple
    angle_deg: float
    confidence: float
    votes: int


def measure(frame, roi, target_center=None):
    """Return a repeated narrow edge indentation, never the printed wafer label.

    Angles use image X right and image Y down, so screen up is -90 degrees.
    Multiple thresholds must agree. Ambiguous/no-notch silhouettes return None.
    """
    x,y,w,h=map(int,roi)
    x0,y0=max(0,x-24),max(0,y-24)
    x1,y1=min(frame.shape[1],x+w+24),min(frame.shape[0],y+h+24)
    patch=frame[y0:y1,x0:x1]
    if patch.size==0:return None
    gray=cv2.GaussianBlur(cv2.cvtColor(patch,cv2.COLOR_BGR2GRAY),(3,3),0)
    candidates=[]
    for threshold in (115,130,145,160,175,190):
        _,mask=cv2.threshold(gray,threshold,255,cv2.THRESH_BINARY)
        contours,_=cv2.findContours(mask,cv2.RETR_EXTERNAL,cv2.CHAIN_APPROX_NONE)
        for contour in contours:
            area=cv2.contourArea(contour)
            if not .04*w*h<area<.7*w*h:continue
            bx,by,bw,bh=cv2.boundingRect(contour)
            if min(bx,by)<2 or bx+bw>=patch.shape[1]-2 or by+bh>=patch.shape[0]-2:continue
            if min(bw,bh)/max(bw,bh)<.7:continue
            contour=cv2.approxPolyDP(contour,.6,True)
            hull=cv2.convexHull(contour)
            if len(hull)<5:continue
            (cx,cy),(a,b),_=cv2.fitEllipse(hull)
            if not (x<=cx+x0<=x+w and y<=cy+y0<=y+h):continue
            if target_center is not None and math.hypot(cx+x0-target_center[0],cy+y0-target_center[1])>.3*max(w,h):continue
            radius=(a+b)/4
            try:defects=cv2.convexityDefects(contour,cv2.convexHull(contour,returnPoints=False))
            except cv2.error:continue
            if defects is None:continue
            for start,end,far,depth in np.asarray(defects).reshape(-1,4):
                depth=float(depth)/256
                chord=float(np.linalg.norm(contour[start,0]-contour[end,0]))
                if not max(2.,.025*radius)<=depth<=.18*radius:continue
                if not 2<=chord<=.35*radius:continue
                px,py=map(float,contour[far,0])
                if math.hypot(px-cx,py-cy)<.7*radius:continue
                angle=math.degrees(math.atan2(py-cy,px-cx))
                candidates.append((threshold,angle,(cx+x0,cy+y0),(px+x0,py+y0),depth/radius))
    clusters=[]
    for candidate in candidates:
        group=[row for row in candidates if abs(angle_delta(row[1],candidate[1]))<=6 and math.dist(row[2],candidate[2])<8]
        # At most one vote from each threshold.
        unique={row[0]:row for row in sorted(group,key=lambda row:row[4])}
        rows=list(unique.values())
        if len(rows)>=2:clusters.append(rows)
    if not clusters:return None
    best=max(clusters,key=lambda rows:(len(rows),sum(r[4] for r in rows)))
    angle=math.degrees(math.atan2(sum(math.sin(math.radians(r[1])) for r in best),sum(math.cos(math.radians(r[1])) for r in best)))
    competing=[rows for rows in clusters if abs(angle_delta(rows[0][1],angle))>12]
    if competing and max(map(len,competing))>=len(best)-1:return None
    center=tuple(np.median([r[2] for r in best],axis=0))
    point=tuple(np.median([r[3] for r in best],axis=0))
    return Notch(center,point,angle,min(1.,len(best)/4),len(best))
