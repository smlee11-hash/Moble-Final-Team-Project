"""Windows CAM1 C++ 검사 순서 모듈을 호출한다."""
from __future__ import annotations

import ctypes
from enum import IntEnum, IntFlag
from pathlib import Path
import weakref


_DLL = Path(__file__).resolve().parents[1] / "cpp_pass_lab" / "build" / "cam1_pass.dll"


class DiscView(IntEnum):
    EMPTY = 0
    PARTIAL = 1
    FULL = 2


class PassDecision(IntFlag):
    STARTED = 1 << 0
    COLLECT = 1 << 1
    OCCUPIED = 1 << 2
    HANDLED = 1 << 3
    READY = 1 << 4
    CAPTURE_TIMEOUT = 1 << 5
    CAMERA_STALE = 1 << 6


class CppPassController:
    def __init__(self, frames_per_pass: int, exit_frames: int, capture_s: float, stale_s: float):
        try:
            self._dll = ctypes.CDLL(str(_DLL))
            self._dll.cam1_pass_create.argtypes = [ctypes.c_int, ctypes.c_int, ctypes.c_double, ctypes.c_double]
            self._dll.cam1_pass_create.restype = ctypes.c_void_p
            self._dll.cam1_pass_destroy.argtypes = [ctypes.c_void_p]
            self._dll.cam1_pass_destroy.restype = None
            self._dll.cam1_pass_reset.argtypes = [ctypes.c_void_p]
            self._dll.cam1_pass_reset.restype = None
            self._dll.cam1_pass_complete.argtypes = [ctypes.c_void_p]
            self._dll.cam1_pass_complete.restype = None
            self._dll.cam1_pass_frame.argtypes = [
                ctypes.c_void_p, ctypes.c_int64, ctypes.c_double, ctypes.c_int, ctypes.c_int,
            ]
            self._dll.cam1_pass_frame.restype = ctypes.c_uint32
            self._dll.cam1_pass_tick.argtypes = [ctypes.c_void_p, ctypes.c_double]
            self._dll.cam1_pass_tick.restype = ctypes.c_uint32
        except (OSError, AttributeError) as exc:
            raise OSError(f"C++ 검사 순서 DLL을 열 수 없습니다. inspection/cpp_pass_lab/build.bat를 실행하세요. ({exc})") from exc

        self._handle = self._dll.cam1_pass_create(frames_per_pass, exit_frames, capture_s * 1000, stale_s * 1000)
        if not self._handle:
            raise ValueError("C++ 검사 순서 초기화 실패. 프레임 수와 시간 제한은 0보다 커야 합니다.")
        weakref.finalize(self, self._dll.cam1_pass_destroy, self._handle)

    def reset(self) -> None:
        self._dll.cam1_pass_reset(self._handle)

    def complete(self) -> None:
        self._dll.cam1_pass_complete(self._handle)

    def on_frame(self, index: int, received_at: float, view: DiscView, *, allow_start: bool) -> PassDecision:
        return PassDecision(self._dll.cam1_pass_frame(self._handle, index, received_at * 1000, view, allow_start))

    def on_tick(self, now: float) -> PassDecision:
        return PassDecision(self._dll.cam1_pass_tick(self._handle, now * 1000))
