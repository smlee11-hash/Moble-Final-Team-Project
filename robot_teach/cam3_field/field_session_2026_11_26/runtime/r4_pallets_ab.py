"""Independent A/B pallet setup and supervised sequential loading."""
import argparse
import copy
import json
import math
from pathlib import Path
import queue
import re
import sys
import time
import threading
from types import SimpleNamespace

import r4_auto_cycle_pallet as core

MODE_BUTTONS = (("A", "A ONLY", (8, 6, 112, 32)), ("B", "B ONLY", (126, 6, 112, 32)), ("AB", "A -> B", (244, 6, 112, 32)))


def read_json(path, default=None):
    path = Path(path)
    return json.loads(path.read_text(encoding="utf-8")) if path.is_file() else default


def atomic_json(path, value):
    path = Path(path)
    temporary = path.with_suffix(path.suffix + ".tmp")
    temporary.write_text(json.dumps(value, indent=2) + "\n", encoding="utf-8")
    temporary.replace(path)


def named_text(text, name):
    if name == "A":
        return text
    text = re.sub(r"\bA([1-4])\b", lambda match: name + match.group(1), text)
    return (text.replace("pallet A", "pallet " + name).replace("PALLET A", "PALLET " + name)
            .replace("empty A pocket", "empty " + name + " pocket")
            .replace("A screen slot", name + " screen slot"))


class PalletField(core.Field):
    def __init__(self, data, name):
        self.pallet_name = name
        if data.get("palletName", "A") != name:
            raise ValueError("Profile belongs to a different pallet.")
        super().__init__(data)

    def corrected_place(self, slot, offset):
        try:
            return super().corrected_place(slot, offset)
        except ValueError as exc:
            raise ValueError(named_text(str(exc), self.pallet_name)) from None


class PalletCycle(core.Cycle):
    @property
    def message(self):
        return self._message

    @message.setter
    def message(self, value):
        self._message = named_text(value, getattr(self.field, "pallet_name", "A"))

    def next(self, ready):
        if self.ordered and self.state == "DONE" and ready:
            self.arm(True)
            print("NEXT accepted: waiting for wafer for %s%s." %
                  (self.field.pallet_name, core.SLOTS[self.next_index]), flush=True)
        else:
            print("NEXT ignored: wait for completed placement and CENTER.", flush=True)


def occupied_prefix(states):
    states = tuple(states)
    if len(states) != 4 or any(state == core.UNKNOWN for state in states):
        raise ValueError("Four stable slot states are required.")
    prefix = 0
    while prefix < 4 and states[prefix] == core.OCCUPIED:
        prefix += 1
    if states[prefix:] != (core.EMPTY,) * (4 - prefix):
        raise ValueError("Occupied slots must form a leading contiguous sequence.")
    return prefix


def _track_pallet_plane(api, pallet, frame):
    """Retain affine tracking, with a bounded four-corner planar fallback."""
    motion=core.track_relative_pallet(api,pallet,frame)
    if motion is not None:
        return motion
    import cv2
    import numpy as np
    if pallet.anchors is None or len(pallet.anchors.patches)!=4:
        return None
    gray=cv2.cvtColor(frame,cv2.COLOR_BGR2GRAY)
    before=[];after=[]
    for x,y,template,mask in pallet.anchors.patches:
        h,w=template.shape;radius=48
        if min(x-radius,y-radius)<0 or x+w+radius>gray.shape[1] or y+h+radius>gray.shape[0]:
            return None
        scores=cv2.matchTemplate(gray[y-radius:y+h+radius,x-radius:x+w+radius],template,cv2.TM_CCOEFF_NORMED,mask=mask)
        scores[~np.isfinite(scores)]=-1
        _,score,_,point=cv2.minMaxLoc(scores)
        if score<.65 or not (0<point[0]<2*radius and 0<point[1]<2*radius):
            return None
        center=[x+(w-1)/2,y+(h-1)/2]
        before.append(center);after.append([center[0]+point[0]-radius,center[1]+point[1]-radius])
    before=np.float64(before);after=np.float64(after)
    matrix=cv2.getPerspectiveTransform(before.astype(np.float32),after.astype(np.float32))
    if not np.isfinite(matrix).all() or abs(np.linalg.det(matrix))<1e-8:
        return None
    def points(values):
        return cv2.perspectiveTransform(np.asarray(values,dtype=np.float64).reshape(-1,1,2),matrix).reshape(-1,2)
    samples=np.vstack((before,before.mean(axis=0)))
    for point in samples:
        current=points([point,point+[1,0],point+[0,1]])
        jacobian=np.column_stack((current[1]-current[0],current[2]-current[0]))
        scales=np.linalg.svd(jacobian,compute_uv=False)
        angle=math.degrees(math.atan2(jacobian[1,0],jacobian[0,0]))
        if np.linalg.det(jacobian)<=0 or min(scales)<.94 or max(scales)>1.06 or abs(angle)>30:
            return None
    reference_quad = pallet.quad if pallet.quad is not None else cv2.convexHull(before.astype(np.float32)).reshape(-1,2)
    quad=points(reference_quad).astype(np.float32)
    if not cv2.isContourConvex(quad) or cv2.contourArea(quad)<900:
        return None
    center=before.mean(axis=0);mapped=points([center,center+[1,0]])
    angle=math.degrees(math.atan2(*(mapped[1]-mapped[0])[::-1]))
    return SimpleNamespace(matrix=matrix,corners=4,angle=angle,points=points)


