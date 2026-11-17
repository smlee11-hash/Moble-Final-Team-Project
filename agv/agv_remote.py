#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
AGV 라인 트레이싱 + 손 조종 (v2, 2026-11-14 새로 작성)

  실행:  python3 agv_remote.py          → 브라우저 http://<AGV주소>:8000
  시험:  python3 agv_remote.py --sim    → 모터·센서 없이 화면만 (가짜 선이 좌우로 움직임)

설치할 것 없음 (파이썬 기본 기능만).

설계 원칙: "왜 그렇게 움직이는지 전부 보이게"
  - 센서 5칸의 실제 값(핀 번호, 0/1, 흰 바닥 기준)을 화면에 실시간 표시
  - 조향은 실시간 PID: 선 위치(-2~+2)를 1초에 100번 보고
      P = 벗어난 만큼 꺾음 · I = 계속 벗어나 있으면 시간이 갈수록 더 꺾음 · D = 선이 빨리 돌아오면 덜 꺾음
      앞바퀴는 목표 각도를 향해 부드럽게(초당 slew°) 움직임 · 많이 꺾을수록 커브 속도 쪽으로 감속
      선이 안 보이면 → 마지막으로 본 쪽으로 '놓침 각도'만큼 꺾으며 찾다가, 시간이 지나면 정지
  - 조향만 시험: 모터는 끄고 앞바퀴만 판단대로 꺾임 → 손으로 밀며 방향이 맞는지 확인
  - 멈추면 이유와 직전 상황을 기록 (화면 '기록')

하드웨어 (2026-11-13~14 실제 확인):
  - Raspberry Pi 4 + Adeept Robot HAT, PCA9685 I2C 0x5f, 50 Hz
  - 뒷바퀴 모터 M1(15,14) (M2~M4도 같이 돌림, 연결 안 된 포트는 무해) · 앞바퀴 조향 서보 MG90S 0번 채널
  - 라인 센서 5눈 → GPIO 5, 6, 13, 19, 26 (화면 '센서 찾기'로 확인한 값)
  - 포크 서보 1번 채널
안전:
  - 손 조종: 0.1초마다 신호, 1초 끊기면 정지 / 라인 모드: 화면이 0.3초마다 신호, 1.5초 끊기면 정지
  - 창 닫힘·종료 신호에도 반드시 모터 정지 후 끝냄
