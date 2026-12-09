"""카메라 영상을 WPF 운전 화면에 보여 주는 작은 MJPEG 내보내기 (기본 꺼짐).

같은 파일이 inspection/r3, marking/cam2, robot_teach CAM3 runtime에 있다 (세 프로그램이 서로 import하지 않게 사본).
고칠 때는 세 사본을 같이 고친다.

규칙 (R7 요청, 2026-12-09):
- 실행 인자(--stream-port)로만 켠다. 카메라를 다시 열지 않고 기존 영상 루프의 프레임을 받는다(offer).
- offer는 빠르게 끝난다: 접속자 없음·초당 제한·인코딩 중이면 바로 돌아가고, 아니면 프레임을 복사해 최신 1장만 둔다.
- 줄이기·JPEG 인코딩은 별도 스레드. 접속자가 없으면 인코딩하지 않는다.
- 기본 640px 폭, 초당 최대 5장, JPEG 품질 70, 동시 접속 2개.
- 내보내기 실패가 원래 프로그램을 멈추지 않는다(예외는 여기서 막고 로그 1줄).

HTTP: GET /stream (또는 /) → multipart/x-mixed-replace; boundary=frame. 접속자가 다 차면 503.
"""
from __future__ import annotations

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import logging
import select
import socket
import threading
import time

log = logging.getLogger(__name__)

BOUNDARY = "frame"


def _cv2_encoder(width: int, quality: int):
    import cv2

    def encode(image):
        h, w = image.shape[:2]
        if w > width:
            image = cv2.resize(image, (width, max(1, round(h * width / w))), interpolation=cv2.INTER_AREA)
        ok, buf = cv2.imencode(".jpg", image, [int(cv2.IMWRITE_JPEG_QUALITY), quality])
        if not ok:
            raise ValueError("JPEG 인코딩 실패")
        return buf.tobytes()

    return encode


class MjpegStreamer:
    def __init__(self, port: int, *, host: str = "0.0.0.0", width: int = 640, max_fps: float = 5.0,
                 quality: int = 70, max_clients: int = 2, name: str = "CAM", encode=None,
                 clock=time.monotonic):
        if not 0 <= int(port) <= 65535:
            raise ValueError("스트림 포트는 0~65535")
        self.host, self.port = host, int(port)
        self.width, self.max_fps, self.quality = int(width), float(max_fps), int(quality)
        self.max_clients, self.name = int(max_clients), name
        self._encode = encode or _cv2_encoder(self.width, self.quality)
        self._clock = clock
        self._lock = threading.Lock()
        self._cond = threading.Condition(self._lock)
        self._pending = None          # 인코딩 기다리는 최신 1장
        self._busy = False            # 인코딩 중
        self._jpeg: bytes | None = None
        self._seq = 0
        self._clients = 0
        self._last_offer = None
        self._closed = False
        self._logged: set[str] = set()
        self.encoded = 0              # 인코딩한 장 수
        self.skipped = 0              # 초당 제한·인코딩 중이라 건너뛴 장 수
        self.errors = 0
        self._server: ThreadingHTTPServer | None = None
        self._threads: list[threading.Thread] = []

    # ---------- 켜고 끄기 ----------

    @property
    def clients(self) -> int:
        with self._lock:
            return self._clients

    @property
    def address(self) -> str:
        return f"http://{self.host}:{self.port}/stream"

    def start(self) -> bool:
        """HTTP 서버와 인코딩 스레드 시작. 이미 돌고 있으면 아무것도 안 하고 True (with 문과 함께 불러도 안전).
        어떤 실패든(포트 사용 중·스레드 시작 실패 등) 이번 호출에서 만든 소켓·스레드만 정리하고 로그 1줄 뒤 False
        — 원래 프로그램은 영상 없이 계속."""
        with self._lock:
            if self._server is not None and not self._closed:
                return True
            self._closed = False
        server = None
        threads: list[threading.Thread] = []
        try:
            streamer = self

            class Handler(_Handler):
                owner = streamer

            server = ThreadingHTTPServer((self.host, self.port), Handler)
            server.daemon_threads = True
            port = server.server_address[1]
            for target, label in ((server.serve_forever, "http"), (self._encode_loop, "encode")):
                t = threading.Thread(target=target, name=f"{self.name}-stream-{label}", daemon=True)
                t.start()
                threads.append(t)
        except Exception as exc:  # noqa: BLE001 — 내보내기 시작 실패가 원래 프로그램을 멈추지 않음
            self._log_once("start", "%s 영상 내보내기 시작 실패 (포트 %s): %s — 영상 없이 계속", self.name, self.port, exc)
            self._abort_start(server, threads)
            return False
        self._server, self.port = server, port
        self._threads.extend(threads)
        log.info("%s 영상 내보내기 켬: 포트 %s · %dpx · 초당 %.0f장 · 품질 %d · 접속 %d개",
                 self.name, self.port, self.width, self.max_fps, self.quality, self.max_clients)
        return True

    def _abort_start(self, server, threads) -> None:
        """이번 start() 호출에서 만든 서버·스레드만 정리 (self에 넣기 전 것 — 이미 돌던 자원은 없음). 예외는 내지 않음."""
        try:
            with self._cond:
                self._closed = True                  # 이번에 띄운 인코딩 스레드 멈춤
                self._cond.notify_all()
            if server is not None:
                if any(t.name.endswith("-stream-http") for t in threads):
                    server.shutdown()                # serve_forever가 돈 때만 (안 돌면 shutdown은 기다리기만 함)
                server.server_close()
            for t in threads:
                t.join(timeout=2)
        except Exception:  # noqa: BLE001
            pass

    def close(self) -> None:
        with self._cond:
            self._closed = True
            self._cond.notify_all()
        if self._server is not None:
            try:
                self._server.shutdown()
                self._server.server_close()
            except Exception:  # noqa: BLE001 — 끝낼 때 오류로 원래 프로그램 종료를 막지 않음
                pass
        for t in self._threads:
            t.join(timeout=2)

    def __enter__(self):
        self.start()
        return self

    def __exit__(self, *exc):
        self.close()

    # ---------- 영상 루프 쪽 (빠르게 끝남, 예외 안 냄) ----------

    def offer(self, image) -> bool:
        """영상 루프가 매 프레임 부름. 이번 프레임을 받아 두었으면 True. 어떤 오류도 밖으로 내지 않는다."""
        try:
            if image is None:
                return False
            with self._lock:
                if self._closed or self._clients == 0:
                    return False
                now = self._clock()
                if self._last_offer is not None and now - self._last_offer < 1.0 / self.max_fps:
                    self.skipped += 1
                    return False
                if self._busy or self._pending is not None:
                    self.skipped += 1
                    return False
                self._last_offer = now
            copy = image.copy()                  # 영상 루프가 버퍼를 다시 써도 안전하게
            with self._cond:
                self._pending = copy
                self._cond.notify_all()
            return True
        except Exception as exc:  # noqa: BLE001 — 내보내기 실패가 원래 처리를 멈추지 않음
            self.errors += 1
            self._log_once("offer", "%s 영상 내보내기 오류(무시하고 계속): %s", self.name, exc)
            return False

    # ---------- 인코딩 스레드 ----------

    def _encode_loop(self) -> None:
        while True:
            with self._cond:
                while self._pending is None and not self._closed:
                    self._cond.wait(0.5)
                if self._closed:
                    return
                image, self._pending, self._busy = self._pending, None, True
            try:
                data = self._encode(image)
            except Exception as exc:  # noqa: BLE001
                data = None
                self.errors += 1
                self._log_once("encode", "%s 영상 인코딩 오류(무시하고 계속): %s", self.name, exc)
            with self._cond:
                self._busy = False
                if data is not None:
                    self._jpeg = data
                    self._seq += 1
                    self.encoded += 1
                self._cond.notify_all()

    # ---------- HTTP 쪽 ----------

    def _join(self) -> bool:
        with self._lock:
            if self._closed or self._clients >= self.max_clients:
                return False
            self._clients += 1
            return True

    def _leave(self) -> None:
        with self._lock:
            self._clients -= 1
            if self._clients == 0:
                self._jpeg = None            # 다음 접속자에게 옛 장면을 보내지 않음
                self._last_offer = None

    def _next_jpeg(self, after: int, timeout: float):
        with self._cond:
            end = time.monotonic() + timeout
            while self._seq <= after and not self._closed:
                left = end - time.monotonic()
                if left <= 0:
                    return after, None
                self._cond.wait(left)
            if self._closed or self._jpeg is None:
                return after, None
            return self._seq, self._jpeg

    def _log_once(self, key: str, msg: str, *args) -> None:
        if key in self._logged:
            return
        self._logged.add(key)
        log.warning(msg, *args)