def track_pallet_plane(api, pallet, frame):
    from cam3_view.pallet_interior import InteriorSearch
    search = getattr(pallet, "_interior_search", None)
    if search is None:
        search = pallet._interior_search = InteriorSearch()
    motion = search.observe(pallet, frame)
    if motion is not None:
        return motion
    motion = _track_pallet_plane(api, pallet, frame)
    if motion is not None:
        return motion
    # Wide legacy recovery is spread across frames too, so an absent pallet
    # cannot starve the other pallet or the three-fresh-frame settling check.
    from cam3_view.pallet_relocation import rotated_corners
    return rotated_corners(pallet, frame, limit=30, max_angles=1)


class PalletRecord:
    def __init__(self, name, spec, folder, cv2, args, frame):
        self.name, self.spec = name, spec
        self.profile_path = folder / spec["profile"]
        self.checks_path = folder / spec["checks"]
        self.references_path = folder / spec["references"]
        data = read_json(self.profile_path)
        self.field = PalletField(data, name) if data is not None else None
        self.checks = read_json(self.checks_path, {})
        self.vision = core.CamVision(cv2, track_shift=True, fixed_pick=True)
        self.vision.relative_tracking = True
        self.vision.relative_tracker = track_pallet_plane
        self.vision.set_brightness(args.brightness)
        if self.references_path.is_file():
            import numpy as np
            with np.load(self.references_path, allow_pickle=False) as archive:
                metadata = json.loads(str(archive["metadata"].item()))
            if metadata.get("palletName", "A") != name:
                raise ValueError("%s camera reference belongs to another pallet." % name)
            core.load_camera_references(self.references_path, self.vision, frame, args.camera, args.backend)
        self.mapping = None
        if self.field is not None:
            if self.field.frame != frame:
                raise ValueError("Pallet profiles must use the same frame size.")
            if self.field.pallet_correction is not None:
                self.mapping = core.RelativePalletMapping(self.field.pallet_correction["plane"])
        self.scene = None
        self.offset_baseline = None
        self.alignment_config = read_json(folder / 'r4_wafer_alignment.json', {})
        self.notch_history = []
        self.camera_axes = None
        if self.alignment_config.get('enabled') and self.field is not None:
            import numpy as np
            rows=np.float32(self.field.data['palletCorrection']['plane']['referencePoints'])
            H=cv2.getPerspectiveTransform(rows[:,:2].copy(),rows[:,2:].copy())
            c=rows[:,:2].mean(axis=0).astype(np.float64)
            mapped=cv2.perspectiveTransform(np.float64([c,c+[1,0],c+[0,1]]).reshape(-1,1,2),H).reshape(-1,2)
            u,_,vt=np.linalg.svd(np.column_stack((mapped[1]-mapped[0],mapped[2]-mapped[0])))
            self.camera_axes=(u@vt).tolist()

    def observe(self, frame, now):
        self.scene = self.vision.observe(frame, now)
        self.scene.wafer_alignment_enabled = bool(self.alignment_config.get('enabled'))
        self.scene.wafer_alignment = None
        if self.scene.wafer_alignment_enabled:
            from cam3_view.wafer_notch import measure, angle_delta
            roi=self.vision.regions.get('PICK')
            notch=measure(frame,roi) if roi is not None and self.scene.pick_center is not None else None
            if notch is None:
                self.notch_history.clear()
            else:
                self.notch_history.append((now,notch.angle_deg))
                self.notch_history=self.notch_history[-3:]
                if (len(self.notch_history)==3 and now-self.notch_history[0][0]<1
                    and max(abs(angle_delta(a,notch.angle_deg)) for _,a in self.notch_history)<=3):
                    self.scene.wafer_alignment={'notchAngleDeg':notch.angle_deg,'cameraAxes':self.camera_axes}

        self.scene.pallet_offsets = None
        pallet = self.vision.bench.pallets.get("A")
        if self.mapping is not None and pallet is not None and self.scene.pallet_motion is not None:
            base = self.vision.pallet_tracking.reference_centers(pallet)
            try:
                self.scene.pallet_offsets = self.mapping.offsets(
                    base, self.scene.pallet_motion.points(base),
                    (frame.shape[1], frame.shape[0])).tolist()
                if self.offset_baseline is not None:
                    import numpy as np
                    self.scene.pallet_offsets = (np.asarray(self.scene.pallet_offsets)
                                                 - self.offset_baseline).tolist()
            except ValueError as exc:
                self.scene.diagnostic += " | " + str(exc)
        if self.field is not None and self.field.pallet_correction is not None and self.scene.pallet_offsets is None:
            self.scene.pallet_visible = False
        return self.scene

    def save(self, args, frame_size):
        # The four-slot vision engine internally uses A as its local key.
        # The on-disk identity prevents an A/B reference-file mix-up.
        pending = self.references_path.with_name(self.references_path.name + '.pending.npz')
        core.save_camera_references(pending, self.vision, frame_size, args.camera, args.backend)
        import numpy as np
        with np.load(pending, allow_pickle=False) as archive:
            values = {key: archive[key].copy() for key in archive.files}
        metadata = json.loads(str(values["metadata"].item()))
        metadata["palletName"] = self.name
        values["metadata"] = np.array(json.dumps(metadata))
        temporary = self.references_path.with_suffix(".tmp")
        with temporary.open("wb") as output:
            np.savez_compressed(output, **values)
        temporary.replace(self.references_path)
        pending.unlink(missing_ok=True)

    def readiness(self):
        missing, pickup = self.vision.missing_references()
        if missing or pickup:
            return "refs missing: " + ",".join(missing + pickup)
        if self.field is None:
            return "teach B1 PLACE/ABOVE, then build B profile"
        if not self.field.certified(self.checks):
            return "route verification required"
        return "READY"


