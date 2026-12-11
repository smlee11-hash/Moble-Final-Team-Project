"""R1 owns the destination; the final CAM3 runtime owns hardware motion."""
from collections import deque
from dataclasses import dataclass, replace
from datetime import datetime, timezone
import math
import queue
import time

import r4_auto_cycle_pallet as core
from r4_ng_conveyor import validate_route
from r4_slot_recovery import PendingSlot
from r4_result_history import ResultHistory, valid_id
from r4_pallet_warning import PalletWarnings
from robot_teach.cam3_field.r1_link import EVENT, REPLY, MAX_STATUS_AGE, REPORT_INTERVAL, Station


PICK_RECHECK_SECONDS = 1.0


@dataclass
class PendingPick:
    body: dict
    deadline: float
    last_capture: float


@dataclass
class Transfer:
    cmd_id: str
    slot: str | None
    deadline: float
    cycle: core.Cycle | None = None
    stage: str = "PICKING"
    lift_confirmed: bool = False
    lifted_at: float | None = None
    above_reported: bool = False
    clear_aux_confirmed: bool = False


class DockLink:
    def __init__(self, link, dock, cmd_id):
        self.link, self.dock, self.cmd_id = link, dock, cmd_id

    def send(self, command):
        if command["action"] == "pick":
            command = dict(command, lineDock=self.dock, cmdId=self.cmd_id)
        self.link.send(command)

    def stop(self):
        self.link.stop()


