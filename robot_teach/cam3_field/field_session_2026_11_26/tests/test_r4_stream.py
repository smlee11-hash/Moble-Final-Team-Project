"""CAM3 영상 내보내기 (기본 꺼짐) — 형식·초당 제한·접속 없을 때 인코딩 0·예외 격리 + R4 주기 영향 없음.

mjpeg_stream.py는 inspection/r3·marking/cam2 사본과 같다 (같은 시험).
R4는 12-07 V12(화면 처리 0.25~0.4 s)로 지연 민감 → 인코딩을 켜도 R1_TICK·PALLET_VISION에 SLOW_PHASE가 늘지 않는지 확인.
"""
import http.client
import socket
import threading
import time

import numpy as np
import pytest

import json
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'runtime'))
import mjpeg_stream as ms  # noqa: E402
import r4_pallets_ab  # noqa: E402
from r4_session_trace import SessionTrace  # noqa: E402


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
    s = ms.MjpegStreamer(0, host="127.0.0.1", encode=encoder, name="CAM3", **kw)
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
    s = ms.MjpegStreamer(0, host="127.0.0.1", encode=enc, name="CAM3")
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
        other = ms.MjpegStreamer(running.port, host="127.0.0.1", encode=CountingEncoder(), name="CAM3")
        assert not other.start()
        assert ms.from_args(running.port, "CAM3", host="127.0.0.1", encode=CountingEncoder()) is None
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
    assert ms.from_args(port, "CAM3", host="127.0.0.1", encode=CountingEncoder()) is None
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
        assert ms.from_args(port, "CAM3", host="127.0.0.1", encode=CountingEncoder()) is None
    assert ms.from_args(None, "CAM3") is None        # 인자 없으면 꺼짐


# ---------- R4 영상 루프 (r4_pallets_ab.py) ----------

def test_stream_port_argument_is_off_by_default():
    assert r4_pallets_ab.build_parser().parse_args([]).stream_port is None
    assert r4_pallets_ab.build_parser().parse_args(['--stream-port', '8083']).stream_port == 8083


def test_field_launcher_passes_stream_port_to_camera_window():
    from robot_teach.cam3_field.r1_trial import parser
    assert parser().parse_args(['--field-session']).stream_port is None
    args = parser().parse_args(['--field-session', '--live', '--stream-port', '8083'])
    assert getattr(args, 'stream_port', None) == 8083    # camera_window(args)가 getattr로 읽음


def test_offer_helper_isolates_stream_failures():
    class Broken:
        def offer(self, image):
            raise RuntimeError('고장')

    r4_pallets_ab.offer_stream(Broken(), _frame(64, 48))   # 예외 없이 끝남
    r4_pallets_ab.offer_stream(None, _frame(64, 48))


def test_r1_loop_offers_after_r1_tick_outside_timed_phases():
    """offer는 PALLET_VISION·R1_TICK 측정 구간 밖, 프레임 처리가 끝난 뒤에만."""
    code = Path(r4_pallets_ab.__file__).read_text(encoding='utf-8')
    tick = code.index("with diagnostics.phase('R1_TICK')")
    offer = code.index('offer_stream(stream,frame)', tick)
    assert code.index('valid=True', tick) < offer < code.index('except Exception as error', tick)


def _loop(tmp_path, name, stream, frames=40):
    """현장 루프 모양: 새 프레임 → PALLET_VISION(화면 처리) → R1_TICK → offer. 33 ms 주기."""
    cv2 = pytest.importorskip('cv2')
    trace = SessionTrace(tmp_path / f'{name}.jsonl')
    frame = np.random.default_rng(7).integers(0, 255, (1080, 1920, 3), dtype=np.uint8)
    took = {'PALLET_VISION': [], 'R1_TICK': [], 'offer': []}
    for _ in range(frames):
        started = time.perf_counter()
        t0 = time.perf_counter()
        with trace.phase('PALLET_VISION'):
            cv2.GaussianBlur(frame, (31, 31), 0)
            cv2.cvtColor(frame, cv2.COLOR_BGR2HSV)
        took['PALLET_VISION'].append(time.perf_counter() - t0)
        t0 = time.perf_counter()
        with trace.phase('R1_TICK'):
            sum(range(20000))
        took['R1_TICK'].append(time.perf_counter() - t0)
        t0 = time.perf_counter()
        r4_pallets_ab.offer_stream(stream, frame)
        took['offer'].append(time.perf_counter() - t0)
        time.sleep(max(0.0, 0.033 - (time.perf_counter() - started)))
    trace.close()
    rows = [json.loads(line) for line in (tmp_path / f'{name}.jsonl').read_text(encoding='utf-8').splitlines()]
    return sum(r['event'] == 'SLOW_PHASE' for r in rows), took


def test_streaming_does_not_slow_r1_tick_or_pallet_vision(tmp_path):
    pytest.importorskip('cv2')
    slow_off, off = _loop(tmp_path, 'off', None)
    with ms.MjpegStreamer(0, host='127.0.0.1', name='CAM3') as s:          # 진짜 cv2 인코더 (1920 → 640, 품질 70)
        assert s.port
        conn, resp = _open(s)
        assert _wait(lambda: s.clients == 1)
        reader = threading.Thread(target=lambda: [_read_part(resp) for _ in range(4)], daemon=True)
        reader.start()
        slow_on, on = _loop(tmp_path, 'on', s)
        reader.join(timeout=3)
        encoded = s.encoded
        resp.close(); conn.close()
    assert encoded >= 3                                                    # 실제로 인코딩하며 잼
    assert slow_on == slow_off == 0                                         # SLOW_PHASE 증가 없음
    for phase in ('PALLET_VISION', 'R1_TICK'):
        med_off, med_on = np.median(off[phase]), np.median(on[phase])
        assert med_on <= med_off * 1.5 + 0.005, (phase, med_off, med_on)    # 중앙값 증가 5 ms 이내 (여유)
    assert max(on['offer']) < 0.05                                          # offer는 복사 1번 (1080p ≈ 수 ms)