class CameraHeartbeatRelay:
    """Keep serial commands alive only while new camera frames arrive."""
    def __init__(self, targets):
        self.targets=targets;self.last_frame=0.;self.done=threading.Event()
        self.thread=threading.Thread(target=self.run,daemon=True);self.thread.start()
    def frame_received(self):
        self.last_frame=time.monotonic()
    def run(self):
        while not self.done.wait(.25):
            if time.monotonic()-self.last_frame>1.:continue
            for link in self.targets():
                if link is not None:
                    try:link.send({'action':'heartbeat'})
                    except (OSError,ValueError):pass
    def close(self):
        self.done.set();self.thread.join(timeout=1)


class ABSession:
    def __init__(self, records, order, args, link_factory=core.Link):
        self.records, self.order, self.args = records, tuple(order), args
        self.link_factory = link_factory
        self.link = self.cycle = self.active = None
        self.completed = set()
        self.auto_next_pallet = False
        self.message = "G: prepare | N: next wafer | TAB: select A/B setup"
        self.last_heartbeat = 0.0

    def close(self):
        if self.link is not None:
            self.link.close()
        self.link = self.cycle = self.active = None

    def select_mode(self, mode):
        if mode not in ("A", "B", "AB"):
            raise ValueError("Choose A, B, or AB.")
        if self.cycle is not None and self.cycle.state not in ("IDLE", "DONE", "FULL"):
            self.message = "Mode locked: finish placement and return to CENTER first."
            return False
        self.close()
        self.order = tuple(mode)
        self.args.pallets = mode
        self.completed.clear()
        self.auto_next_pallet = False
        self.last_heartbeat = 0.0
        self.message = "MODE %s selected. N: start / next wafer" % ("A -> B" if mode == "AB" else mode)
        print(self.message, flush=True)
        return True

    def start_next(self, resume_wait=False):
        if not self.args.live:
            self.message = "Preview only. Use --live after route verification."
            return
        if self.cycle is not None:
            if self.cycle.state == "DONE":
                if not resume_wait:
                    self.cycle.next(self.records[self.active].vision.ready())
                return
            if self.cycle.state not in ("FULL", "IDLE"):
                self.message = "Wait for placement and verified CENTER."
                return
            self.close()
        for name in self.order:
            if name in self.completed:
                continue
            record = self.records[name]
            if record.scene is None or not record.scene.pallet_visible:
                self.message = name + ": waiting for a stable visible pallet"
                return
            try:
                prefix = occupied_prefix(record.scene.slot_states)
            except ValueError as exc:
                self.message = name + ": " + str(exc)
                return
            if prefix == 4:
                self.completed.add(name)
                continue
            reason = record.readiness()
            if reason != "READY":
                message = name + ": " + reason
                if self.message != message:print(message,flush=True)
                self.message = message
                return
            link_args = SimpleNamespace(**vars(self.args))
            link_args.sequence, link_args.resume_index = True, prefix
            self.link = self.link_factory(link_args, record.field.data, record.checks)
            self.link.wait("READY", 12)
            self.link.send({"action": "heartbeat"})
            self.last_heartbeat = time.monotonic()
            self.active = name
            self.cycle = PalletCycle(record.field, self.link, ordered=True,
                notify=lambda name=name: print("PALLET %s FULL: four slots verified at CENTER." % name, flush=True))
            self.cycle.next_index = prefix
            if resume_wait and prefix:
                self.cycle.state = "DONE"
                self.cycle.message = "%s%s recovered at CENTER. N: continue with %s%s" % (name,prefix,name,prefix+1)
                self.message = self.cycle.message
            else:
                self.cycle.arm(record.vision.ready())
                self.message = "%s%s armed; waiting for wafer" % (name, prefix + 1)
            print(self.message, flush=True)
            return
        self.message = "PALLETS %s FULL - all requested slots verified" % "+".join(self.order)
        print(self.message, flush=True)

    def tick(self, now):
        if self.cycle is None:
            if self.auto_next_pallet:
                self.start_next()
                if self.cycle is not None or all(name in self.completed for name in self.order):
                    self.auto_next_pallet = False
            return
        event = None
        try:
            event = self.link.inbox.get_nowait()
            if event["event"] in ("AT_HOLD", "AT_PICK_ABOVE", "AT_CENTER"):
                for record in self.records.values():
                    record.vision.history.clear()
        except queue.Empty:
            pass
        self.cycle.tick(self.records[self.active].scene, event=event, now=now)
        self.message = self.cycle.message
        if self.cycle.state == "FULL":
            name = self.active
            self.completed.add(name)
            self.close()
            remaining = [name for name in self.order if name not in self.completed]
            self.auto_next_pallet = bool(remaining and self.order == ("A", "B"))
            self.message = ("PALLET %s FULL. Automatically preparing %s for next wafer" % (name, remaining[0])
                            if self.auto_next_pallet else "PALLETS %s FULL - all requested slots verified" % "+".join(self.order))
            print(self.message, flush=True)
        elif self.cycle.state != "FAULT" and now - self.last_heartbeat >= .5:
            try:
                self.link.send({"action": "heartbeat"})
                self.last_heartbeat = now
            except (OSError, ValueError):
                self.cycle.fault("Pi connection closed. Holding state retained.")
                self.message = self.cycle.message


def inherit_pickup(records):
    source = records["A"].vision
    for name, record in records.items():
        if name == "A":
            continue
        if "PICK" not in record.vision.regions and "PICK" in source.regions:
            record.vision.regions["PICK"] = copy.deepcopy(source.regions["PICK"])
        if "PICK" not in record.vision.references and "PICK" in source.references:
            record.vision.references["PICK"] = copy.deepcopy(source.references["PICK"])
        if getattr(record.vision, "focus", None) is None:
            record.vision.focus = getattr(source, "focus", None)


