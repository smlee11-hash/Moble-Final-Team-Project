"""CAM1 영상 내보내기 (기본 꺼짐) — 가짜 프레임으로 형식·초당 제한·접속 없을 때 인코딩 0·예외 격리.

mjpeg_stream.py는 marking/cam2, robot_teach CAM3 runtime에 같은 사본이 있고 각 폴더에 같은 시험이 있다.
"""
import http.client
import socket
import threading
import time

import numpy as np
import pytest

from inspection.r3 import mjpeg_stream as ms
from inspection.r3.mqtt_service import R3Mqtt, parser
from inspection.settings import CONFIG_DIR, load_config, with_overrides
from inspection.sources.base import Frame


class CountingEncoder:
    def __init__(self, fail=False, delay=0.0):
        self.calls, self.fail, self.delay = 0, fail, delay

    def __call__(self, image):
        self.calls += 1
        if self.delay:
            time.sleep(self.delay)
        if self.fail:
            raise RuntimeError("가짜 인코딩 고장")
        return b"JPEG%03d" % self.calls


def _frame(w=1280, h=720):
    return np.zeros((h, w, 3), dtype=np.uint8)


def _wait(pred, timeout=3.0):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        if pred():
            return True
        time.sleep(0.01)
    return False


def _open(streamer):
    conn = http.client.HTTPConnection("127.0.0.1", streamer.port, timeout=3)
    conn.request("GET", "/stream")
    return conn, conn.getresponse()


def _read_part(resp):
    assert resp.readline() == b"--frame\r\n"
    headers = {}
    while (line := resp.readline()) != b"\r\n":
        key, value = line.decode("ascii").split(":", 1)
        headers[key.strip().lower()] = value.strip()
    data = resp.read(int(headers["content-length"]))
    assert resp.read(2) == b"\r\n"
    return headers, data


def _streamer(encoder, **kw):
    s = ms.MjpegStreamer(0, host="127.0.0.1", encode=encoder, name="CAM1", **kw)
    assert s.start()
    return s


def test_stream_response_is_mjpeg_multipart():
    enc = CountingEncoder()
    with _streamer(enc) as s:
        conn, resp = _open(s)
        assert resp.status == 200
        assert resp.getheader("Content-Type") == "multipart/x-mixed-replace; boundary=frame"
        assert _wait(lambda: s.clients == 1)
        assert s.offer(_frame())
        headers, data = _read_part(resp)
        assert headers["content-type"] == "image/jpeg"
        assert data == b"JPEG001"
        resp.close(); conn.close()
        assert _wait(lambda: s.clients == 0)


def test_real_encoder_shrinks_to_640_wide_jpeg():
    cv2 = pytest.importorskip("cv2")
    data = ms._cv2_encoder(640, 70)(_frame(1920, 1080))
    image = cv2.imdecode(np.frombuffer(data, np.uint8), cv2.IMREAD_COLOR)
    assert data[:2] == b"\xff\xd8" and image.shape[:2] == (360, 640)


def test_no_viewer_means_no_encoding():
    enc = CountingEncoder()
    with _streamer(enc) as s:
        for _ in range(30):
            assert not s.offer(_frame())
        time.sleep(0.1)
    assert enc.calls == 0 and s.encoded == 0


def test_offer_is_limited_to_five_per_second():
    now = [0.0]
    s = ms.MjpegStreamer(0, encode=CountingEncoder(), clock=lambda: now[0])
    s._clients = 1                                   # 접속자 1 (서버 없이 offer만)
    taken = 0
    for i in range(50):                              # 1초 동안 50장 (20 ms 간격)
        now[0] = i * 0.02
        if s.offer(_frame(64, 48)):
            taken += 1
            s._pending = None                        # 인코딩이 바로 끝났다고 봄
    assert taken == 5
    assert s.skipped == 45


def test_busy_encoder_skips_instead_of_queueing():
    enc = CountingEncoder(delay=0.3)
    with _streamer(enc, max_fps=1000) as s:
        conn, resp = _open(s)
        assert _wait(lambda: s.clients == 1)
        results = [s.offer(_frame()) for _ in range(20)]
        assert results[0] and results.count(True) <= 2   # 1장 인코딩 중 + 최대 1장 대기
        _read_part(resp)
        resp.close(); conn.close()


def test_two_viewers_max_third_gets_503():
    with _streamer(CountingEncoder()) as s:
        a = _open(s)
        b = _open(s)
        assert _wait(lambda: s.clients == 2)
        conn = http.client.HTTPConnection("127.0.0.1", s.port, timeout=3)
        conn.request("GET", "/stream")
        assert conn.getresponse().status == 503
        for c, r in (a, b):
            r.close()
            c.close()
        assert _wait(lambda: s.clients == 0)


def test_failures_never_reach_the_caller(caplog):
    enc = CountingEncoder(fail=True)
    with _streamer(enc, max_fps=1000) as s:
        conn, resp = _open(s)
        assert _wait(lambda: s.clients == 1)
        assert s.offer(_frame())
        assert _wait(lambda: enc.calls == 1 and not s._busy)
        time.sleep(0.05)                             # Windows 시계 눈금(약 15 ms)보다 길게 → 초당 제한에 안 걸림
        assert not s.offer(object())                 # copy 없는 값 → 예외 대신 False
        resp.close(); conn.close()
    assert s.errors >= 2
    assert sum("인코딩 오류" in r.getMessage() for r in caplog.records) == 1   # 로그 1줄