class _Handler(BaseHTTPRequestHandler):
    owner: MjpegStreamer
    protocol_version = "HTTP/1.0"

    def log_message(self, format, *args):  # noqa: A002 — 접속마다 로그를 남기지 않음
        return

    def _peer_closed(self) -> bool:
        try:
            readable, _, _ = select.select([self.connection], [], [], 0)
            return bool(readable) and self.connection.recv(1, socket.MSG_PEEK) == b""
        except OSError:
            return True

    def do_GET(self):  # noqa: N802
        s = self.owner
        if self.path.split("?")[0] not in ("/", "/stream"):
            self.send_error(404)
            return
        if not s._join():
            self.send_response(503)
            self.send_header("Content-Type", "text/plain; charset=utf-8")
            self.end_headers()
            self.wfile.write(f"접속 {s.max_clients}개까지".encode())
            return
        try:
            self.send_response(200)
            self.send_header("Content-Type", f"multipart/x-mixed-replace; boundary={BOUNDARY}")
            self.send_header("Cache-Control", "no-cache, no-store")
            self.send_header("Connection", "close")
            self.end_headers()
            seq = 0
            while True:
                seq, data = s._next_jpeg(seq, timeout=1.0)
                if s._closed:
                    return
                if data is None:
                    if self._peer_closed():          # 새 장면이 없는 동안에도 끊긴 접속은 빨리 정리
                        return
                    continue
                self.wfile.write(
                    f"--{BOUNDARY}\r\nContent-Type: image/jpeg\r\nContent-Length: {len(data)}\r\n\r\n".encode("ascii")
                    + data + b"\r\n")
                self.wfile.flush()
        except (OSError, ValueError):
            return                               # 보는 쪽이 끊음
        finally:
            s._leave()


def from_args(port: int | None, name: str, **kw) -> MjpegStreamer | None:
    """--stream-port가 없으면 None (기본 꺼짐). 있으면 시작한 스트리머. 설정·시작이 실패하면 None (로그 1줄, 예외 없음)."""
    if port is None:
        return None
    try:
        streamer = MjpegStreamer(port, name=name, **kw)
        return streamer if streamer.start() else None
    except Exception as exc:  # noqa: BLE001 — 설정·시작 어떤 오류도 원래 프로그램으로 올리지 않음
        log.warning("%s 영상 내보내기 설정 오류(영상 없이 계속): %s", name, exc)
        return None