"""
import argparse
import collections
import fcntl
import json
import math
import mmap
import os
import re
import shutil
import signal
import struct
import subprocess
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

HERE = Path(__file__).resolve().parent
CONFIG_FILE = HERE / "agv_remote.json"
NAMES = ["왼쪽 끝", "왼쪽", "가운데", "오른쪽", "오른쪽 끝"]
W = [-2, -0.85, 0, 0.85, 2]           # 센서 위치 (왼쪽 끝 -2 … 오른쪽 끝 +2). 사진상 바깥 센서가 더 멀리(약 5cm) 있음
SKIP_PINS = {0, 1, 2, 3, 14, 15}      # I2C·UART (모터 칩 통신 중 계속 바뀜)

DEFAULT_CONFIG = {
    "i2c_bus": 1, "pca_addr": 0x5F, "pwm_freq": 50,
    "motors": {"M1": [15, 14], "M2": [12, 13], "M3": [11, 10], "M4": [8, 9]},
    "drive_motors": ["M1", "M2", "M3", "M4"],
    "invert": {"M1": True, "M2": True, "M3": True, "M4": True},
    "max_speed": 60,                  # 손 조종 최대 출력 %
    "deadman_s": 1.0,
    "steer_channel": 0, "steer_center": 90.0, "steer_range": 40, "steer_invert": True,
    "servo_min_us": 500, "servo_max_us": 2400,
    "line_pins": [None] * 5, "idle_levels": {},
    # 라인 트레이싱 (숫자 = 각도° 또는 모터 출력 %)
    "lf": {
        "ver": 10,                     # 주행 설정 버전 (바뀌면 예전 값 대신 새 기본값)
        "speed_straight": 25,         # 선이 가운데일 때 모터 출력 %
        "speed_curve": 25,            # 선이 옆에 있을 때 모터 출력 %
        "boost": 0,                   # 출발할 때 0.3초 동안 이 출력 % (0 = 안 씀) — 안 움직이면 올리기
        # 실시간 조향 (PID): 조향 = P×선위치 + I(벗어나 있는 동안 계속 커짐) + D(선이 움직이는 빠르기)
        "kp": 18,                     # P: 선이 한 칸(센서 하나 간격) 벗어나면 꺾는 각도°
        "ki": 15,                     # I: 한 칸 벗어난 채로 1초 지나면 더 꺾는 각도° (계속 벗어나 있으면 점점 더)
        "kd": 3,                      # D: 선이 빨리 움직이면 미리 반대로 덜어 주는 정도 (흔들림 줄이기)
        "slew": 400,                  # 앞바퀴가 1초에 최대 몇 도 움직일지 (작을수록 부드러움)
        "lost_deg": 30,               # 선이 안 보일 때 마지막 쪽으로 꺾는 각도
        "lost_speed": 28,             # 선이 안 보일 때 출력 %
        "lost_s": 0.8,                # 이 시간 넘게 안 보이면 정지
        "stop_on_line": True,         # 선이 끝나는 곳의 가로선(정지선)에서 멈춤
        "stop_at_cross": 0,           # 몇 번째 가로선에서 멈출지 (0 = 교차점은 그냥 지나감)
        "end_check_s": 0.35,          # 가로선 지난 뒤 이 시간 동안 선이 안 보이면 '선 끝' 정지선
        "edge_pos": 1.5,              # 선이 이 위치(바깥 센서 쪽)까지 가면 커브로 보고 핸들을 끝까지 (0 = 안 씀)
        "steer_wait": 22,
        "gap_s": 0.8,                 # 선이 센서 사이 틈에 들어가 안 보여도 이 시간까지는 '놓침'이 아님
        "auto": True,                 # 달리면서 스스로 맞추기 (흔들리면 덜 꺾기, 못 돌면 미리 후진)
        "edge_give_up": 0.25,         # 핸들 끝까지 꺾고 이 시간(초) 밀었는데도 선이 끝에 있으면 미리 후진             # 목표 각도와 이만큼 넘게 차이 나면 멈춰서 핸들부터 돌림 (0 = 안 씀)
        # 찔끔찔끔 (펄스) 주행: 밀기 → 쉬기 반복. 쉬는 동안 앞바퀴가 각도를 맞춤
        "pulse": True,                # True = 사람처럼 (직선은 쭉, 커브만 조금씩), False = 계속 달리기
        "pulse_on_ms": 100,           # 한 번 미는 시간 (ms)
        "pulse_off_ms": 150,          # 쉬는 시간 (ms)
        "brake": True,                # 커브에서 쉴 때 브레이크
        "kick": 6,                    # 출발할 때만 잠깐 더 주는 힘 % (멈춘 바퀴를 굴리려면 힘이 더 필요)
        "kick_s": 0.15,               # 출발 힘을 살살 올리는 시간 (초). 같은 시간 동안 다시 내림
        "coast_s": 0.4,               # 힘을 빼고 이 시간 지나면 다 선 것으로 보고 제자리 고정
        "cruise_on_ms": 200,          # 직선: 이만큼 힘 주고
        "cruise_off_ms": 100,         #   이만큼 힘 빼기 → 속도가 계속 붙지 않음 (브레이크 X라 부드러움)
        "care_on_ms": 150,            # 선이 옆으로 벗어날 때: 이만큼 밀고
        "care_off_ms": 120,            #   이만큼 힘 빼기 (브레이크 X, 부드럽게 속도만 줄임)
        "pre_brake_s": 0.2,           # 직선에서 커브/벗어남으로 바뀌는 순간 브레이크 시간                # 쉴 때 브레이크 (False면 그냥 힘 빼기 → 굴러감)
        # 선을 놓치면 후진해서 다시 찾기
        "back_on": True,              # True = 같은 바퀴 각도로 후진, False = 마지막 쪽으로 꺾으며 전진
        "back_speed": 25,             # 후진 출력 %
        "back_smart": True,           # True = 똑똑한 후진 (주차하듯 핸들을 반대로), False = 놓친 각도 그대로 되돌아가기
        "back_deg": 30,               # 선을 못 볼 때 후진 핸들 각도 (선이 있던 반대쪽으로)
        "back_kp": 15,                # 후진 중 선이 보이면: 한 칸 벗어날 때마다 반대로 꺾는 각도
        "back_extra": 15,             # 후진 끝나고 다시 갈 때, 아까 놓친 쪽으로 미리 더 꺾는 각도
        "back_ok": 0.5,               # 선 위치가 이 안으로 들어오면(0=정가운데) 후진 끝 → 전진
        "back_s": 2.0,                # 이 시간 넘게 후진해도 못 맞추면 정지
    },
    "fork_channel": 1, "fork_min": None, "fork_max": None, "fork_start": 90,
}


LF_VER = 10


def load_config():
    cfg = json.loads(json.dumps(DEFAULT_CONFIG))
    if CONFIG_FILE.exists():
        try:
            saved = json.loads(CONFIG_FILE.read_text(encoding="utf-8"))
            lf = saved.pop("lf", {})
            cfg.update({k: v for k, v in saved.items() if k in DEFAULT_CONFIG})
            if lf.get("ver") == LF_VER:          # 예전 버전의 주행 설정은 버리고 새 기본값 사용
                cfg["lf"].update({k: v for k, v in lf.items() if k in cfg["lf"]})
        except Exception as e:
            print("설정 파일을 못 읽어 기본값 사용:", e)
    if cfg.get("steer_center") is None:
        cfg["steer_center"] = 90.0
    pins = list(cfg.get("line_pins") or []) + [None] * 5
    cfg["line_pins"] = pins[:5]
    for k in ("fork_min", "fork_max", "fork_start"):
        if cfg.get(k) is not None:
            cfg[k] = max(0.0, min(180.0, float(cfg[k])))
    return cfg


def kp_only(pos, lf):
    return float(lf["kp"]) * pos


def save_config(cfg):
    CONFIG_FILE.write_text(json.dumps(cfg, ensure_ascii=False, indent=2), encoding="utf-8")


# ─────────────── PCA9685 (I2C 직접) ───────────────
class PCA9685:
    I2C_SLAVE = 0x0703

    def __init__(self, bus, addr, freq):
        self.fd = os.open(f"/dev/i2c-{bus}", os.O_RDWR)
        fcntl.ioctl(self.fd, self.I2C_SLAVE, addr)
        self.lock = threading.Lock()
        self.freq = freq
        with self.lock:
            prescale = max(3, min(255, round(25_000_000 / (4096 * freq)) - 1))
            old = self._r(0x00)
            self._w(0x00, (old & 0x7F) | 0x10)
            self._w(0xFE, prescale)
            self._w(0x00, old & ~0x10 & 0xFF)
            time.sleep(0.005)
            self._w(0x00, (old & ~0x10 & 0xFF) | 0xA0)
            self._w(0x01, 0x04)

    def _w(self, reg, val):
        os.write(self.fd, bytes([reg, val & 0xFF]))

    def _r(self, reg):
        os.write(self.fd, bytes([reg]))
        return os.read(self.fd, 1)[0]

    def duty(self, ch, v):
        v = max(0.0, min(1.0, v))
        data = [0, 0x10, 0, 0] if v >= 1 else [0, 0, 0, 0x10] if v <= 0 else [0, 0, int(v * 4095) & 0xFF, int(v * 4095) >> 8]
        with self.lock:
            for i, d in enumerate(data):
                self._w(0x06 + 4 * ch + i, d)

    def pulse_us(self, ch, us):
        self.duty(ch, us / (1_000_000 / self.freq))


class SimPCA:
    def __init__(self):
        self.last = {}

    def duty(self, ch, v):
        self.last[ch] = round(max(0.0, min(1.0, v)), 3)

    def pulse_us(self, ch, us):
        self.duty(ch, us / 20000)


# ─────────────── GPIO 읽기 (핀 설정은 바꾸지 않음, 읽기만) ───────────────
class GpioReader:
    """가장 빠른 방법부터: /dev/gpiomem 직접(1초 수천 번) → pinctrl 명령 → raspi-gpio 명령"""

    def __init__(self, sim=False):
        self.sim = sim
        self.kind = "sim" if sim else None
        self.sim_line = 0.0
        self.sim_learn = None
        self.mm = None
        if sim:
            return
        cmd = None
        if shutil.which("pinctrl"):
            cmd, rx = ["pinctrl", "get", "0-27"], re.compile(r"^\s*(\d+):.*?\|\s*(hi|lo)", re.M)
        elif shutil.which("raspi-gpio"):
            cmd, rx = ["raspi-gpio", "get"], re.compile(r"GPIO (\d+): level=(\d)")
        self.cmd, self.rx = cmd, (rx if cmd else None)
        try:   # 빠른 방법 시도 후, 명령 결과와 같은지 확인하고 씀
            fd = os.open("/dev/gpiomem", os.O_RDONLY | os.O_SYNC)
            self.mm = mmap.mmap(fd, 4096, mmap.MAP_SHARED, mmap.PROT_READ)
            if cmd:
                a, b = self._read_mm(), self._read_cmd()
                diff = [p for p in a if p in b and a[p] != b[p]]
                if len(diff) > 2:
                    self.mm = None
            if self.mm is not None:
                self.kind = "gpiomem (빠름)"
        except Exception:
            self.mm = None
        if self.mm is None:
            if not cmd:
                raise RuntimeError("GPIO를 읽을 방법이 없음 (/dev/gpiomem, pinctrl, raspi-gpio 모두 없음)")
            self.kind = cmd[0] + " (느림)"

    def _read_mm(self):
        v = struct.unpack_from("<I", self.mm, 0x34)[0]      # GPLEV0: GPIO 0~31 현재 값
        return {p: (v >> p) & 1 for p in range(28) if p not in SKIP_PINS}

    def _read_cmd(self):
        out = subprocess.run(self.cmd, capture_output=True, text=True, timeout=2).stdout
        return {int(n): (1 if v in ("hi", "1") else 0) for n, v in self.rx.findall(out) if int(n) not in SKIP_PINS}

    def read(self):
        if self.sim:
            return self._sim()
        return self._read_mm() if self.mm is not None else self._read_cmd()

    def _sim(self):
        lv = {p: 1 for p in range(4, 28) if p not in SKIP_PINS}
        self.sim_line = 2.6 * math.sin(time.time() * 0.6)     # 가짜 선: 좌우로 천천히 왔다 갔다
        for i, p in enumerate((5, 6, 13, 19, 26)):
            if abs(W[i] - self.sim_line) < 0.7:
                lv[p] = 0
        if self.sim_learn is not None:
            lv[self.sim_learn] = int(time.time() * 4) % 2
        return lv


# ─────────────── AGV ───────────────
class AGV:
    def __init__(self, cfg, sim):
        self.cfg = cfg
        self.pca = SimPCA() if sim else PCA9685(cfg["i2c_bus"], cfg["pca_addr"], cfg["pwm_freq"])
        self.lock = threading.RLock()
        try:
            self.gpio = GpioReader(sim)
        except Exception as e:
            self.gpio = None
            print("  ※ GPIO를 읽을 수 없어 라인 트레이싱은 꺼짐:", e)
        # 상태
        self.steer_angle = None       # 서보에 마지막으로 보낸 실제 각도
        self.steer_deg = 0.0          # 가운데 기준 각도 (+ 오른쪽)
        self.motor_pct = 0.0
        self.manual_last = 0.0
        self.mode = "off"             # off / steer_only / run
        self.reason = "대기"
        self.alive = 0.0
        self.run_started = 0.0
        self.lost_steer = 0.0
        self.rev = None
        self.zone, self.zone_t, self.brake_until = "straight", 0.0, 0.0
        self.coast_t, self.moving_since, self.last_dir = None, None, 0
        self.xing, self.xing_n, self.xing_out = False, 0, 0.0   # 가로선 지나는 중 / 지금까지 만난 수 / 지나간 시각
        self.gap_since = None      # 선이 센서 사이 틈에 들어가 안 보이기 시작한 시각
        self.spd_k = 1.0           # 스스로 배우는 속도 (놓칠 뻔하면 줄임). 미는 시간을 줄여서 느려짐 → 힘(%)은 그대로라 멈추지 않음
        self.calm_t = 0.0
        self.gain = 1.0            # 스스로 배우는 꺾기 세기 (1.0 = 설정값 그대로)
        self.edge_acc = 0.0        # 핸들 끝까지 꺾고도 선이 끝에 머문 시간
        self.cross = []            # 선이 좌우로 넘어간 시각 (흔들림 감지)
        self.prev_side = 0
        self.levels = {}
        self.line = [None] * 5
        self.decision = {"why": "대기", "pos": None, "deg": 0.0, "speed": 0.0}
        self.loop_hz = 0.0
        self.history = collections.deque(maxlen=400)   # 0.05초마다 → 20초
        self.events = collections.deque(maxlen=60)
        self.fork_angle = None
        self.motor_test_until = 0.0
        self.stop_motors()
        threading.Thread(target=self._loop, daemon=True).start()

    # ── 기록 ──
    def event(self, text):
        self.events.append([round(time.time(), 2), text])
        print("  ·", text)

    # ── 서보·모터 ──
    def servo(self, ch, angle):
        c = self.cfg
        angle = max(0.0, min(180.0, float(angle)))
        self.pca.pulse_us(ch, c["servo_min_us"] + (c["servo_max_us"] - c["servo_min_us"]) * angle / 180.0)
        return angle

    def steer_to(self, deg):
        """가운데 기준 deg (+ 오른쪽, - 왼쪽). 꺾는 폭(steer_range)을 넘지 않음"""
        c = self.cfg
        lim = float(c["steer_range"])
        deg = max(-lim, min(lim, float(deg)))
        target = float(c["steer_center"]) + (-deg if c["steer_invert"] else deg)
        if self.steer_angle is None or abs(target - self.steer_angle) > 0.4:
            self.steer_angle = self.servo(c["steer_channel"], target)
        self.steer_deg = deg

    def motors(self, pct):
        """모터 출력 % (+ 앞, - 뒤)"""
        c = self.cfg
        v = max(-100.0, min(100.0, float(pct))) / 100.0
        for name in c["drive_motors"]:
            a, b = c["motors"][name]
            x = -v if c["invert"].get(name) else v
            self.pca.duty(a, x if x > 0 else 0)
            self.pca.duty(b, -x if x < 0 else 0)
        self.motor_pct = v * 100

    def brake_motors(self):
        """양쪽 핀 모두 켜기 = 짧은 브레이크 (바퀴를 잡음)"""
        for name in self.cfg["drive_motors"]:
            a, b = self.cfg["motors"][name]
            self.pca.duty(a, 1.0)
            self.pca.duty(b, 1.0)
        self.motor_pct = 0.0

    def stop_motors(self):
        for a, b in self.cfg["motors"].values():
            self.pca.duty(a, 0)
            self.pca.duty(b, 0)
        self.motor_pct = 0.0

    # ── 손 조종 ──
    def drive(self, throttle, steer):
        with self.lock:
            if self.mode != "off":
                self.set_mode("off", "손 조종으로 바꿈")
            self.manual_last = time.monotonic()
            self.steer_to(max(-1.0, min(1.0, steer)) * float(self.cfg["steer_range"]))
            self.motors(max(-1.0, min(1.0, throttle)) * float(self.cfg["max_speed"]))

    def stop(self, why="정지 버튼"):
        with self.lock:
            if self.mode != "off":
                self.set_mode("off", why)
            self.motor_test_until = 0
            self.stop_motors()

    # ── 라인 모드 ──
    def line_ready(self):
        c = self.cfg
        used = [p for p in c["line_pins"] if p is not None]
        return self.gpio is not None and len(used) >= 3 and all(str(p) in c["idle_levels"] for p in used)

    def set_mode(self, mode, why):
        with self.lock:
            old = self.mode
            if mode != "off" and not self.line_ready():
                return False, "센서를 3개 이상 찾고 '흰 바닥 기준 기록'을 먼저 하세요"
            self.mode, self.reason = mode, why
            if mode == "off":
                self.stop_motors()
                if old != "off":
                    self.event(f"정지 — {why}")
            else:
                self.alive = time.monotonic()
                self.run_started = time.monotonic()
                self.lost_since, self.last_pos, self.last_seen, self.lost_steer, self.rev = None, 0.0, None, 0.0, None
                self.i_term, self.prev_pos, self.d_f, self.ctl_t, self.target = 0.0, 0.0, 0.0, time.monotonic(), 0.0
                self.zone, self.zone_t, self.brake_until, self.gap_since = "straight", time.monotonic(), 0.0, None
                self.coast_t, self.moving_since, self.last_dir = None, None, 0
                self.xing, self.xing_n, self.xing_out = False, 0, 0.0
                self.event("조향만 시험 시작 (모터 꺼짐)" if mode == "steer_only" else "주행 시작")
            return True, None

    def read_line(self):
        c = self.cfg
        lv = self.gpio.read() if self.gpio else {}
        self.levels = lv
        out = []
        for p in c["line_pins"]:
            if p is None or p not in lv or str(p) not in c["idle_levels"]:
                out.append(None)
            else:
                out.append(lv[p] != c["idle_levels"][str(p)])   # 흰 바닥 값과 다르면 = 검정(선)
        return out

    def decide(self, line):
        """센서 → (조향 각도, 출력 %, 설명). 단순한 표 규칙"""
        lf = self.cfg["lf"]
        black = [i for i, v in enumerate(line) if v]
        used = [i for i, v in enumerate(line) if v is not None]
        if len(used) >= 3 and len(black) >= max(3, len(used) - 1):
            return "stopline", None, 0.0, 0.0, f"정지선 (센서 {len(black)}개가 검정)"
        if not black:
            return "lost", None, 0.0, 0.0, "선이 안 보임"
        pos = sum(W[i] for i in black) / len(black)
        seen = "·".join(NAMES[i] for i in black)
        where = "가운데" if abs(pos) < 0.25 else ("왼쪽" if pos < 0 else "오른쪽")
        return "line", pos, kp_only(pos, lf), 0.0, f"선이 {where} ({seen})"

    # ── 라인 주행 한 번 (1초 100번) ──
    def _pid(self, pos, now, lf):
        dt = max(0.001, min(0.1, now - self.ctl_t))
        lim = float(self.cfg["steer_range"])
        if pos == 0 or (pos > 0) != (self.prev_pos > 0) and self.prev_pos != 0:
            self.i_term *= max(0.0, 1 - 4 * dt)            # 가운데로 돌아오거나 반대로 넘어가면 I를 빠르게 줄임
        self.i_term = max(-lim, min(lim, self.i_term + float(lf["ki"]) * pos * dt))
        rate = (pos - self.prev_pos) / dt
        self.d_f += (rate - self.d_f) * min(1.0, dt / 0.08)  # 튀는 값 거르기
        p_ = float(lf["kp"]) * self.gain * pos
        d_ = float(lf["kd"]) * self.d_f * 0.1
        self.target = max(-lim, min(lim, p_ + self.i_term + d_))
        self.prev_pos = pos
        side = "가운데" if abs(pos) < 0.25 else ("왼쪽" if pos < 0 else "오른쪽")
        return f"선이 {side} (위치 {pos:+.1f}) → P {p_:+.0f}° + I {self.i_term:+.0f}° + D {d_:+.0f}° = 목표 {self.target:+.0f}° (꺾기 세기 ×{self.gain:.2f})"

    def _slower(self, now, lf, why):
        return      # 지게차 방식은 일정한 힘으로만 달려서 속도를 따로 줄이지 않음 (속도 = 화면의 '속도' 값)
        if not lf.get("auto", True):
            return
        old, self.spd_k = self.spd_k, max(0.35, self.spd_k * 0.8)
        self.calm_t = now
        if old != self.spd_k:
            self.event(f"{why} → 다음부터 더 천천히 (속도 ×{old:.2f} → ×{self.spd_k:.2f})")

    def _learn(self, kind, pos, now, lf, lim):
        """달리면서 스스로 맞추기: 흔들리면 덜 꺾고, 끝까지 꺾어도 못 돌면 미리 후진"""
        if not lf.get("auto", True) or kind != "line":
            return None
        dt = max(0.001, min(0.1, now - self.ctl_t))
        # 1) 흔들림: 선이 2초 안에 좌우로 3번 넘어가면 → 너무 많이 꺾는 것 → 세기 줄임
        side = 1 if pos >= 0.8 else -1 if pos <= -0.8 else 0
        if side and self.prev_side and side != self.prev_side:
            self.cross = [t for t in self.cross if now - t < 2.0] + [now]
            if len(self.cross) >= 3:
                old, self.gain = self.gain, max(0.4, self.gain * 0.85)
                self.cross = []
                self.event(f"좌우로 흔들림 → 너무 많이 꺾는 중 → 꺾기 세기 ×{old:.2f} → ×{self.gain:.2f}")
        if side:
            self.prev_side = side
        # 2) 핸들을 끝까지 꺾었는데도 선이 계속 바깥 끝에 있음 → 이 커브는 한 번에 못 돎
        at_edge = abs(pos) >= 1.75 and abs(self.steer_deg) >= lim - 2 and (self.steer_deg > 0) == (pos > 0)
        self.edge_acc = self.edge_acc + dt * (1 if self.motor_pct > 0 else 0) if at_edge else 0.0
        if self.edge_acc > float(lf.get("edge_give_up", 0.25)):
            self.edge_acc = 0.0
            old, self.gain = self.gain, min(2.0, self.gain * 1.15)
            return f"핸들을 끝까지 꺾어도 선이 바깥으로 빠져나감 → 놓치기 전에 미리 후진해서 각도 다시 잡기 (꺾기 세기 ×{old:.2f} → ×{self.gain:.2f})"
        return None

    def _drive_step(self, kind, pos, line, now, lf, why):
        lim = float(self.cfg["steer_range"]) or 1
        back_on, smart = lf.get("back_on", True), lf.get("back_smart", True)
        rv = self.rev
        speed = None                                   # None = 앞으로 (속도는 아래에서 계산)
        # ── 가로선 (교차점 / 끝 정지선) ──
        #  센서 4개 이상이 검정 = 가로로 지나가는 선. 바로 멈추지 않고 핸들 그대로 지나가 봄
        #   · 지나간 뒤 앞에 선이 이어지면 → 교차점 → 그대로 계속 (몇 번째 교차점에서 멈출지 정할 수 있음)
        #   · 지나간 뒤 앞에 선이 없으면   → 선이 끝나는 정지선 → 멈춤
        if kind == "stopline":
            if not self.xing:
                self.xing = True
                self.xing_n += 1
                self.event(f"가로선 {self.xing_n}번째 만남 → 핸들 그대로 지나가 봄")
            if rv is not None:                          # 후진 중이면 가운데 선으로 보고 계속
                kind, pos = "line", 0.0
            else:
                stop_at = int(float(lf.get("stop_at_cross", 0)))
                if stop_at and self.xing_n >= stop_at:
                    self.set_mode("off", f"{self.xing_n}번째 가로선에서 멈춤 (설정: {stop_at}번째)")
                    return why, 0.0, self.steer_deg
                why = f"가로선 {self.xing_n}번째 지나는 중 → 핸들 {self.target:+.0f}° 그대로"
                kind = "cross"
        elif self.xing:
            self.xing = False
            self.xing_out = now
            if kind == "line":
                self.event(f"가로선 {self.xing_n}번째 = 교차점 → 앞에 선 있음, 계속 감")
        if kind == "lost" and self.xing_out and now - self.xing_out < float(lf.get("end_check_s", 0.35)) and rv is None:
            # 가로선 바로 뒤에 선이 없음 → 좀 더 가 보고 그래도 없으면 끝 정지선
            why = f"가로선 지난 뒤 선이 안 보임 → 선이 끝나는지 확인 중"
            kind = "cross"
        if kind == "lost" and self.xing_out and rv is None and now - self.xing_out >= float(lf.get("end_check_s", 0.35)) \
                and now - self.xing_out < float(lf.get("end_check_s", 0.35)) + 0.1 and lf.get("stop_on_line", True):
            self.set_mode("off", f"선이 끝나는 정지선 도착 (가로선 {self.xing_n}번째 뒤에 선 없음)")
            return why, 0.0, self.steer_deg
        if kind == "line" and self.xing_out and now - self.xing_out > 0.5:
            self.xing_out = 0.0
        if kind == "line":
            self.last_pos = pos
            self.last_seen = [i for i, v in enumerate(line) if v]
        last = "·".join(NAMES[i] for i in (self.last_seen or [])) or "없음"

        # 센서 사이 틈: 센서 간격(2~3cm)이 테이프(약 1.9cm)보다 넓어서, 선이 센서 사이에 오면 아무도 못 봄
        #  → 바깥 끝 센서에서 사라진 게 아니면 '놓침'이 아니라 '틈'. 핸들 그대로 조금 더 가 보면 옆 센서가 다시 봄
        gap = False
        if kind == "line":
            self.gap_since = None
        elif kind == "lost" and rv is None and abs(self.last_pos) < 1.8:
            if self.gap_since is None:
                self.gap_since = now
            if now - self.gap_since < float(lf.get("gap_s", 0.8)):
                gap = True
        if gap:
            why = f"선이 센서 사이 틈에 있음 (마지막 위치 {self.last_pos:+.1f}) → 핸들 {self.target:+.0f}° 그대로 조금 더 가 봄"
        if rv is None and back_on and not gap:
            msg = self._learn(kind, pos, now, lf, lim)
            if msg:
                side = 1 if pos > 0 else -1
                rv = self.rev = {"ph": "stop1", "t": now, "start": now, "side": side, "steer0": self.steer_deg}
                self.event(msg)
                self._slower(now, lf, "커브를 못 돎")
        if rv is None and kind == "lost" and back_on and not gap:
            side = 1 if self.last_pos > 0 else -1 if self.last_pos < 0 else 0
            rv = self.rev = {"ph": "stop1", "t": now, "start": now, "side": side, "steer0": self.steer_deg}
            self.event(f"선 놓침 (마지막 센서 {last}) → 멈추고 후진 준비")
            self._slower(now, lf, "선을 놓침")

        if rv is not None:
            el = now - rv["start"]
            back_deg = min(lim, float(lf.get("back_deg", 30)))
            if el > float(lf["back_s"]) + 0.8:
                self.rev = None
                self.set_mode("off", f"후진 {el:.1f}초 해도 선을 못 맞춤 · 마지막으로 본 센서: {last}")
                return why, 0.0, self.steer_deg
            if rv["ph"] == "stop1":
                # 멈춘 채로 핸들부터 돌림 (주차할 때처럼)
                if not smart:
                    self.target = rv["steer0"]
                    how = f"놓친 순간 각도 {rv['steer0']:+.0f}° 그대로"
                elif rv["side"] == 0:
                    self.target = 0.0
                    how = "선이 앞에서 끊김 → 똑바로"
                else:
                    self.target = -rv["side"] * back_deg
                    how = f"선이 {'오른쪽' if rv['side'] > 0 else '왼쪽'}에 있었음 → 후진할 땐 반대로 {'왼쪽' if rv['side'] > 0 else '오른쪽'} {back_deg:.0f}°"
                why = f"① 멈춤 · 핸들 돌리는 중 ({how})"
                speed = 0.0
                if now - rv["t"] > 0.4 or (now - rv["t"] > 0.15 and abs(self.steer_deg - self.target) < 3):
                    rv["ph"], rv["t"] = "back", now
            elif rv["ph"] == "back":
                speed = -float(lf["back_speed"])
                if kind == "line" and not smart:
                    rv["ph"], rv["t"] = "stop2", now
                elif kind == "line":
                    # 후진 중엔 앞바퀴를 반대로: 선이 오른쪽이면 왼쪽으로 꺾어야 센서가 오른쪽으로 감
                    self.target = max(-lim, min(lim, -float(lf.get("back_kp", 15)) * pos))
                    why = f"② 후진하며 선 맞추는 중 · 선 위치 {pos:+.1f} → 핸들 {self.target:+.0f}° (후진이라 반대로)"
                    if abs(pos) <= float(lf.get("back_ok", 0.5)):
                        rv["ph"], rv["t"] = "stop2", now
                else:
                    why = f"② 후진하며 선 찾는 중 ({now - rv['t']:.1f}초) · 핸들 {self.target:+.0f}°"
            if rv["ph"] == "stop2":
                # 다시 멈추고, 앞으로 갈 각도로 핸들을 미리 돌림
                p0 = pos if kind == "line" else 0.0
                extra = rv["side"] * float(lf.get("back_extra", 15)) if smart else 0.0   # 아까 놓친 쪽으로 미리 더 꺾기
                self.target = max(-lim, min(lim, float(lf["kp"]) * p0 + extra))
                why = f"③ 선 맞춤 → 멈춰서 전진 각도 {self.target:+.0f}°로 핸들 돌리는 중"
                speed = 0.0
                if now - rv["t"] > 0.4 or (now - rv["t"] > 0.15 and abs(self.steer_deg - self.target) < 3):
                    self.event(f"후진으로 선 다시 맞춤 ({el:.1f}초) → 전진")
                    self.rev = None
                    self.i_term, self.d_f, self.prev_pos = extra, 0.0, p0
                    self.run_started = now
            if self.rev is not None:
                self.lost_since = None
        elif kind == "line":
            self.lost_since = None
            why = self._pid(pos, now, lf)
            edge = float(lf.get("edge_pos", 1.5))
            if edge > 0 and abs(pos) >= edge:
                # 선이 바깥쪽 센서까지 감 = 커브 → 핸들 끝까지 (사람도 커브에선 핸들을 확 돌림)
                full = min(lim, lim * self.gain)
                self.target = full if pos > 0 else -full
                self.i_term = max(-lim, min(lim, self.i_term + (lim * 0.3 if pos > 0 else -lim * 0.3) * 0.01))
                why = f"선이 {'오른쪽' if pos > 0 else '왼쪽'} 끝 쪽 (위치 {pos:+.1f}) = 커브 → 핸들 끝까지 {self.target:+.0f}°"
            gap = abs(self.target - self.steer_deg)
            if float(lf.get("steer_wait", 22)) > 0 and gap > float(lf.get("steer_wait", 22)):
                speed = 0.0          # 핸들이 다 돌 때까지 기다림 (돌리면서 가면 선을 지나쳐 버림)
                why += f" · 핸들 다 돌 때까지 멈춤 (남은 {gap:.0f}°)"
        elif kind == "cross":
            pass                                      # 핸들·속도 그대로 지나감
        elif kind == "lost" and gap:
            pass                                      # 핸들·속도 그대로 (아래에서 보통 전진)
        elif kind == "lost":
            if self.lost_since is None:
                self.lost_since = now
            lost_for = now - self.lost_since
            if lost_for > float(lf["lost_s"]):
                self.set_mode("off", f"선을 놓침 ({lost_for:.1f}초) · 마지막으로 본 센서: {last} · 그때 조향 {self.steer_deg:+.0f}°")
                return why, 0.0, self.steer_deg
            side = 1 if self.last_pos > 0 else -1 if self.last_pos < 0 else 0
            self.target = side * float(lf["lost_deg"])
            why = f"선이 안 보임 → 마지막으로 본 {'오른쪽' if side > 0 else '왼쪽' if side < 0 else '앞'}으로 {abs(self.target):.0f}° 꺾으며 찾는 중 ({lost_for:.1f}초)"
            speed = float(lf["lost_speed"])

        # 앞바퀴는 목표 각도를 향해 초당 slew° 이하로 부드럽게
        dt = max(0.001, min(0.1, now - self.ctl_t))
        step = float(lf["slew"]) * dt
        cur = self.steer_deg
        self.steer_to(cur + max(-step, min(step, self.target - cur)))
        deg = self.steer_deg
        if speed is None:   # 많이 꺾을수록 커브 속도 쪽으로
            k_ = min(1.0, abs(deg) / max(10.0, lim * 0.6))
            speed = float(lf["speed_straight"]) + (float(lf["speed_curve"]) - float(lf["speed_straight"])) * k_
        if self.mode != "run":
            self.stop_motors()
            return why + f" · 바퀴 {deg:+.0f}° (모터 꺼짐)", speed, deg
        # ── 지게차 안전 운전 ──
        #  · 낮은 힘(속도 %)으로 일정하게 계속 → 모터는 같은 힘이면 일정한 속도 이상 안 빨라짐
        #  · 멈춰 있다가 출발할 때만 잠깐(0.3초) 조금 더 센 힘 → 굴러가면 바로 원래 힘으로 (급출발 X)
        #  · 핸들을 크게 꺾어야 하면 브레이크 없이 힘을 빼서 스르르 멈춤 → 다 꺾고 다시 부드럽게 출발
        #  · 브레이크는 완전히 멈춘 뒤 '고정'용으로만 (팔레트가 쏠리지 않게)
        kick = float(lf.get("kick", 6))
        kick_s = float(lf.get("kick_s", 0.15))
        if speed == 0:
            if self.motor_pct != 0 and self.coast_t is None:
                self.coast_t = now                     # 힘 빼기 시작
            stopped = self.coast_t is not None and now - self.coast_t > float(lf.get("coast_s", 0.4))
            # 스르르 멈추는 중인데 선이 바깥 끝까지 갔거나 안 보이면 → 더 굴러가면 놓치니까 바로 브레이크
            #   (지게차 속도가 느려서 브레이크를 걸어도 크게 덜컹하지 않음)
            urgent = kind == "lost" or abs(self.last_pos) >= 1.75
            if urgent and not stopped and self.coast_t is not None:
                self.brake_motors()
                why += f" · 바퀴 {deg:+.0f}° · 선이 끝에 걸려서 바로 브레이크"
            elif stopped or self.motor_pct == 0 and self.coast_t is None:
                self.brake_motors()                     # 다 섰으면 제자리 고정
                why += f" · 바퀴 {deg:+.0f}° · 멈춰 있음"
            else:
                self.stop_motors()                      # 힘만 빼서 스르르
                why += f" · 바퀴 {deg:+.0f}° · 힘 빼서 천천히 멈추는 중"
            self.moving_since = None
            self.last_dir = 0
        else:
            d = 1 if speed > 0 else -1
            if self.moving_since is None or self.last_dir != d:
                self.moving_since, self.last_dir = now, d
            self.coast_t = None
            t_ = now - self.moving_since
            base = abs(speed)
            if t_ < kick_s * 2:                        # 출발: 살살 올렸다가(kick_s) → 같은 시간 동안 살살 내려서 원래 힘으로
                k_ = t_ / kick_s if t_ < kick_s else 2 - t_ / kick_s
                out = base + kick * max(0.0, min(1.0, k_))
                phase = "출발"
            else:
                out = base
                phase = "일정 속도"
            self.motors(d * out)
            label = "후진 " if d < 0 else ""
            why += f" · 바퀴 {deg:+.0f}° · {label}{phase} (힘 {out:.0f}%)"
        return why, speed, deg

    def _loop(self):
        n, t0, k = 0, time.monotonic(), 0
        while True:
            t_start = time.monotonic()
            try:
                line = self.read_line() if self.gpio else [None] * 5
            except Exception as e:
                line = [None] * 5
                if self.mode != "off":
                    self.set_mode("off", f"센서 읽기 오류: {e}")
            self.line = line
            kind, pos, deg, speed, why = self.decide(line)
            lf = self.cfg["lf"]
            with self.lock:
                now = time.monotonic()
                if self.mode != "off":
                    if now - self.alive > 1.5:
                        self.set_mode("off", "화면 연결 끊김 (1.5초)")
                    else:
                        why, speed, deg = self._drive_step(kind, pos, line, now, lf, why)
                    self.ctl_t = now
                else:
                    # 손 조종 안전장치·모터 시험 끝
                    if self.motor_pct and self.motor_test_until and now > self.motor_test_until:
                        self.motor_test_until = 0
                        self.stop_motors()
                        self.event("모터 시험 끝")
                    elif self.motor_pct and not self.motor_test_until and now - self.manual_last > float(self.cfg["deadman_s"]):
                        self.stop_motors()
                        self.event("손 조종 신호 끊김 → 정지")
                    if kind == "line":
                        why = f"대기 · {why} → 지금 켜면 P만으로 {deg:+.0f}°부터 시작"
                    elif kind == "lost":
                        why = "대기 · 선이 안 보임"
                    else:
                        why = "대기 · " + why
                self.decision = {"why": why, "pos": pos, "deg": round(deg, 1), "speed": round(speed, 1), "kind": kind}
            # 기록 (0.05초마다)
            k += 1
            if not self.history or t_start - self._hist_t >= 0.05:
                self._hist_t = t_start
                self.history.append([round(time.time(), 2), [None if v is None else int(v) for v in line],
                                     round(self.steer_deg, 1), round(self.motor_pct, 1), {"off": 0, "steer_only": 1, "run": 2}[self.mode]])
            n += 1
            if t_start - t0 >= 1.0:
                self.loop_hz, n, t0 = n / (t_start - t0), 0, t_start
            time.sleep(max(0.0, 0.01 - (time.monotonic() - t_start)))   # 목표 1초 100번

    _hist_t = 0.0

    # ── 센서 찾기 ──
    def learn(self, secs=4.0):
        counts, prev = {}, None
        end = time.monotonic() + secs
        while time.monotonic() < end:
            lv = self.gpio.read()
            if prev:
                for p, v in lv.items():
                    if p in prev and prev[p] != v:
                        counts[p] = counts.get(p, 0) + 1
            prev = lv
            time.sleep(0.02)
        top = sorted(counts.items(), key=lambda kv: -kv[1])
        return (top[0][0] if top and top[0][1] >= 2 else None), dict(top[:5])

    def record_idle(self):
        lv = self.gpio.read()
        if self.gpio.sim:
            lv = {p: 1 for p in lv}
        c = self.cfg
        c["idle_levels"] = {str(p): lv[p] for p in c["line_pins"] if p is not None and p in lv}
        save_config(c)
        return c["idle_levels"]

    # ── 포크 ──
    def fork(self, delta):
        c = self.cfg
        if c["fork_channel"] is None or c["fork_min"] is None or c["fork_max"] is None:
            return None
        with self.lock:
            cur = self.fork_angle if self.fork_angle is not None else float(c["fork_start"] or c["fork_min"])
            self.fork_angle = self.servo(c["fork_channel"], max(c["fork_min"], min(c["fork_max"], cur + delta)))
            return self.fork_angle

    def status(self):
        c = self.cfg
        return {
            "mode": self.mode, "reason": self.reason, "ready": self.line_ready(),
            "reader": self.gpio.kind if self.gpio else None, "loop_hz": round(self.loop_hz),
            "sensors": [{"slot": i, "name": NAMES[i], "pin": p, "raw": self.levels.get(p) if p is not None else None,
                         "idle": c["idle_levels"].get(str(p)) if p is not None else None, "black": self.line[i]}
                        for i, p in enumerate(c["line_pins"])],
            "xing_n": self.xing_n, "gain": round(self.gain, 2), "spd_k": round(self.spd_k, 2), "decision": self.decision, "steer_deg": round(self.steer_deg, 1), "steer_angle": self.steer_angle,
            "motor_pct": round(self.motor_pct, 1), "fork_angle": self.fork_angle, "config": c,
        }


# ─────────────── 웹 ───────────────
PAGE = HERE / "agv_remote.html"


def make_handler(agv: AGV):
    class H(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, *a):
            pass

        def _json(self, obj, code=200):
            body = json.dumps(obj, ensure_ascii=False).encode()
            self.send_response(code)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Cache-Control", "no-store")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def _body(self):
            n = int(self.headers.get("Content-Length") or 0)
            try:
                return json.loads(self.rfile.read(n) or b"{}")
            except Exception:
                return {}

        def do_GET(self):
            if self.path in ("/", "/index.html", "/manual"):
                body = PAGE.read_bytes()
                self.send_response(200)
                self.send_header("Content-Type", "text/html; charset=utf-8")
                self.send_header("Cache-Control", "no-store")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
            elif self.path == "/api/status":
                self._json(agv.status())
            elif self.path == "/api/history":
                self._json({"hist": list(agv.history), "events": list(agv.events)[::-1]})
            else:
                self._json({"error": "not found"}, 404)

        def do_POST(self):
            b, c, lf = self._body(), agv.cfg, agv.cfg["lf"]
            p = self.path
            if p == "/api/mode":
                ok, msg = agv.set_mode(b.get("mode", "off"), b.get("why", "정지 버튼"))
                self._json({"ok": ok, "msg": msg})
            elif p == "/api/alive":
                agv.alive = time.monotonic()
                self._json({"ok": True, "mode": agv.mode})
            elif p == "/api/drive":
                agv.drive(float(b.get("throttle", 0)), float(b.get("steer", 0)))
                self._json({"ok": True})
            elif p == "/api/stop":
                agv.stop(b.get("why", "정지 버튼"))
                self._json({"ok": True})
            elif p == "/api/learn":
                slot = int(b.get("slot"))
                if agv.gpio is None:
                    return self._json({"ok": False, "msg": "GPIO를 읽을 수 없음"})
                if agv.gpio.sim:
                    agv.gpio.sim_learn = (5, 6, 13, 19, 26)[slot]
                pin, counts = agv.learn()
                if agv.gpio.sim:
                    agv.gpio.sim_learn = None
                if pin is None:
                    return self._json({"ok": False, "counts": counts, "msg": "바뀐 핀이 없어요. 테이프를 눈 바로 밑(1cm)에서 여러 번 댔다 뗐다 해 주세요"})
                other = [i for i, q in enumerate(c["line_pins"]) if q == pin and i != slot]
                if other:
                    return self._json({"ok": False, "counts": counts,
                                       "msg": f"GPIO {pin}는 이미 '{NAMES[other[0]]}'에 쓰고 있어요 → 옆 눈이 같이 반응했거나, 이 눈은 연결이 안 된 것 같아요"})
                c["line_pins"][slot] = pin
                save_config(c)
                self._json({"ok": True, "pin": pin, "counts": counts})
            elif p == "/api/clear_slot":
                c["line_pins"][int(b.get("slot"))] = None
                save_config(c)
                self._json({"ok": True})
            elif p == "/api/idle":
                self._json({"ok": True, "idle": agv.record_idle()})
            elif p == "/api/swap_lr":
                c["line_pins"] = list(reversed(c["line_pins"]))
                save_config(c)
                agv.event("왼쪽·오른쪽 센서 바꿈")
                self._json({"ok": True})
            elif p == "/api/lf_reset":        # 주행 설정을 처음 값으로
                c["lf"] = json.loads(json.dumps(DEFAULT_CONFIG["lf"]))
                agv.gain = 1.0
                save_config(c)
                agv.event("주행 설정을 처음 값으로 되돌림")
                self._json({"ok": True, "lf": c["lf"]})
            elif p == "/api/lf":
                for k, v in b.items():
                    if k in lf:
                        lf[k] = bool(v) if isinstance(lf[k], bool) else float(v)
                save_config(c)
                self._json({"ok": True, "lf": lf})
            elif p == "/api/cfg":
                for k in ("steer_center", "steer_range", "steer_invert", "max_speed", "invert", "drive_motors",
                          "fork_channel", "fork_min", "fork_max", "fork_start"):
                    if k in b:
                        c[k] = b[k]
                c["steer_range"] = max(5.0, min(80.0, float(c["steer_range"])))
                c["max_speed"] = max(10.0, min(100.0, float(c["max_speed"])))
                for k in ("fork_min", "fork_max", "fork_start"):
                    if c.get(k) is not None:
                        c[k] = max(0.0, min(180.0, float(c[k])))
                save_config(c)
                agv.steer_angle = None
                self._json({"ok": True, "config": c})
            elif p == "/api/steer_test":      # 가운데 기준 deg로 꺾어 보기 (모터 안 돎)
                agv.stop("조향 시험")
                agv.steer_to(float(b.get("deg", 0)))
                self._json({"ok": True, "deg": agv.steer_deg, "angle": agv.steer_angle})
            elif p == "/api/steer_raw":       # 서보 각도를 직접 (가운데 맞추기용)
                agv.stop("조향 시험")
                agv.steer_angle = agv.servo(c["steer_channel"], float(b.get("angle", 90)))
                self._json({"ok": True, "angle": agv.steer_angle})
            elif p == "/api/motor_test":      # 출력 %로 정해진 시간 직진 → 최소 출발 출력 찾기
                agv.stop("모터 시험")
                pct, secs = float(b.get("pct", 30)), min(3.0, float(b.get("secs", 1.0)))
                with agv.lock:
                    agv.steer_to(0)
                    agv.motors(pct)
                    agv.motor_test_until = time.monotonic() + secs
                agv.event(f"모터 시험: 출력 {pct:.0f}% · {secs:.1f}초 직진")
                self._json({"ok": True})
            elif p == "/api/circle_test":     # 핸들 끝까지 꺾고 천천히 → 바닥에 그려지는 원 = 이 차가 돌 수 있는 가장 작은 원
                agv.stop("회전 시험")
                d = 1 if float(b.get("dir", 1)) > 0 else -1
                pct, secs = float(b.get("pct", 30)), min(5.0, float(b.get("secs", 3.0)))
                with agv.lock:
                    agv.steer_to(d * float(c["steer_range"]))
                time.sleep(0.4)                  # 핸들이 다 돌고 나서 출발
                with agv.lock:
                    agv.motors(pct)
                    agv.motor_test_until = time.monotonic() + secs
                agv.event(f"회전 시험: 핸들 {'오른쪽' if d > 0 else '왼쪽'} 끝({d * float(c['steer_range']):+.0f}°) · 출력 {pct:.0f}% · {secs:.0f}초")
                self._json({"ok": True})
            elif p == "/api/fork":
                a = agv.fork(float(b.get("delta", 0)))
                self._json({"ok": a is not None, "angle": a, "msg": None if a is not None else "포크 최소·최대 각도를 먼저 넣으세요"})
            else:
                self._json({"error": "not found"}, 404)
    return H


def main():
    ap = argparse.ArgumentParser(description="AGV 라인 트레이싱 + 손 조종")
    ap.add_argument("--port", type=int, default=8000)
    ap.add_argument("--sim", action="store_true")
    a = ap.parse_args()
    cfg = load_config()
    try:
        agv = AGV(cfg, a.sim)
    except FileNotFoundError:
        print("I2C 장치가 없습니다 → sudo raspi-config → Interface Options → I2C 켜기"); return
    except PermissionError:
        print("I2C 권한이 없습니다 → sudo adduser pi i2c 후 다시 로그인"); return
    except OSError as e:
        print(f"모터 칩(0x{cfg['pca_addr']:02x})과 통신 실패: {e} → 배터리 스위치·보드 연결 확인"); return

    def _bye(signum, frame):
        raise KeyboardInterrupt
    for sig in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(sig, _bye)
    srv = ThreadingHTTPServer(("0.0.0.0", a.port), make_handler(agv))
    print(f"AGV 시작 → 브라우저 http://<AGV 주소>:{a.port}   (끝내기: Ctrl+C 또는 창 닫기)")
    print(f"  센서 읽기 방식: {agv.gpio.kind if agv.gpio else '없음'}")
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        agv.stop_motors()
        print("모터 정지하고 끝냄")


if __name__ == "__main__":
    main()