def reuse_occupied(source, target):
    original = source.vision.bench.pallets.get("A")
    pallet = target.vision.bench.pallets.get("A")
    if original is None or pallet is None:
        return
    api = target.vision.bench_api
    for existing, slot in zip(original.slots, pallet.slots):
        if existing.occupied is not None:
            try:
                feature = api.occupied_feature(slot.empty, existing.occupied)
            except ValueError:
                continue
            slot.occupied = existing.occupied.copy()
            slot.feature = feature
    target.vision.comparison_refs.clear()
    target.vision.history.clear()


def load_alignment_marks(folder, frame_size):
    """Read saved display targets; a local camera setup can supply its own."""
    path = folder / "cam3_alignment_marks.json"
    if not path.is_file():
        path = Path(__file__).with_name(path.name)
    data = read_json(path)
    if data is None:
        return ()
    if not isinstance(data, dict):
        raise ValueError("CAM3 alignment marks must be a JSON object.")
    points = data.get("points")
    if (data.get("frame") != list(frame_size) or not isinstance(points, list) or len(points) != 2
            or any(not isinstance(point, list) or len(point) != 2
                   or any(type(value) is not int or not 0 <= value < maximum
                          for value, maximum in zip(point, frame_size))
                   for point in points)):
        raise ValueError("CAM3 alignment marks must contain two points in the saved frame.")
    return points


def draw_alignment_marks(cv2, image, points, scale):
    for x, y in points:
        x, y = round(x * scale), round(y * scale)
        # Leave the center open so the physical hole stays visible.
        arms = (((x-13, y), (x-4, y)), ((x+4, y), (x+13, y)),
                ((x, y-13), (x, y-4)), ((x, y+4), (x, y+13)))
        for start, end in arms:
            cv2.line(image, start, end, (25, 25, 25), 4, cv2.LINE_AA)
            cv2.line(image, start, end, (0, 225, 255), 2, cv2.LINE_AA)


def paint(cv2, frame, records, selected, message, order="AB", alignment_marks=(), early_station_empty=False):
    import numpy as np
    shown = records["A"].vision.adjust(frame).copy()
    colors = {core.EMPTY: (50, 240, 50), core.OCCUPIED: (0, 180, 255), core.UNKNOWN: (150, 150, 150)}
    lines = [message, "SETUP %s | TAB select | A ROI | E empty | R reload" % selected,
             "1-4 occupied | G arm | N next | Q stop"]
    if order=='R1':
        lines=[message,'G arm | C CENTER + OPEN | R rearm R1 | Q stop',
               'O: early tray EMPTY '+('ON' if early_station_empty else 'OFF')+' | CENTER idle only']
    for name, record in records.items():
        vision, scene = record.vision, record.scene
        box = vision.regions.get("A")
        if box:
            x, y, w, h = box
            cv2.rectangle(shown, (x, y), (x+w, y+h), (255, 180, 0), 2)
            cv2.putText(shown, name, (x, y-8), cv2.FONT_HERSHEY_SIMPLEX, .8, (255, 180, 0), 2)
        pallet = vision.bench.pallets.get("A")
        if pallet and scene is not None:
            display_motion=scene.pallet_motion
            live=display_motion is not None
            if live:record.display_motion=display_motion
            else:display_motion=getattr(record,'display_motion',None)
            for i, (slot, state) in enumerate(zip(pallet.slots, scene.slot_states), 1):
                x, y, w, h = slot.box
                points = np.float64([[x,y],[x+w,y],[x+w,y+h],[x,y+h]])
                if display_motion is not None:
                    points = display_motion.points(points)
                if not live:state=core.UNKNOWN
                points = np.rint(points).astype(np.int32)
                cv2.polylines(shown, [points], True, colors[state], 2)
                label=name+str(i)+" "+state+('' if live else ' LAST' if display_motion is not None else ' REF')
                cv2.putText(shown, label, tuple(points[0]-(0, 6)), cv2.FONT_HERSHEY_SIMPLEX, .45, colors[state], 1)
        display_states=(scene.slot_states if scene.pallet_motion is not None else (core.UNKNOWN,)*4) if scene else ()
        states = " ".join("%s%s:%s" % (name, i, state) for i, state in enumerate(display_states, 1)) if scene else "no frames"
        readiness=record.readiness()
        if readiness=='READY' and scene is not None and scene.pallet_motion is None:readiness='TRACKING HOLD'
        lines.append(name+" "+readiness+" | "+states)
        if scene:
            lines.append(name+" VISION: "+scene.diagnostic)
            if scene.pallet_motion is not None and scene.pallet_offsets is not None:
                lines.append(name+" rotation %+.1fdeg | LIVE XY mm " % scene.pallet_motion.angle +
                    " ".join("%s:%+.1f,%+.1f" % (i,*offset) for i,offset in enumerate(scene.pallet_offsets,1)))
    if "PICK" in records["A"].vision.regions:
        x,y,w,h = records["A"].vision.regions["PICK"]
        cv2.rectangle(shown,(x,y),(x+w,y+h),(255,180,0),2)
    scale = min(960/shown.shape[1], 540/shown.shape[0])
    shown = cv2.resize(shown, None, fx=scale, fy=scale)
    draw_alignment_marks(cv2, shown, alignment_marks, scale)
    mode = "".join(order)
    if mode == "R1":
        cv2.rectangle(shown,(8,6),(420,38),(20,20,20),-1)
        cv2.putText(shown,"R1 | G: CHECK CENTER | Q: STOP",(16,28),cv2.FONT_HERSHEY_SIMPLEX,.48,(255,255,255),1,cv2.LINE_AA)
    else:
        for value,label,(x,y,w,h) in MODE_BUTTONS:
            color = (40,150,40) if value == mode else (35,35,35)
            cv2.rectangle(shown,(x,y),(x+w,y+h),color,-1)
            cv2.rectangle(shown,(x,y),(x+w,y+h),(210,210,210),1)
            cv2.putText(shown,label,(x+13,y+22),cv2.FONT_HERSHEY_SIMPLEX,.48,(255,255,255),1,cv2.LINE_AA)
        cv2.rectangle(shown,(365,6),(665,38),(20,20,20),-1)
        cv2.putText(shown,"MODE " + ("A -> B" if mode == "AB" else mode) + " | N: START / NEXT",(373,28),cv2.FONT_HERSHEY_SIMPLEX,.45,(255,255,255),1,cv2.LINE_AA)
    rendered=[]
    for line in lines:
        words = line.split(); rows = []; row = ""
        for word in words:
            candidate = (row+" "+word).strip()
            if cv2.getTextSize(candidate,cv2.FONT_HERSHEY_SIMPLEX,.42,1)[0][0] > shown.shape[1]//2-16 and row:
                rows.append(row);row=word
            else:row=candidate
        if row:rows.append(row)
        rendered.extend(rows)
    y=max(18,shown.shape[0]-18*len(rendered)-8)
    for row in rendered:
        (w,h),base=cv2.getTextSize(row,cv2.FONT_HERSHEY_SIMPLEX,.42,1)
        x=max(8,shown.shape[1]-w-10)
        cv2.rectangle(shown,(x-4,y-h-3),(x+w+3,y+base+2),(20,20,20),-1)
        cv2.putText(shown,row,(x,y),cv2.FONT_HERSHEY_SIMPLEX,.42,(255,255,255),1,cv2.LINE_AA)
        y+=18
    return shown