class R1Session:
    def __init__(self, args, records, ng_data, broker, disc_reader, link_factory=core.Link,
                 recovery_store=None, recovery_pocket_empty=None, station_clearance=None, diagnostics=None, state_mirror=None, result_history=None):
        self.args, self.records, self.ng_data = args, records, ng_data
        self.broker, self.disc_reader, self.link_factory = broker, disc_reader, link_factory
        self.diagnostics = diagnostics
        self.state_mirror = state_mirror
        self.pending_pick = None
        self.pallet_warnings = PalletWarnings()
        self.stop_control = None
        self.manual = None
        self.manual_requests = {}
        self.last_capture = -math.inf
        self.clearance_trace_key = None
        self.clearance_trace_at = -math.inf
        self.station = Station(broker.publish)
        self.station_clearance = station_clearance
        self.early_station_empty = bool(getattr(args, 'early_station_empty', False)
                                       and station_clearance is not None
                                       and getattr(station_clearance, 'camera_valid', True))
        self.generation = broker.generation
        self.link = self.job = None
        self.faulted = self.standby = False
        self.maintenance = False
        self.last_status = self.last_query = self.last_report = -math.inf
        self.status_pending = False
        self.report = None
        self.replies = {}
        self.results = result_history if result_history is not None else ResultHistory()
        self.recovery_store = recovery_store
        self.recovery_pocket_empty = recovery_pocket_empty
        self.recovery = recovery_store.load() if recovery_store is not None else None
        self.recovery_frames = deque(maxlen=3)
        self.recovery_state = core.UNKNOWN
        self.last_recovery_report = -math.inf
        self.message = (f"R1 recovery {self.recovery.slot}: verify CENTER and press G."
                        if self.recovery else "R1: press G at CENTER to confirm standby.")

    def trace(self, event, **fields):
        if self.diagnostics is not None:
            self.diagnostics.record(event, **fields)

    def trace_clearance(self, now, captured, eligible, empty, reason):
        """Local diagnostic context only; never adds fields to STATION_EMPTY."""
        job=self.job
        cmd_id=job.cmd_id if job is not None else None
        key=(cmd_id,self.early_station_empty,eligible,empty,reason)
        changed=key!=self.clearance_trace_key
        critical=(self.clearance_trace_key is None or cmd_id!=self.clearance_trace_key[0]
                  or empty!=self.clearance_trace_key[3])
        if not ((changed and (critical or now-self.clearance_trace_at>=.5))
                or now-self.clearance_trace_at>=2):return
        self.clearance_trace_key,self.clearance_trace_at=key,now
        self.trace('STATION_CLEARANCE_CHECK',cmdId=cmd_id,enabled=self.early_station_empty,
                   eligible=eligible,empty=empty,reason=reason,
                   liftConfirmed=bool(job is not None and job.lift_confirmed),
                   afterLiftMs=round((now-job.lifted_at)*1000,1)
                               if job is not None and job.lifted_at is not None else None,
                   frameAgeMs=round((now-captured)*1000,1)
                              if math.isfinite(now) and math.isfinite(captured) else None,
                   metrics=dict(getattr(self.station_clearance,'metrics',{})))

    def enable_remote_controls(self, path=None):
        from r4_remote_stop import RemoteStop
        self.stop_control=RemoteStop(lambda body:self.broker.publish(REPLY,body),lambda:self.link,path)
        self.broker.control_provider=self.stop_control.submit
        if self.link is not None:self.stop_control.attach(self.link)

    def motion_locked(self):
        return self.stop_control is not None and self.stop_control.locked.is_set()

    def interrupt_for_stop(self):
        self.standby=False
        self.maintenance=False
        reason='Software stop interrupted operation; held wafer/location requires operator confirmation.'
        if self.pending_pick is not None:self.reject_pending(reason+' No pickup motion was sent.')
        if self.manual is not None:
            self.reply(self.manual['cmdId'],'ERR',reason=reason)
            self.manual=None
        if self.job is not None:
            job=self.job
            if self.recovery_store is not None and job.slot is not None:
                try:
                    pending=PendingSlot(job.cmd_id,job.slot)
                    self.recovery_store.save(pending)
                    self.set_recovery(pending)
                except OSError as error:self.trace('STOP_RECOVERY_SAVE_FAILED',detail=str(error))
            self.reply(job.cmd_id,'ERR',reason=reason)
            self.job=None

    def manual_command(self, body, now):
        cmd_id=body['cmdId']
        if cmd_id in self.manual_requests and self.manual_requests[cmd_id]!=body:
            self.broker.publish(REPLY,dict(cmdId=cmd_id,status='ERR',reason='Manual command ID payload changed.'))
            return
        if cmd_id in self.replies:
            self.broker.publish(REPLY,self.replies[cmd_id])
            return
        try:
            if cmd_id in self.results.records:raise ValueError('Previous command recorded; no automatic replay.')
            if (self.motion_locked() or self.manual is not None or self.job is not None
                    or self.pending_pick is not None or self.maintenance or self.recovery is not None
                    or not self.snapshot(now)['healthy']):
                raise ValueError('Manual motion requires healthy idle robot, resolved recovery and unlocked stop.')
            args=body.get('args',{})
            if not isinstance(args,dict):raise ValueError('Manual args must be an object.')
            allowed={'CENTER','PICK_ABOVE','NG_ABOVE'}|{dock+slot+'_ABOVE' for dock in self.records for slot in core.SLOTS}
            if body['cmd']=='ROBOT_MOVE_POSE' and args.get('poseId') not in allowed:
                raise ValueError('Unverified pose; only CENTER and taught ABOVE routes are allowed.')
            if body['cmd']=='GRIPPER_SET' and args.get('target') not in ('OPEN','CLOSED'):
                raise ValueError('Gripper target must be OPEN or CLOSED.')
            self.begin_result(cmd_id)
        except (ValueError,OSError) as error:
            self.reply(cmd_id,'ERR',reason=str(error))
            return
        self.manual_requests[cmd_id]=dict(body)
        self.manual=dict(cmdId=cmd_id,deadline=now+19)
        self.standby=False;self.status_pending=False
        if self.stop_control is not None:self.stop_control.note_motion()
        self.reply(cmd_id,'ACK')
        try:self.link.send(dict(action='manual',cmdId=cmd_id,command=body['cmd'],args=args))
        except (OSError,ValueError,RuntimeError) as error:self.fail(str(error))

    def set_early_station_empty(self, enabled, now):
        """Local O key: change report timing only at confirmed idle CENTER."""
        if (self.manual is not None or self.job is not None or self.pending_pick is not None or self.maintenance or self.recovery is not None
                or not self.snapshot(now)['atStandby']):
            raise ValueError('O: wait for confirmed CENTER and empty gripper; no active transfer/recovery.')
        if enabled and (self.station_clearance is None
                        or not getattr(self.station_clearance, 'camera_valid', True)):
            raise ValueError('Early tray EMPTY remains OFF: camera/reference settings must match.')
        if self.station_clearance is not None:
            self.station_clearance.reset()
        self.early_station_empty = bool(enabled)
        self.trace('STATION_EMPTY_OPTION',enabled=self.early_station_empty,source='local_toggle',
                   cameraSettings=getattr(self.station_clearance,'camera_settings',None))
        self.message = 'Early tray EMPTY: '+('ON' if self.early_station_empty else 'OFF')

    def arm(self):
        if self.link is not None or self.faulted:
            return
        if not self.broker.connected:
            self.message = "R1: waiting for MQTT broker."
            return
        for record in self.records.values():
            if record.readiness() != "READY":
                raise ValueError(f"{record.name}: {record.readiness()}")
        a, b = self.records["A"], self.records["B"]
        validate_route(a.field.data, self.ng_data)
        self.link = self.link_factory(
            self.args, a.field.data, a.checks,
            line_routes={"B": {"profile": b.field.data, "checks": b.checks},
                         "NG": self.ng_data["poses"]},
        )
        if self.stop_control is not None:self.stop_control.attach(self.link)
        self.message = "R1: checking Pi, CENTER and open gripper."

    def request_center(self):
        """Local C command; never reports a pallet/NG transfer as completed."""
        if self.motion_locked():raise ValueError('Software stop locked; CENTER motion rejected.')
        if self.manual is not None:raise ValueError('Manual command is active.')
        if self.job is not None or self.pending_pick is not None or self.maintenance:
            raise ValueError('Wait for active transfer to stop before CENTER')
        if self.faulted and self.link is not None:
            self.link.close()
            self.link = None
        if self.link is None:
            a,b=self.records['A'],self.records['B']
            for record in self.records.values():
                if record.readiness()!='READY':raise ValueError(record.readiness())
            validate_route(a.field.data,self.ng_data)
            self.link=self.link_factory(self.args,a.field.data,a.checks,
                line_routes={'B':{'profile':b.field.data,'checks':b.checks},'NG':self.ng_data['poses']})
        self.faulted,self.standby=False,False
        self.maintenance=True
        self.status_pending=False
        if self.stop_control is not None:self.stop_control.note_motion()
        self.link.send({'action':'center','allow_unrecognized':True})
        self.trace('LOCAL_CENTER_REQUEST',speed=10,allowUnrecognized=True)
        self.message='Slow CENTER return (10): taught retreat when matched; otherwise direct. Open at CENTER.'

    def resume(self):
        """Re-arm transport without replaying R1 requests or losing replies."""
        if self.manual is not None:raise ValueError('Manual command is active.')
        if self.job is not None or self.pending_pick is not None or self.maintenance:
            raise ValueError('Wait for active transfer to stop before RESUME')
        if self.link is not None:self.link.close()
        self.link=None
        self.faulted,self.standby=False,False
        self.last_status=self.last_query=-math.inf
        self.status_pending=False
        self.generation=self.broker.generation
        self.station=Station(self.broker.publish)
        if self.station_clearance is not None:self.station_clearance.reset()
        self.report=None
        self.recovery_frames.clear()
        self.last_recovery_report=-math.inf
        for record in self.records.values():
            record.vision.history.clear()
            record.notch_history.clear()
        self.arm()

    def needs_vision(self):
        if self.manual is not None:return False
        if self.maintenance:return False
        if self.job is None:return True
        if self.job.cycle is not None:
            return self.job.cycle.state not in ('PICKING','PLACING')
        return self.job.stage not in ('PICKING','PLACING','RELEASED','RETURNING')

    def close(self):
        try:
            if self.link is not None:
                if self.manual is not None or self.job is not None or self.pending_pick is not None:
                    self.fail("R4 camera session closed before completion.")
                self.link.close()
        finally:
            if self.stop_control is not None:self.stop_control.close()
            self.broker.close()

    def snapshot(self, now):
        healthy = (self.link is not None and self.broker.connected and not self.faulted and not self.maintenance
                   and self.broker.generation == self.generation
                   and now - self.last_status <= MAX_STATUS_AGE
                   and not (self.status_pending and now-self.last_query > MAX_STATUS_AGE
                            and (self.job is None or self.job.stage == 'VERIFY_SLOT')))
        busy = self.manual is not None or self.pending_pick is not None or (self.job is not None and self.job.stage != 'VERIFY_SLOT')
        at_standby = healthy and self.standby and self.job is None and self.pending_pick is None and self.manual is None and not self.motion_locked()
        state = {'healthy':healthy, 'ready':at_standby, 'atStandby':at_standby,
                 'busy':busy, 'gripperEmpty':at_standby,
                 'activeCmdId':self.manual['cmdId'] if self.manual else (self.pending_pick.body['cmdId'] if self.pending_pick else (self.job.cmd_id if busy else None))}
        if self.stop_control is not None:state.update(self.stop_control.snapshot())
        if self.motion_locked() or self.manual is not None:state['gripperEmpty']=None
        if self.faulted:state['reason']=self.message
        elif not healthy:
            if self.link is None:state['reason']='Pi link is not initialized.'
            elif not self.broker.connected or self.broker.generation != self.generation:
                state['reason']='MQTT connection changed; local rearm required.'
            elif self.maintenance:state['reason']='Local CENTER recovery in progress.'
            elif self.status_pending:state['reason']='Pi status reply pending or expired.'
            else:state['reason']='Pi progress feedback expired.'
        return state

    def record_result(self, cmd_id, **facts):
        try:
            self.results.update(cmd_id, **facts)
        except OSError as error:
            self.trace('RESULT_SAVE_FAILED', cmdId=cmd_id, reason=str(error))

    def begin_result(self, cmd_id):
        try:
            self.results.begin(cmd_id)
        except OSError as error:
            raise ValueError('Cannot persist transfer before pickup; no robot motion sent: '+str(error)) from error

    def result_query(self, body):
        target = body.get('targetCmdId')
        if not valid_id(target):
            self.broker.publish(REPLY, {'cmdId': body['cmdId'], 'status': 'ERR',
                                       'reason': 'RESULT? requires a nonempty targetCmdId (max 256 characters).'})
            return
        facts = self.results.query(target)
        self.broker.publish(REPLY, {'type': 'RESULT', 'cmdId': body['cmdId'],
                                   'targetCmdId': target, **facts})
        self.trace('RESULT_QUERY', cmdId=body['cmdId'], targetCmdId=target,
                   targetStatus=facts['targetStatus'])

    def sync_state(self):
        """Refresh the STATE copy now, so a STATE? answered right after DONE never shows the finished job."""
        if self.state_mirror is not None:
            self.state_mirror.update(self.snapshot(time.monotonic()), self.generation)

    def reply(self, cmd_id, status, **fields):
        body = {"cmdId": cmd_id, "status": status, **fields}
        if status in ('DONE', 'ERR'):
            facts = {'targetStatus': status}
            if 'reason' in fields: facts['reason'] = fields['reason']
            self.record_result(cmd_id, **facts)
        self.replies[cmd_id] = body
        self.broker.publish(REPLY, body)

    def verified(self, job, state):
        self.record_result(job.cmd_id, slotVerification={'slot': job.slot, 'state': state, 'angleResult': 'UNKNOWN'})
        self.broker.publish(EVENT, {"type": "SLOT_VERIFIED", "cmdId": job.cmd_id,
                                    "slot": job.slot, "state": state, "angleResult": "UNKNOWN"})

    def set_recovery(self, pending):
        self.recovery = pending
        self.recovery_frames.clear()
        self.recovery_state = core.UNKNOWN
        self.last_recovery_report = -math.inf

    def observe_recovery(self, frame, now, captured=None):
        pending = self.recovery
        if pending is None or self.recovery_pocket_empty is None:
            return
        # empty_seen is a persisted terminal report marker, not a live sensor
        # state. Keep it to reject the old command; never re-publish that ID.
        if pending.empty_seen:
            self.recovery_state = core.EMPTY
            if self.snapshot(now)['atStandby']:
                self.message = f'R1 recovery {pending.slot}: EMPTY already reported; waiting for a new R1 request.'
            return
        stamp = now if captured is None else captured
        if (not math.isfinite(stamp) or stamp > now or now-stamp > 1
                or (self.recovery_frames and stamp <= self.recovery_frames[-1])):
            self.recovery_frames.clear()
            return
        record = self.records[pending.slot[0]]
        index = int(pending.slot[1])-1
        empty = (self.snapshot(now)['atStandby'] and record.scene.pallet_visible
                 and record.scene.slot_states[index] == core.EMPTY
                 and self.recovery_pocket_empty(frame, record, index))
        if not empty or (self.recovery_frames and stamp-self.recovery_frames[-1] > .5):
            self.recovery_frames.clear()
        if empty:
            self.recovery_frames.append(stamp)
        confirmed = len(self.recovery_frames) == 3 and stamp-self.recovery_frames[0] <= 1
        if confirmed:
            pending = replace(pending, empty_seen=True)
            # Save before publishing: restarts must not replay an old EMPTY.
            self.recovery_store.save(pending)
            self.recovery = pending
            self.verified(pending, core.EMPTY)
            self.trace('RECOVERY_EMPTY_ONCE', cmdId=pending.cmd_id, slot=pending.slot)
            self.recovery_state = core.EMPTY
            self.last_recovery_report = now
        if self.snapshot(now)['atStandby']:
            detail = 'EMPTY reported once. Confirm removal in WPF.' if confirmed else 'waiting for a clear, empty pocket.'
            self.message = f'R1 recovery {pending.slot}: {detail}'

    def fail(self, reason):
        if self.faulted:
            return
        # A network STATE query can race with logging/stop below. Invalidate
        # the published mirror before exposing the fault to any other thread.
        if self.state_mirror is not None:
            self.state_mirror.invalidate(reason)
        self.faulted, self.standby = True, False
        self.maintenance=False
        if self.station_clearance is not None:self.station_clearance.reset()
        self.trace("SESSION_FAULT", reason=reason, jobId=self.job.cmd_id if self.job else None,
                   brokerConnected=self.broker.connected, brokerGeneration=self.broker.generation)
        self.message = "R1 HOLD: " + reason
        if self.manual is not None:
            self.reply(self.manual['cmdId'],'ERR',reason=reason)
            self.manual=None
        print(self.message, flush=True)
        if self.link is not None:
            try:self.link.stop()
            except (OSError,ValueError,RuntimeError) as error:
                self.trace('STOP_ERROR',detail=str(error))
        if self.pending_pick is not None:self.reject_pending(reason+'; no robot motion sent.')
        if self.job:
            if self.recovery_store is not None and self.job.slot is not None:
                self.set_recovery(PendingSlot(self.job.cmd_id, self.job.slot))
            if self.job.stage == "VERIFY_SLOT":
                self.verified(self.job, core.UNKNOWN)
            else:
                self.reply(self.job.cmd_id, "ERR", reason=reason)
            self.job = None

    def source_ready(self, body, now):
        source=self.records['A'].scene
        alignment=getattr(source,'wafer_alignment',None)
        angle=alignment.get('notchAngleDeg') if alignment else None
        return (0<=now-self.last_capture<=1 and source.pick_center is not None
                and self.station.matches(body.get('arrivalId'))
                and (body.get('cmd')=='PICK_NG'
                     or (type(angle) in (int,float) and math.isfinite(angle))))

    def defer_pick(self, body, now, pallet_request):
        if pallet_request and self.recovery_store is not None:
            try:self.recovery_store.save(PendingSlot(body['cmdId'],body['slot']))
            except OSError as error:
                reason='Cannot save request before recheck: '+str(error)
                self.reply(body['cmdId'],'ERR',reason=reason)
                self.fail(reason)
                return
            self.set_recovery(None)
        self.begin_result(body['cmdId'])
        self.pending_pick=PendingPick(dict(body),now+PICK_RECHECK_SECONDS,self.last_capture)
        self.reply(body['cmdId'],'ACK')
        requirement='number and notch' if body['cmd']=='PICK_OK' else 'number and center'
        self.message=f'Rechecking fresh wafer {requirement} (max 1.0s); robot has not moved.'
        self.trace('PICK_RECHECK_STARTED',cmdId=body['cmdId'],seconds=PICK_RECHECK_SECONDS)

    def reject_pending(self, reason):
        pending=self.pending_pick
        if pending is None:return
        self.pending_pick=None
        body=pending.body
        if body['cmd']=='PICK_OK' and self.recovery_store is not None:
            self.set_recovery(PendingSlot(body['cmdId'],body['slot']))
        self.reply(body['cmdId'],'ERR',reason=reason)
        self.message=reason
        self.trace('PICK_RECHECK_REJECTED',cmdId=body['cmdId'],reason=reason,robotMotionSent=False)

    def advance_pending(self, now):
        pending=self.pending_pick
        if pending is None:return
        if now>=pending.deadline:
            self.reject_pending('Fresh, matching numbered wafer required at pickup after 1.0s recheck; no robot motion sent.')
        elif (self.broker.generation!=self.generation or not self.snapshot(now)['healthy']):
            self.reject_pending('R4 health/connection changed before pickup; no robot motion sent.')
        elif self.last_capture>pending.last_capture:
            pending.last_capture=self.last_capture
            if self.source_ready(pending.body,now):
                self.pending_pick=None
                self.command(pending.body,now,_preflight=True)

    def command(self, body, now, _preflight=False):
        cmd_id = body.get("cmdId")
        if not isinstance(cmd_id, str) or not 0 < len(cmd_id) <= 256:
            return
        command = body.get("cmd")
        if command == 'RESULT?':
            self.result_query(body)
            return
        if command == "STATE?":
            state = self.snapshot(now)
            self.trace('STATE_REPLY', cmdId=cmd_id, **state)
            self.broker.publish(REPLY, {"type": "STATE", "cmdId": cmd_id, **state})
            return
        if command in ('SOFTWARE_STOP','SOFTWARE_STOP_RESET') and self.stop_control is not None:
            self.stop_control.submit(body)
            return
        if command in ('ROBOT_HOME','GRIPPER_SET','ROBOT_MOVE_POSE'):
            self.manual_command(body,now)
            return
        if self.motion_locked():
            self.broker.publish(REPLY,dict(cmdId=cmd_id,status='ERR',reason='Software stop locked; no motion sent.'))
            return
        if self.manual is not None:
            self.broker.publish(REPLY,dict(cmdId=cmd_id,status='ERR',reason='Manual command active; no motion sent.'))
            return
        if self.pending_pick is not None:
            if cmd_id==self.pending_pick.body['cmdId']:
                keys=('cmd','arrivalId','slot','targetAngleDeg')
                if all(body.get(k)==self.pending_pick.body.get(k) for k in keys):
                    self.broker.publish(REPLY,self.replies[cmd_id])
                else:
                    self.reject_pending('Command ID payload changed before pickup; no robot motion sent.')
            else:
                self.broker.publish(REPLY,{'cmdId':cmd_id,'status':'ERR',
                    'reason':'Pickup recheck is pending; request cannot replace it.'})
            return
        if cmd_id in self.replies and not _preflight:
            self.broker.publish(REPLY, self.replies[cmd_id])
            return
        if cmd_id in self.results.records and not _preflight:
            self.broker.publish(REPLY, {'cmdId': cmd_id, 'status': 'ERR',
                'reason': 'Previous transfer ID is recorded; use RESULT?; no robot motion sent.'})
            return
        if self.recovery is not None and self.recovery.cmd_id == cmd_id:
            self.reply(cmd_id, "ERR", reason="Previous PICK_OK is pending recovery; it cannot be repeated.")
            return
        if self.recovery is not None and not self.recovery.empty_seen:
            self.reply(cmd_id, "ERR", reason=f"Recover the previous {self.recovery.slot} request first.")
            return
        goal = body.get("slot")
        pallet_request = (command == "PICK_OK" and isinstance(goal, str) and len(goal) == 2
                          and goal[0] in self.records and goal[1] in core.SLOTS)
        try:
            if command not in ("PICK_OK", "PICK_NG"):
                raise ValueError("Unsupported R1 command.")
            if not self.snapshot(now)["ready"]:
                raise ValueError("Robot is not ready at CENTER.")
            source = self.records["A"].scene
            self.trace('PICK_IDENTITY_CHECK', cmdId=cmd_id, requestedArrivalId=body.get('arrivalId'),
                       arrival=self.station.arrival,
                       latestNumbers=[sample[2] for sample in list(self.station.samples)[-3:]],
                       pickupVisible=source.pick_center is not None,
                       identityMatches=self.station.matches(body.get('arrivalId')))
            if not self.source_ready(body,now):
                arrival=self.station.arrival
                if (not _preflight and arrival is not None and arrival.get('discNo') is not None
                        and arrival['arrivalId']==body.get('arrivalId')
                        and (command=='PICK_NG' or pallet_request)):
                    self.defer_pick(body,now,pallet_request)
                    return
                raise ValueError('Fresh, matching numbered wafer required at pickup; no robot motion sent.')
            if command == "PICK_NG":
                job = Transfer(cmd_id, None, now + 120)
            else:
                if not pallet_request:
                    raise ValueError("R1 must reserve a pocket A1-A4 or B1-B4.")
                angle = body.get("targetAngleDeg")
                if type(angle) not in (int, float) or angle != 0:
                    raise ValueError("Only the taught screen-up recipe (R1 targetAngleDeg=0) is supported.")
                record = self.records[goal[0]]
                scene = record.scene
                if not scene.pallet_visible or scene.slot_states[int(goal[1])-1] != core.EMPTY:
                    raise ValueError(f"{goal} is not confirmed EMPTY.")
                if (scene.pick_center is None or math.dist(scene.pick_center, source.pick_center) > 3
                        or scene.wafer_alignment is None):
                    raise ValueError("Stable wafer notch required for screen-up placement.")
                if scene.pallet_offsets is None:
                    raise ValueError("Stable pallet correction unavailable.")
                record.field.corrected_place(goal[1], scene.pallet_offsets[int(goal[1])-1])
                cycle = core.Cycle(record.field, DockLink(self.link, goal[0], cmd_id))
                cycle.arm(True, target_slot=goal[1])
                job = Transfer(cmd_id, goal, now + 120, cycle)
            if not _preflight:
                self.begin_result(cmd_id)
        except ValueError as exc:
            reason = str(exc)
            self.trace('REQUEST_REJECTED', cmdId=cmd_id, command=command, reason=reason)
            if self.recovery_store is not None and pallet_request and self.job is None and not self.faulted:
                try:
                    pending = PendingSlot(cmd_id, goal)
                    self.recovery_store.save(pending)
                    self.set_recovery(pending)
                except OSError as error:
                    reason = f"Cannot save rejected request for recovery: {error}"
                    self.fail(reason)
            self.reply(cmd_id, "ERR", reason=reason)
            return
        if self.recovery_store is not None:
            try:
                if job.slot is not None:
                    self.recovery_store.save(PendingSlot(cmd_id, job.slot))
                elif self.recovery is not None:
                    self.recovery_store.clear()
            except OSError as exc:
                reason = f"Cannot save request for recovery: {exc}"
                self.reply(cmd_id, "ERR", reason=reason)
                self.fail(reason)
                return
            # A distinct valid R1 request follows resolution of the previous
            # request by the line controller, which owns the reservation.
            self.set_recovery(None)
        self.job, self.standby = job, False
        if self.stop_control is not None:self.stop_control.note_motion()
        if self.station_clearance is not None:self.station_clearance.reset()
        self.station.last_empty = -math.inf
        if not _preflight:self.reply(cmd_id, "ACK")
        if job.slot is None:
            self.link.send({"action": "ng_pick", "pixel": list(source.pick_center), "cmdId":cmd_id})

    def report_pickup_above(self, job, event):
        """H-022 R4 wire event; only a matched, checked Pi waypoint."""
        if event['event']!='AT_PICK_ABOVE' or job.above_reported:return
        if event.get('cmdId')!=job.cmd_id:return
        if job.slot is not None and not self.records[job.slot[0]].field.direct_transfer:return
        stamp=event.get('_receivedAtUTC')
        try:
            parsed=datetime.fromisoformat(stamp)
            if parsed.utcoffset()!=timezone.utc.utcoffset(parsed):raise ValueError('UTC required')
        except (TypeError,ValueError):
            self.trace('PICKUP_ABOVE_NOT_REPORTED',cmdId=job.cmd_id,reason='Missing valid Pi-receipt UTC')
            return
        job.above_reported=True
        self.broker.publish(EVENT,dict(type='AT_PICK_ABOVE',cmdId=job.cmd_id,ts=stamp))
        self.trace('PICKUP_ABOVE_PUBLISH',cmdId=job.cmd_id,confirmedAtUTC=stamp,
                   destination=job.slot or 'NG',busy=True,activeCmdId=job.cmd_id)

    def handle_event(self, event, now):
        kind = event["event"]
        if kind in ('NG_RELEASED','NG_ABOVE_REACHED') or (
                kind=='AT_CENTER' and self.job is not None and self.job.slot is None):
            job=self.job
            if (job is None or job.slot is not None or event.get('cmdId')!=job.cmd_id
                    or self.faulted or self.maintenance or self.motion_locked()
                    or not self.broker.connected or self.broker.generation!=self.generation):
                self.trace('NG_WAYPOINT_IGNORED',waypoint=kind,sourceCmdId=event.get('cmdId'))
                return
            if ((kind=='NG_RELEASED' and job.stage in ('RELEASED','RETURNING'))
                    or (kind=='NG_ABOVE_REACHED' and job.clear_aux_confirmed)):
                self.trace('NG_WAYPOINT_DUPLICATE',waypoint=kind,cmdId=job.cmd_id)
                return
        if kind=='GRIPPER_FEEDBACK':
            fields={k:v for k,v in event.items() if k!='event'}
            self.trace(kind,**fields)
            self.last_status=now
            return
        if kind in ('AT_PICK_ABOVE','AT_HOLD'):
            job=self.job
            if (job is None or ('cmdId' in event and event['cmdId']!=job.cmd_id) or self.faulted
                    or self.maintenance or self.motion_locked() or not self.broker.connected
                    or self.broker.generation!=self.generation):
                self.trace('PICKUP_WAYPOINT_IGNORED',sourceCmdId=event.get('cmdId'),waypoint=kind)
                return
            if job.lift_confirmed:
                self.trace('PICKUP_WAYPOINT_DUPLICATE',cmdId=job.cmd_id,waypoint=kind)
                return
        if kind in ('STOPPED','STOP_REJECTED','STOP_RESET_DONE'):
            self.trace('PI_STOP_EVENT',**{k:v for k,v in event.items() if k!='event'},kind=kind)
            self.last_status=now
            self.standby=False
            self.interrupt_for_stop()
            if kind=='STOP_RESET_DONE':
                # A query can have been consumed in the Pi stop loop. Its
                # deadline must not survive reset and fault the idle robot.
                # Reset is not standby proof: request new physical feedback.
                self.status_pending=False
                self.last_query=-math.inf
            self.message='Software stop: '+kind+'; no automatic recovery or gripper opening.'
            return
        if kind=='MANUAL_DONE':
            if self.manual is None or event.get('cmdId')!=self.manual['cmdId']:
                if event.get('cmdId') in self.manual_requests:
                    self.trace('LATE_MANUAL_DONE_IGNORED',cmdId=event.get('cmdId'))
                    return
                self.fail('Unexpected manual completion')
                return
            request=self.manual_requests[self.manual['cmdId']]
            result=event.get('result')
            valid=isinstance(result,dict)
            if request['cmd']=='GRIPPER_SET':
                target=request['args']['target']
                expected=self.records['A'].field.jaw_references[0 if target=='CLOSED' else 1]
                valid=(valid and result.get('gripperState')==target and result.get('graspConfirmed') is None
                       and type(result.get('gripperValue')) is int and abs(result['gripperValue']-expected)<=5)
            else:
                target='CENTER' if request['cmd']=='ROBOT_HOME' else request['args']['poseId']
                valid=valid and result.get('poseId')==target
            if not valid:
                self.fail('Manual completion does not match the requested target.')
                return
            self.reply(self.manual['cmdId'],'DONE',result=event['result'])
            for record in self.records.values():
                record.vision.history.clear()
                record.notch_history.clear()
            self.manual=None;self.standby=False;self.last_status=now
            self.last_query=-math.inf;self.status_pending=False
            return
        if kind == "FAULT":
            self.fail(event["detail"])
        elif kind == 'CENTER_RECOVERED':
            if not self.maintenance:
                self.fail('Unexpected CENTER recovery event')
                return
            self.maintenance=False
            self.standby=False
            self.last_status=now
            self.status_pending=False
            self.last_query=-math.inf
            self.message='CENTER, gripper OPEN. Waiting for fresh status and R1 request.'
        elif kind in ("STATUS", "HEALTH"):
            self.last_status = now
            if kind == "STATUS":
                self.trace('PI_STATUS_REPLY',**{k:v for k,v in event.items() if k!='event'})
                self.status_pending = False
                if self.job is None:
                    self.standby = event.get("atStandby") is True
                    self.message = ("R1 ready: waiting for a wafer and R1 request."
                                    if self.standby else "R1: verify CENTER and open empty gripper.")
                    errors=event.get('jointErrorDeg')
                    if not self.standby and isinstance(errors,list) and len(errors)==6:
                        self.trace('CENTER_DIAGNOSTIC',jointErrorDeg=errors,servoEnabled=event.get('servoEnabled'))
                        if abs(errors[3])>self.records['A'].field.pose_deg:
                            self.message=f'R1: J4 differs from CENTER by {errors[3]:+.2f}deg; inspect/support and recover manually.'
        elif self.job:
            job = self.job
            if kind in ("AT_PICK_ABOVE", "AT_HOLD", "AT_CENTER"):
                self.last_status = now
                for record in self.records.values():
                    record.vision.history.clear()
                    record.notch_history.clear()
            if job.slot is not None:
                expected = {"AT_PICK_ABOVE": "PICKING", "AT_HOLD": "PICKING", "AT_CENTER": "PLACING"}
                if kind not in expected or job.cycle.state != expected[kind]:
                    self.fail("Unexpected Pi event during pallet transfer: " + kind)
                    return
                job.cycle.tick(self.records[job.slot[0]].scene, event=event, now=now)
                if kind in ('AT_PICK_ABOVE', 'AT_HOLD'):
                    job.lift_confirmed = True
                    job.lifted_at = now
                    self.report_pickup_above(job,event)
                    self.trace('PICKUP_LIFT_CONFIRMED',cmdId=job.cmd_id,waypoint=kind,destination=job.slot)
                    if self.station_clearance is not None:self.station_clearance.reset()
                if kind == "AT_CENTER":
                    job.lift_confirmed = False
                    job.stage = "VERIFY_SLOT"
                    self.sync_state()  # busy:false, activeCmdId:null before DONE
                    self.reply(job.cmd_id, "DONE")
            elif kind == "AT_PICK_ABOVE" and job.stage == "PICKING":
                # Pickup/grip and ABOVE arrival were checked by Pi. The raised
                # gripper can occlude the tray; do not wait for tray EMPTY here.
                job.lift_confirmed = True
                job.lifted_at = now
                self.report_pickup_above(job,event)
                self.link.send({"action": "ng_place", "cmdId":job.cmd_id})
                self.trace('PICKUP_LIFT_CONFIRMED',cmdId=job.cmd_id,waypoint=kind,destination='NG')
                if self.station_clearance is not None:self.station_clearance.reset()
                job.stage, job.deadline = "PLACING", now + 120
                self.message = 'R1 NG: transferring from pickup ABOVE to conveyor.'
            elif kind == "NG_RELEASED" and job.stage == "PLACING":
                job.stage = "RELEASED"
                self.record_result(job.cmd_id, released=True)
                self.broker.publish(EVENT, {"type": "RELEASED", "cmdId": job.cmd_id})
            elif kind == 'NG_ABOVE_REACHED' and job.stage == 'RELEASED':
                self.record_result(job.cmd_id, clearAux=True)
                job.clear_aux_confirmed=True
                job.stage='RETURNING'
                self.last_status=now
                self.sync_state()  # Still busy with the original pickup ID.
                self.broker.publish(EVENT, {"type": "CLEAR_AUX", "cmdId": job.cmd_id})
                self.trace('NG_CLEAR_AUX_PUBLISH',cmdId=job.cmd_id,basis='NG_ABOVE',
                           busy=True,activeCmdId=job.cmd_id)
                self.message='R1 NG: clear of conveyor at NG ABOVE; returning to CENTER.'
            elif kind == 'AT_CENTER' and job.stage == 'RETURNING' and job.clear_aux_confirmed:
                self.job = None
                self.sync_state()  # busy:false, activeCmdId:null before DONE
                self.reply(job.cmd_id, "DONE")
                self.message = "R1 NG: returned to CENTER."
            else:
                self.fail("Unexpected Pi event during NG transfer: " + kind)

    def observe_station(self, frame, now, captured=None):
        a = self.records["A"]
        scene = a.scene
        stamp=now if captured is None else captured
        if not math.isfinite(stamp) or stamp>now or now-stamp>1 or stamp<=self.last_capture:
            self.trace_clearance(now,stamp,False,False,'No new, fresh tray image')
            return
        self.last_capture=stamp
        status=self.snapshot(now)
        clear = status['healthy'] and self.standby and self.job is None and not self.maintenance
        early_empty = False
        if self.station_clearance is not None:
            status = self.snapshot(now)
            eligible = (self.early_station_empty and status['healthy'] and status['busy'] and self.job is not None
                        and self.job.lift_confirmed and not self.maintenance)
            if eligible and self.job.lifted_at is not None and stamp<=self.job.lifted_at:
                self.station_clearance.reset()
                clearance_reason='Waiting for an image captured after lift confirmation'
            elif eligible:
                early_empty = self.station_clearance.observe(frame, now if captured is None else captured, now)
                clearance_reason=getattr(self.station_clearance,'reason','EMPTY' if early_empty else 'Image confirmation pending')
            else:
                self.station_clearance.reset()
                clearance_reason=('Early reporting OFF' if not self.early_station_empty else
                                  'Lift/healthy transfer not confirmed; standby reporting retained')
            self.trace_clearance(now,stamp,eligible,early_empty,clearance_reason)
        else:
            self.trace_clearance(now,stamp,False,False,'Empty-tray reference unavailable')
        number = None
        if clear and scene.pick_center is not None:
            vision = a.vision
            roi = vision.regions["PICK"]
            _, contour = core.find_wafer(vision.cv2, vision.adjust(frame), roi)
            if contour is not None:
                started = time.monotonic()
                try:
                    number = self.disc_reader(frame, roi, contour)
                finally:
                    elapsed = time.monotonic()-started
                    if elapsed >= .25:
                        self.trace('SLOW_DISC_READ', elapsedMs=round(elapsed*1000,1))
        alignment=getattr(scene,'wafer_alignment',None)
        angle=alignment.get('notchAngleDeg') if alignment else None
        before_empty=self.station.last_empty
        self.station.observe(now, scene.pick_center if clear else None,
                             number, (clear and scene.pick_cleared) or early_empty,
                             angle=angle,require_number=True)
        if math.isfinite(self.station.last_empty) and self.station.last_empty!=before_empty:
            job=self.job
            self.trace('STATION_EMPTY_PUBLISH',basis='early' if early_empty else 'standby',
                       cmdId=job.cmd_id if job is not None else None,
                       busy=status['busy'],activeCmdId=status['activeCmdId'],
                       afterLiftMs=round((now-job.lifted_at)*1000,1)
                                   if job is not None and job.lifted_at is not None else None,
                       meaning='Local publish call; R1 receive log is the delivery evidence')
        if clear and scene.pick_center is not None and self.station.arrival is None:
            self.message='R1: waiting for a stable wafer number and center before reporting arrival.'
        report = tuple((name, clear and record.scene.pallet_visible,
                        tuple(record.scene.slot_states) if clear and record.scene.pallet_visible else (core.UNKNOWN,)*4)
                       for name, record in self.records.items())
        if report != self.report or now - self.last_report >= REPORT_INTERVAL:
            for name, visible, states in report:
                for index, state in enumerate(states, 1):
                    self.broker.publish(EVENT, {"type": "SLOT_STATE", "dock": name, "slot": f"{name}{index}",
                                                "state": state, "palletPresent": True if visible else None})
            self.report, self.last_report = report, now

    def advance(self, now):
        job = self.job
        if job is None:
            return
        if not self.broker.connected or self.broker.generation != self.generation:
            self.fail("MQTT connection changed. Inspect equipment before restarting R1.")
        elif now >= job.deadline:
            self.fail("Pi transfer or fresh pickup verification timed out.")
        elif job.cycle is not None:
            job.cycle.tick(self.records[job.slot[0]].scene, now=now)
            self.message = job.slot[0] + " | " + job.cycle.message
            if job.cycle.state == "FAULT":
                self.fail(job.cycle.message)
            elif job.cycle.state == "DONE" and job.stage == "VERIFY_SLOT":
                if self.recovery_store is not None:
                    self.recovery_store.clear()
                self.verified(job, core.OCCUPIED)
                self.job = None

    def tick(self, frame, now, captured=None):
        try:
            if self.motion_locked():self.interrupt_for_stop()
            if self.manual is not None and now>=self.manual['deadline']:
                self.fail('Manual operation timed out; no automatic replay.')
            previous_warnings=set(self.pallet_warnings.active)
            self.pallet_warnings.observe(self.records, now, captured,
                                        enabled=frame is not None and self.needs_vision() and not self.motion_locked())
            if previous_warnings!=self.pallet_warnings.active:
                self.trace('PALLET_TRACKING_WARNING',missing=sorted(self.pallet_warnings.active),seconds=5)
            if not self.broker.connected or self.broker.generation != self.generation:
                if self.link is not None and not self.maintenance:
                    self.fail("MQTT connection changed. Inspect equipment before restarting R1.")
                else:
                    self.generation = self.broker.generation
                    self.station = Station(self.broker.publish)
            fresh = True
            if self.link is not None and not self.faulted:
                for _ in range(32):
                    try:
                        event = self.link.inbox.get_nowait()
                    except queue.Empty:
                        break
                    if event["event"] in ("AT_PICK_ABOVE", "AT_HOLD", "NG_ABOVE_REACHED", "AT_CENTER", "MANUAL_DONE"):
                        fresh = False
                    if event["event"] != "READY":
                        self.handle_event(event, now)
                    if self.faulted:
                        break
            # The frame was captured before receiving the waypoint; discard it.
            if fresh and self.manual is None and not self.motion_locked():
                self.observe_station(frame, now, captured)
                self.observe_recovery(frame, now, captured)
                self.advance(now)
            for _ in range(32):
                try:
                    generation, body = self.broker.commands.get_nowait()
                except queue.Empty:
                    break
                if self.broker.connected and generation == self.broker.generation:
                    self.command(body, now)
            if fresh and not self.motion_locked() and self.job and self.job.cycle and self.job.cycle.state == "WAIT":
                self.advance(now)
            self.advance_pending(now)
            at_rest = self.manual is None and (self.job is None or self.job.stage == "VERIFY_SLOT")
            if (self.link is not None and at_rest and not self.faulted and not self.maintenance
                    and not self.motion_locked()):
                if self.status_pending and now - self.last_query >= 12:
                    self.fail("Pi status reply timed out.")
                elif not self.status_pending and now - self.last_query >= 0.5:
                    self.link.send({"action": "status"})
                    self.last_query, self.status_pending = now, True
                    self.trace('PI_STATUS_QUERY')
        except (OSError, ValueError, RuntimeError) as exc:
            self.fail(str(exc))
        finally:
            if self.state_mirror is not None:
                self.state_mirror.update(self.snapshot(time.monotonic()),self.generation)
