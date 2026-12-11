"""Match all four saved corners after bounded in-plane pallet rotation."""
import math
from types import SimpleNamespace

import cv2
import numpy as np

_last_angle = {}
_search_cursor = {}


def rotated_corners(pallet, frame, limit=30, margin=160, max_angles=None):
    anchors = pallet.anchors
    if anchors is None or len(anchors.patches) != 4:
        return None
    before = np.float64([[x+(t.shape[1]-1)/2, y+(t.shape[0]-1)/2]
                         for x,y,t,_ in anchors.patches])
    center = tuple(before.mean(axis=0))
    scale = .5
    gray = cv2.resize(cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY), None, fx=scale, fy=scale, interpolation=cv2.INTER_AREA)
    candidates = list(dict.fromkeys([_last_angle.get(id(pallet), 0), 0,
                                     *[a for n in range(2, limit+1, 2) for a in (n,-n)]]))
    if max_angles is not None:
        cursor = _search_cursor.get(id(pallet), 0) % len(candidates)
        candidates = (candidates+ candidates)[cursor:cursor+max_angles]
        _search_cursor[id(pallet)] = cursor+max_angles
    for angle in candidates:
        unwind = cv2.getRotationMatrix2D(tuple((np.asarray(center)+.5)*scale-.5), angle, 1)
        aligned = gray if angle == 0 else cv2.warpAffine(gray, unwind, (gray.shape[1],gray.shape[0]))
        restore = cv2.invertAffineTransform(unwind)
        after = []
        for x,y,template,mask in anchors.patches:
            full_h,full_w = template.shape
            template = cv2.resize(template,None,fx=scale,fy=scale,interpolation=cv2.INTER_AREA)
            mask = cv2.resize(mask,(template.shape[1],template.shape[0]),interpolation=cv2.INTER_NEAREST)
            h,w = template.shape
            x0,y0 = max(0,int((x-margin)*scale)),max(0,int((y-margin)*scale))
            x1,y1 = min(gray.shape[1],int((x+full_w+margin)*scale)),min(gray.shape[0],int((y+full_h+margin)*scale))
            search = aligned[y0:y1,x0:x1]
            if search.shape[0] < h+2 or search.shape[1] < w+2:
                break
            scores = cv2.matchTemplate(search,template,cv2.TM_CCOEFF_NORMED,mask=mask)
            scores[~np.isfinite(scores)] = -1
            _,score,_,(dx,dy) = cv2.minMaxLoc(scores)
            if score < .65 or not (0 < dx < scores.shape[1]-1 and 0 < dy < scores.shape[0]-1):
                break
            matched = np.array([x0+dx+(w-1)/2,y0+dy+(h-1)/2,1.])
            after.append(((restore @ matched)+.5)/scale-.5)
        if len(after) != 4:
            continue
        affine, inliers = cv2.estimateAffinePartial2D(before,np.float64(after),method=cv2.RANSAC,ransacReprojThreshold=2.0)
        matched_corners = 4
        if affine is not None and inliers is not None and int(inliers.sum()) >= 3:
            matrix = np.vstack((affine,[0.,0.,1.]))
            matched_corners = int(inliers.sum())
        else:
            matrix = cv2.getPerspectiveTransform(before.astype(np.float32),np.float32(after))
        if not np.isfinite(matrix).all() or abs(np.linalg.det(matrix)) < 1e-8:
            continue
        def points(values):
            return cv2.perspectiveTransform(np.asarray(values,dtype=np.float64).reshape(-1,1,2),matrix).reshape(-1,2)
        valid = True
        for point in np.vstack((before,before.mean(axis=0))):
            mapped = points([point,point+[1,0],point+[0,1]])
            jacobian = np.column_stack((mapped[1]-mapped[0],mapped[2]-mapped[0]))
            scales = np.linalg.svd(jacobian,compute_uv=False)
            rotation = math.degrees(math.atan2(jacobian[1,0],jacobian[0,0]))
            if np.linalg.det(jacobian) <= 0 or min(scales) < .94 or max(scales) > 1.06 or abs(rotation) > limit:
                valid = False
                break
        hull = cv2.convexHull(before.astype(np.float32)).reshape(-1,2)
        quad = points(hull).astype(np.float32)
        if not valid or not cv2.isContourConvex(quad) or cv2.contourArea(quad) < 900:
            continue
        _last_angle[id(pallet)] = angle
        mapped = points([before.mean(axis=0),before.mean(axis=0)+[1,0]])
        rotation = math.degrees(math.atan2(*(mapped[1]-mapped[0])[::-1]))
        return SimpleNamespace(matrix=matrix,corners=matched_corners,angle=rotation,points=points)
    return None