def _fail_bind_after(monkeypatch, ok_count):
    """ok_count번째 뒤의 HTTP 서버 만들기는 '주소 사용 중'으로 실패 (Linux처럼, Windows에서도 재현)."""
    real = ms.ThreadingHTTPServer
    made = [0]

    def make(*args, **kwargs):
        made[0] += 1
        if made[0] > ok_count:
            raise OSError(98, "Address already in use")
        return real(*args, **kwargs)

    monkeypatch.setattr(ms, "ThreadingHTTPServer", make)


def test_start_twice_keeps_serving(monkeypatch):
    """start()를 두 번 불러도(예: start 뒤 with) 첫 서버가 그대로 접속을 받는다."""
    _fail_bind_after(monkeypatch, 1)
    enc = CountingEncoder()
    s = ms.MjpegStreamer(0, host="127.0.0.1", encode=enc, name="CAM1")
    assert s.start()
    with s:                                          # __enter__가 start()를 또 부름
        assert s.start()
        conn, resp = _open(s)
        assert resp.status == 200
        assert _wait(lambda: s.clients == 1)
        assert s.offer(_frame())
        assert _read_part(resp)[1] == b"JPEG001"
        resp.close(); conn.close()


def test_failed_streamer_leaves_running_one_alone(monkeypatch):
    """같은 포트를 다른 스트리머가 잡고 있을 때: 실패한 쪽만 정리, 기존 스트리머는 계속 접속을 받음."""
    _fail_bind_after(monkeypatch, 1)
    with _streamer(CountingEncoder()) as running:
        other = ms.MjpegStreamer(running.port, host="127.0.0.1", encode=CountingEncoder(), name="CAM1")
        assert not other.start()
        assert ms.from_args(running.port, "CAM1", host="127.0.0.1", encode=CountingEncoder()) is None
        conn, resp = _open(running)
        assert resp.status == 200
        assert _wait(lambda: running.clients == 1)
        assert running.offer(_frame())
        assert _read_part(resp)[1] == b"JPEG001"
        resp.close(); conn.close()


@pytest.mark.parametrize("which", ["http", "encode"])
def test_thread_start_failure_keeps_program_running(monkeypatch, caplog, which):
    """서버·인코더 스레드 시작 실패를 넣어도 예외 없이 None(영상 없이 계속), 연 포트·스레드는 정리, 로그 1줄."""
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        port = probe.getsockname()[1]
    real_start = threading.Thread.start
    started = []

    def start(self):
        if self.name.endswith("-stream-" + which):
            raise RuntimeError("can't start new thread")
        started.append(self)
        return real_start(self)

    monkeypatch.setattr(threading.Thread, "start", start)
    assert ms.from_args(port, "CAM1", host="127.0.0.1", encode=CountingEncoder()) is None
    monkeypatch.setattr(threading.Thread, "start", real_start)
    for t in started:
        t.join(timeout=3)
        assert not t.is_alive()                      # 먼저 띄운 스레드도 멈춤
    with socket.socket() as again:
        again.bind(("127.0.0.1", port))              # 포트가 풀렸음
    assert sum("시작 실패" in r.getMessage() for r in caplog.records) == 1


def test_port_in_use_keeps_program_running():
    with socket.socket() as busy:
        busy.bind(("127.0.0.1", 0))
        busy.listen()
        port = busy.getsockname()[1]
        assert ms.from_args(port, "CAM1", host="127.0.0.1", encode=CountingEncoder()) is None
    assert ms.from_args(None, "CAM1") is None        # 인자 없으면 꺼짐


# ---------- CAM1 서비스에 붙인 곳 ----------

class FakeClient:
    def publish(self, topic, payload, *, qos, retain):
        return type("R", (), {"rc": 0})()

    def subscribe(self, topics):
        return 0, 1


class OneFrame:
    track_frames = False

    def __init__(self, frame):
        self.frame, self.latest_time = frame, frame.t

    def read(self, ordered=False):
        frame, self.frame = self.frame, None
        return frame


class NoFrame:
    track_frames, latest_time = False, None

    def read(self, ordered=False):
        return None


class Spy:
    def __init__(self, fail=False):
        self.images, self.fail = [], fail

    def offer(self, image):
        self.images.append(image)
        if self.fail:
            raise RuntimeError("고장")
        return True


def _service(tmp_path, stream):
    cfg = with_overrides(load_config(CONFIG_DIR / "inspection.example.yaml"), output={"results_dir": str(tmp_path)})
    return R3Mqtt(FakeClient(), cfg, stream=stream)


def test_service_step_offers_the_frame_it_already_read(tmp_path):
    spy = Spy()
    service = _service(tmp_path, spy)
    image = _frame(640, 480)
    service.step(OneFrame(Frame(image, time.monotonic(), 0)))
    assert spy.images == [image]
    service.step(NoFrame())
    assert len(spy.images) == 1                      # 프레임 없으면 안 부름


def test_stream_failure_does_not_stop_service_step(tmp_path):
    service = _service(tmp_path, Spy(fail=True))
    service.step(OneFrame(Frame(_frame(640, 480), time.monotonic(), 0)))   # 예외 없이 끝남


def test_service_without_stream_is_unchanged(tmp_path):
    service = _service(tmp_path, None)
    service.step(OneFrame(Frame(_frame(640, 480), time.monotonic(), 0)))


def test_stream_port_argument_is_off_by_default():
    assert parser().parse_args(["--mqtt-host", "h"]).stream_port is None
    assert parser().parse_args(["--mqtt-host", "h", "--stream-port", "8081"]).stream_port == 8081