def load_records(args):
    import cv2
    config_path = Path(args.config).resolve()
    config = read_json(config_path)
    if not config or config.get("schema") != 1 or set(config.get("pallets", {})) != {"A", "B"}:
        raise ValueError("A/B configuration requires schema 1 and independent A/B entries.")
    folder = config_path.parent
    a_data = read_json(folder / config["pallets"]["A"]["profile"])
    frame_size = core.Field(a_data).frame
    for key in ('profile','checks','references'):
        if (folder/config['pallets']['A'][key]).resolve()==(folder/config['pallets']['B'][key]).resolve():
            raise ValueError('A and B must use separate '+key+' files.')
    records = {name:PalletRecord(name,spec,folder,cv2,args,frame_size) for name,spec in config["pallets"].items()}
    if 'palletOffsetBaseline' in config:
        import numpy as np
        baseline = config['palletOffsetBaseline']
        if set(baseline) != {'A','B'}:
            raise ValueError('Saved teaching baseline requires both A and B')
        for name,record in records.items():
            value=np.asarray(baseline[name],dtype=float)
            if value.shape!=(4,2) or not np.isfinite(value).all():
                raise ValueError('Invalid saved teaching offset baseline')
            record.offset_baseline=value
    inherit_pickup(records)
    return folder, frame_size, records


def offer_stream(stream, frame):
    """Hand an already-read frame to the optional WPF MJPEG stream; never raises.

    The stream copies the frame only when a viewer is connected and its 5 fps gate
    is open; resize/JPEG run on its own thread, so R1_TICK and PALLET_VISION timing
    is unchanged. Off unless --stream-port is given.
    """
    if stream is None:
        return
    try:
        stream.offer(frame)
    except Exception:
        pass


