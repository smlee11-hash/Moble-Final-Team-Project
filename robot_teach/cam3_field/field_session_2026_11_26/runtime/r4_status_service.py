"""Small immutable STATE mirror; MQTT callbacks never touch camera or robot IO."""
import threading
import time


class StatusMirror:
    def __init__(self, camera_status, clock=time.monotonic, max_age=1.0):
        self.camera_status, self.clock, self.max_age = camera_status, clock, max_age
        self.lock = threading.Lock()
        self.state = dict(healthy=False, ready=False, atStandby=False, busy=False,
                          gripperEmpty=None, activeCmdId=None)
        self.updated = None
        self.generation = None
        self.fault = 'R4 is not armed at CENTER.'

    def update(self, state, generation):
        with self.lock:
            self.state = dict(state)
            self.updated, self.generation = self.clock(), generation
            self.fault = None

    def invalidate(self, reason):
        with self.lock:
            self.fault = str(reason)

    def snapshot(self, generation):
        with self.lock:
            state, stamp, epoch, reason = dict(self.state), self.updated, self.generation, self.fault
        now = self.clock()
        camera_ok, camera_reason = self.camera_status(now)
        reason = (reason or (camera_reason if not camera_ok else None)
                  or ('R4 control/vision loop delayed.' if stamp is None or now-stamp > self.max_age else None)
                  or ('MQTT reconnected; local R rearm required.' if generation != epoch else None))
        if reason:
            state.update(healthy=False, ready=False, atStandby=False, gripperEmpty=None, reason=reason)
        elif not state['healthy']:
            state.setdefault('reason', 'Pi health/CENTER is not confirmed.')
        return state