def camera_window(args):
    import cv2
    from r4_center_key import CenterKey
    center_key = CenterKey()
    from contextlib import nullcontext
    cv2.setNumThreads(2)
    folder, frame_size, records = load_records(args)
    a_data = records["A"].field.data
    from r4_ng_conveyor import NGController, clicked as ng_clicked, paint as ng_paint
    ng = NGController(args,folder,a_data)
    ng_mode = False
    reset_confirm = False
    reset_active = False
    selected = "B" if args.pallets == "B" else "A"
    session = ABSession(records, tuple(args.pallets), args)
    if getattr(args, "resume_pallet", None) == "B":
        if args.pallets != "AB":
            raise ValueError("Resume B requires A -> B mode.")
        session.completed.add("A")
        selected = "B"
        session.message = "Recovered A completed. N: start B with live camera correction"
    line = None
    r1_mode = getattr(args, "mqtt_host", None) is not None
    alignment_marks = load_alignment_marks(folder, frame_size) if r1_mode else ()
    title = ("CAM3 R1 A/B/NG | G check CENTER | Q stop" if r1_mode
             else "CAM3 PALLETS A+B | TAB setup | G arm | N next | Q stop")
    camera = cv2.VideoCapture(args.camera, getattr(cv2,"CAP_"+args.backend))
    heartbeat_relay=CameraHeartbeatRelay(lambda:(line.link,) if line else (session.link,ng.link))
    camera_feed=None
    diagnostics=None
    status_mirror=None
    last_good_frame=None
    stream=None
    try:
        if getattr(args,'stream_port',None) is not None:
            from mjpeg_stream import from_args as stream_from_args
            stream=stream_from_args(args.stream_port,'CAM3')
            print('CAM3_STREAM: '+('port %d (WPF view, 640px 5 fps)'%stream.port if stream else 'off (could not start)'),flush=True)
        if r1_mode:
            from r4_session_trace import SessionTrace
            diagnostics=SessionTrace.start()
            if diagnostics:diagnostics.record('SESSION_START', camera=args.camera, backend=args.backend, config=Path(args.config).name)
        camera.set(cv2.CAP_PROP_FOURCC,cv2.VideoWriter_fourcc(*"MJPG"))
        camera.set(cv2.CAP_PROP_FRAME_WIDTH,frame_size[0]);camera.set(cv2.CAP_PROP_FRAME_HEIGHT,frame_size[1])
        camera.set(cv2.CAP_PROP_AUTOFOCUS,0)
        focus = getattr(records["A"].vision,"focus",None)
        if focus is not None and not camera.set(cv2.CAP_PROP_FOCUS,focus):
            raise RuntimeError("Saved USB camera focus could not be restored.")
        for record in records.values():record.vision.focus=camera.get(cv2.CAP_PROP_FOCUS)
        if r1_mode:
            from r4_camera_feed import LatestCameraFrames
            camera_feed=LatestCameraFrames(camera,heartbeat_relay.frame_received)
            from r1_session import R1Session
            from r4_slot_recovery import PocketEmptyCheck, RecoveryStore
            from r4_result_history import ResultHistory
            from robot_teach.cam3_field.r1_link import Broker, DiscReader
            reader = DiscReader(args.sticker_config, 40)
            recovery_store = RecoveryStore.for_line(args.config, args.mqtt_host, args.mqtt_port)
            pocket_empty = PocketEmptyCheck(folder, frame_size, records)
            from r4_status_service import StatusMirror
            status_mirror=StatusMirror(camera_feed.status)
            broker = Broker(args.mqtt_host, args.mqtt_port)
            broker.diagnostics=diagnostics
            if hasattr(broker,'set_state_provider'):
                broker.set_state_provider(lambda:status_mirror.snapshot(broker.generation))
            try:
                from r4_station_clearance import StationClearance
                station_clearance = None
                clearance_path = (Path(args.station_clearance) if getattr(args,'station_clearance',None)
                                  else Path(__file__).with_name('r4_station_clearance.npz'))
                if clearance_path.is_file():
                    try:
                        station_clearance = StationClearance.load(
                            clearance_path, records['A'].vision, frame_size, args.camera, args.backend)
                        if not station_clearance.validate_camera(camera):
                            print('R1_STATION_CLEARANCE: '+station_clearance.reason, flush=True)
                        else:
                            print('R1_STATION_CLEARANCE: reference ready; early reporting requires explicit opt-in.', flush=True)
                        print('R1_STATION_CLEARANCE_SETTINGS: '+str(station_clearance.camera_settings)+
                              ' | saved focus='+str(station_clearance.metadata['focus'])+
                              ', hardwareBrightness='+str(station_clearance.metadata['hardwareBrightness'])+
                              ' | O available; actual image checks retained.',flush=True)
                    except (OSError, ValueError, KeyError) as error:
                        station_clearance = None
                        print('R1_STATION_CLEARANCE disabled: '+str(error), flush=True)
                else:
                    print('R1_STATION_CLEARANCE: no unobscured reference; standby-only empty reports.', flush=True)
                line = R1Session(args, records, ng.data, broker, reader,
                                 recovery_store=recovery_store, recovery_pocket_empty=pocket_empty,
                                 station_clearance=station_clearance, diagnostics=diagnostics, state_mirror=status_mirror,
                                 result_history=ResultHistory.for_line(args.config,args.mqtt_host,args.mqtt_port))
                line.trace('STATION_EMPTY_OPTION',enabled=line.early_station_empty,source='startup',
                           cameraSettings=getattr(station_clearance,'camera_settings',None),
                           cameraSettingsMatch=getattr(station_clearance,'camera_settings_match',None))
                from r4_slot_recovery import RecoveryStore
                stop_path=RecoveryStore.for_line(args.config,args.mqtt_host,args.mqtt_port).path
                line.enable_remote_controls(stop_path.parent.parent/'r4_stop_latch'/stop_path.name)
                broker.set_state_provider(lambda:dict(status_mirror.snapshot(broker.generation),
                                                     **line.stop_control.snapshot()))
                print('R1_EARLY_STATION_EMPTY: '+('ON' if line.early_station_empty else 'OFF')+' | O toggles at idle CENTER.', flush=True)
            except (OSError, ValueError):
                broker.close()
                raise
        cv2.namedWindow(title)
        def mode_click(event, x, y, flags, userdata):
            nonlocal selected, ng_mode, ng, reset_confirm, reset_active
            if event != cv2.EVENT_LBUTTONDOWN:
                return
            if reset_active:
                return
            if 796 <= x <= 948 and 6 <= y <= 38:
                if (session.cycle is not None and session.cycle.state not in ('IDLE','WAIT','DONE','FULL','FAULT')) or ng.state in ('CONNECTING','WORKING'):
                    session.message=ng.message='Wait for motion to finish before RESET.'
                    return
                if not reset_confirm:
                    reset_confirm=True
                    session.message=ng.message='RESET opens jaws: support/remove any wafer, clear hands/path. Press RESET again. Teaching stays saved.'
                    return
                reset_confirm=False
                command={'action':'reset','routes':[{'above':high,'place':low} for record in records.values() if record.field is not None for high,low in record.field.slots.values()]}
                if session.cycle is not None and session.active is not None and session.cycle.slot is not None and session.cycle.reserved_offset is not None:
                    high,low=records[session.active].field.slots[session.cycle.slot]
                    command['corrected']={'above':high,'place':low,'offset':list(session.cycle.reserved_offset)}
                session.close();session.auto_next_pallet=False;ng.close()
                ng=NGController(args,folder,a_data)
                try:
                    ng.dispatch(command);reset_active=True
                    session.message='RESET in progress: opening jaws, returning through known approach.'
                except (OSError,ValueError,RuntimeError) as exc:session.message=ng.message=str(exc)
                return
            reset_confirm=False
            if 674 <= x <= 786 and 6 <= y <= 38:
                if session.cycle is not None and session.cycle.state not in ("IDLE","DONE","FULL"):
                    session.message = "Finish pallet placement and return CENTER before NG."
                    return
                session.close();session.auto_next_pallet=False;ng_mode=True
                try:ng.arm()
                except (OSError,ValueError,RuntimeError) as exc:ng.message=str(exc)
                return
            if ng_mode:
                action=ng_clicked(x,y)
                if action:
                    try:ng.action(action)
                    except (OSError,ValueError,RuntimeError) as exc:ng.message=str(exc)
                    return
            for mode,label,(left,top,width,height) in MODE_BUTTONS:
                if left <= x <= left+width and top <= y <= top+height:
                    try:
                        if ng_mode:
                            if not ng.safe_to_leave():
                                ng.message="LOCK and return to CENTER before leaving NG."
                                return
                            ng.close();ng_mode=False
                        if session.select_mode(mode):
                            selected = "B" if mode == "B" else "A"
                    except (OSError,ValueError,RuntimeError) as exc:
                        session.message = str(exc)
                    break
        if not r1_mode:
            cv2.setMouseCallback(title,mode_click)
        while True:
            if line is not None:
                valid=False
                try:
                    ok,frame,captured=camera_feed.read()
                    now=time.monotonic()
                    if not ok or frame is None:raise RuntimeError('USB camera frame unavailable.')
                    if (frame.shape[1],frame.shape[0])!=frame_size:raise RuntimeError('Camera resolution changed.')
                    if now-captured>1:raise RuntimeError('USB camera frame is stale.')
                    last_good_frame=frame
                    if line.needs_vision():
                        with diagnostics.phase('PALLET_VISION') if diagnostics else nullcontext():
                            for record in records.values():record.observe(frame,captured)
                    now=time.monotonic()
                    with diagnostics.phase('R1_TICK') if diagnostics else nullcontext():
                        line.tick(frame,now,captured=captured)
                    valid=True
                    offer_stream(stream,frame)
                    if hasattr(broker,'drain_state_logs'):broker.drain_state_logs()
                except Exception as error:
                    reason='CAM3/control failure: '+str(error)
                    status_mirror.invalidate(reason)
                    if diagnostics:diagnostics.record('APP_ERROR',errorType=type(error).__name__,detail=str(error))
                    try:line.fail(reason)
                    except Exception as stop_error:
                        if diagnostics:diagnostics.record('STOP_ERROR',detail=str(stop_error))
                    # Drain/reject control requests even while no usable frame
                    # exists. The latched fault prevents any pickup command.
                    try:
                        fault_now=time.monotonic()
                        line.tick(None,fault_now,captured=fault_now)
                    except Exception as service_error:
                        if diagnostics:diagnostics.record('FAULT_SERVICE_ERROR',detail=str(service_error))
                    frame=last_good_frame
                now=time.monotonic()
                if line.job and line.job.slot:selected=line.job.slot[0]
                try:
                    if frame is None:
                        import numpy as np
                        frame=np.zeros((frame_size[1],frame_size[0],3),dtype=np.uint8)
                    stop_message=('SOFTWARE STOP LOCKED | R: reconnect/status only; R1 must confirm reset.'
                                  if line.motion_locked() else '')
                    display_message = stop_message or line.pallet_warnings.text() or line.message
                    shown=paint(cv2,frame,records,selected,display_message,'R1',alignment_marks,
                                early_station_empty=line.early_station_empty)
                    cv2.imshow(title,shown)
                    code=cv2.waitKey(1)&255
                except Exception as error:
                    status_mirror.invalidate('CAM3 display/control loop failed: '+str(error))
                    if diagnostics:diagnostics.record('DISPLAY_ERROR',detail=str(error))
                    try:line.fail('CAM3 display/control loop failed: '+str(error))
                    except Exception:pass
                    # Keep MQTT service alive; shutdown is still possible with
                    # Ctrl+C. No automatic motion or reconnect recovery.
                    time.sleep(.1)
                    continue
                center_pressed = center_key.accept(code)
                if code in (27,ord('q'),ord('Q')):break
                try:
                    if code in (ord('g'),ord('G')) and valid:line.arm()
                    if code in (ord('o'),ord('O')):
                        line.set_early_station_empty(not line.early_station_empty,now)
                    if code in (ord('c'),ord('C'),ord('r'),ord('R')):
                        if not valid:raise ValueError('Restore fresh camera frames before local recovery.')
                        if code in (ord('c'),ord('C')):
                            if center_pressed:line.request_center()
                        else:line.resume()
                except (OSError,ValueError,RuntimeError) as error:line.message=str(error)
                continue
            ok,frame=camera.read()
            captured=time.monotonic()
            if not ok or frame is None:raise RuntimeError('USB camera frame unavailable.')
            if (frame.shape[1],frame.shape[0])!=frame_size:raise RuntimeError('Camera resolution changed.')
            heartbeat_relay.frame_received()
            now=time.monotonic()
            for record in records.values():record.observe(frame,captured)
            offer_stream(stream,frame)
            if reset_active:
                ng.tick(records['A'].scene)
                session.message=ng.message
                if ng.last_event=='RESET_DONE' and ng.state=='AT_CENTER':
                    session.completed.clear();session.auto_next_pallet=False
                    reset_active=False
                    session.message='RESET DONE: jaws open, CENTER. Teaching saved; N rechecks occupied pockets.'
                    if not ng_mode:ng.close()
                elif ng.state=='FAULT':reset_active=False
            elif ng_mode:ng.tick(records['A'].scene)
            else:session.tick(now)
            _,commands=core.terminal_commands("")
            for command in commands:
                if command=="NEXT" and not reset_active:
                    if ng_mode:ng.action('load')
                    else:session.start_next()
            shown=paint(cv2,frame,records,selected,session.message,"NG" if ng_mode else session.order)
            cv2.rectangle(shown,(674,6),(786,38),(40,150,40) if ng_mode else (35,35,35),-1)
            cv2.rectangle(shown,(674,6),(786,38),(210,210,210),1)
            cv2.putText(shown,"NG",(716,28),cv2.FONT_HERSHEY_SIMPLEX,.48,(255,255,255),1,cv2.LINE_AA)
            cv2.rectangle(shown,(796,6),(948,38),(30,100,170) if reset_confirm or reset_active else (35,35,35),-1)
            cv2.rectangle(shown,(796,6),(948,38),(210,210,210),1)
            cv2.putText(shown,"RESET -> CENTER",(804,28),cv2.FONT_HERSHEY_SIMPLEX,.43,(255,255,255),1,cv2.LINE_AA)
            if ng_mode:shown=ng_paint(cv2,shown,ng)
            if records['A'].alignment_config.get('enabled'):
                measured=records['A'].scene.wafer_alignment
                text='NOTCH: %.1f deg -> UP | J6 ONLY' % measured['notchAngleDeg'] if measured else 'NOTCH: waiting | target UP | J6 ONLY'
                cv2.rectangle(shown,(8,496),(620,522),(25,25,25),-1)
                cv2.putText(shown,text,(16,514),cv2.FONT_HERSHEY_SIMPLEX,.44,(255,255,255),1,cv2.LINE_AA)
            cv2.imshow(title,shown)
            code=cv2.waitKey(1)&255
            if ord("A") <= code <= ord("Z"):code += ord("a")-ord("A")
            if code in (27,ord('q')):break
            try:
                if code in (ord('g'),ord('n')) and not reset_active:
                    if ng_mode:
                        if code==ord('n'):ng.action('load')
                    else:session.start_next(resume_wait=code==ord('g'))
                if code==ord('s'):
                    for name,record in records.items():print(name,record.readiness(),record.scene.slot_states,record.scene.diagnostic,flush=True)
                editable=session.link is None and not ng_mode and not reset_active
                if editable and code==9:selected='B' if selected=='A' else 'A'
                if editable and code==ord('r'):
                    _, _, records=load_records(args);session.records=records;session.message='Reloaded A/B profiles and references'
                if editable and code==ord('a'):
                    box=core.select_roi(cv2,records[selected].vision.adjust(frame),selected)
                    if box is not None:
                        records[selected].vision.area('A',box)
                        records[selected].save(args,frame_size)
                if editable and code==ord('p'):
                    box=core.select_roi(cv2,records['A'].vision.adjust(frame),'PICK')
                    if box is not None:
                        for record in records.values():
                            record.vision.area('PICK',box);record.save(args,frame_size)
                if editable and code in tuple(map(ord,'e1234bw')):
                    key=chr(code)
                    targets=list(records.values()) if key in ('b','w') else [records[selected]]
                    for record in targets:
                        record.vision.capture(key,frame)
                        if key=='e' and record.name=='B' and record.spec.get('reuseOccupiedFrom')=='A':
                            reuse_occupied(records['A'],record)
                        record.save(args,frame_size)
                    session.message='Saved %s %s reference'%(selected,key.upper())
            except (ValueError,KeyError,OSError,RuntimeError) as exc:
                session.message=str(exc);print('SETUP:',exc,flush=True)
    except BaseException as error:
        if diagnostics:diagnostics.record('APP_ERROR', errorType=type(error).__name__, detail=str(error))
        raise
    finally:
        heartbeat_relay.close()
        if stream is not None:stream.close()
        if camera_feed is not None:camera_feed.close()
        try:
            if line:
                line.close()
        finally:
            ng.close();session.close();camera.release();cv2.destroyAllWindows()
            if diagnostics:diagnostics.close()


def build_parser():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--pallets',choices=('A','B','AB'),default='AB')
    parser.add_argument('--resume-pallet',choices=('B',),help='Operator-confirmed A completion; resume AB at B')
    parser.add_argument('--config',default='r4_pallets_ab.json')
    parser.add_argument('--live',action='store_true')
    parser.add_argument('--sequence',action='store_true')
    parser.add_argument('--camera',type=int,default=1)
    parser.add_argument('--backend',choices=('DSHOW','MSMF','ANY'),default='DSHOW')
    parser.add_argument('--brightness',type=int,default=85)
    parser.add_argument('--host',default='r4-pi')
    parser.add_argument('--pi-folder',default=core.PI_FOLDER)
    parser.add_argument('--serial-device', help='Pi serial device for the R1 field launcher')
    parser.add_argument('--mqtt-host', help='enable R1-controlled A/B/NG')
    parser.add_argument('--mqtt-port', type=int, default=1883)
    parser.add_argument('--early-station-empty',action='store_true',help='Opt in to pre-CENTER empty reports; default OFF. O toggles at idle CENTER.')
    parser.add_argument('--sticker-config', type=Path)
    parser.add_argument('--stream-port', type=int,
                        help='WPF operator-screen CAM3 MJPEG port (default off; number chosen on site)')
    return parser


def main(argv=None):
    parser=build_parser()
    args=parser.parse_args(argv)
    if args.mqtt_host and (not args.live or not args.sticker_config or not args.serial_device
                           or args.sequence or args.resume_pallet or args.pallets != "AB"):
        parser.error("R1 uses --live with AB, --sticker-config and --serial-device.")
    try:camera_window(args)
    except (Exception,KeyboardInterrupt) as exc:
        print('STOP:',str(exc) or 'interrupted',flush=True);return 1
    return 0


if __name__=='__main__':raise SystemExit(main())
