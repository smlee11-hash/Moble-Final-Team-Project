#!/usr/bin/env python3
"""AGV 탱크식 · 경로 v4(H자) 시험판 · 2026-11-28 (agv_tank.py에서 갈라져 나옴)

경로 v4 (방향검토 [4], 11-28 조민경 결정)
  - 세로선 2개(간격 LANE_GAP_CM). 왼쪽 선 위 끝 A, 오른쪽 선 위 끝 B
  - A·B 정지선에서 CROSS_FROM_DOCK_CM 아래에 두 선을 잇는 가로선
  - 왼쪽 선: 왼쪽 곁가지 S1, 아래 끝 OUT1 / 오른쪽 선: 오른쪽 곁가지 S2, 아래 끝 OUT2 (11-30: 팀 MES 이름 S1·S2 그대로)
  - 모든 스테이션 끝에 굵은 정지선. 포크가 앞이라 모든 스테이션에 앞으로 들어감

대기 위치 (11-30 조민경 결정 · 도크 안 대기 폐기)
  XA = 왼쪽 선 가로선 십자(회전 중심), 북쪽(A)을 봄 = A 앞 / XB = 오른쪽 선 가로선 십자, 북쪽(B)을 봄 = B 앞

교체 1회 (X = 교체할 도크, Y = 다른 도크)
  (기본: X 앞 대기) 포크 아래로 → 북쪽 따라가기 → X 정지선(11111)  / (예외: Y 앞 대기) 90° → 가로선 건너기 → 90° 북쪽 → X 정지선
  → X 들기 → X에서 나오기(R 후진·180°) → 같은 쪽 OUT 내리기 → OUT에서 나오기 → 같은 쪽 S 갈림에서 90°
  → S 들기 → S 나오기(세로선 11111까지 후진·D 전진·90°) → X 내리기 → X에서 나오기(R 후진·180°)
  → 남쪽 따라가기 → X쪽 가로선 십자에서 D 전진 (여기서 DONE · 잠정) → 90° → 가로선 건너기 → Y쪽 십자 D 전진 → 90° 북쪽 → Y 앞 대기
  각 구간의 ev_start·ev_end = 연동_MQTT_v4.md의 agv/event 이름 (아직 MQTT 발행 안 함, agv_events에 기록만)

판정 규칙 (센서 5개: 왼→오 L·s1·s2·s3·R. 기판 눈 간격 1.23 cm, L·R은 s2에서 양쪽으로 약 4.4 cm)
  직선 가운데는 01110, 표식은 L·R까지 검정인 11111로 셈
  1) 11111 = 표식(갈림길 십자·정지선·수직선). 셀 수 있는 건 11111뿐(PATTERN_N 연속 1건), 무엇인지는 구간 계획 순서로 구분
     (12-03) 표식마다 교차점 번호 J1~J8(JUNCTIONS)과 동작(통과/정지/회전 준비). 통과 교차점은 11111에 들어간 때부터
     센 뒤 RELEASE_N틱 + PASS_CM까지 반응 안 함: 들어가기 직전 보정 유지, last_pos 안 지움, 11100·01110·10000·00000으로 조향 안 함.
     통과 끝 뒤 00000이면 들어가기 직전 쪽으로 꺾기. 정지·회전 준비 교차점은 예전 그대로(11111 위 보정 없이 직진)
   2) 평상시 01110·00100은 직진. 01100·00110은 처음 3틱 직진하고 치우침이 계속되면 약하게 보정. 01000·00010은 즉시 보정.
  3) L 또는 R이 검정인 11111 이외 패턴은 세지 않음. 기판에 검정이 있으면 기판 위치로 보정.
     기판이 모두 흰색이면 L만 검정(10000)은 −2, R만 검정(00001)은 +2, 둘 다 검정(10001)은 0.
  4) 00000 = 선 놓침. (12-03) 따라가기(앞으로)는 1단계 꺾기: 멈추지 않고 마지막으로 선을 본 쪽으로 꺾으며 전진
     (안쪽 바퀴 0·바깥쪽 주행 출력, 마지막 쪽을 모르면 직진). 거리·시간 상한(LOST_MAX_CM·lost_stop_s) 안에
     ON_LINE FOUND_N틱이면 따라가기 이어서. 후진·정렬 전진은 상한 안에서 마지막 위치로 계속 보정(예전 그대로).
     s1~L·s3~R 사이(약 3.2 cm)에서 잠깐 00000이 나오면 이 상한 안에서 넘어감
  (정렬 전진·후진 거리는 고정 시간 대신 D_CM·R_CM과 CM_PER_SEC(출력별 속도)로 계산)

(12-03 회전 개선 17항) 제자리 회전 = 벗어남(s2 흰색 CLEAR_N) → 새 선 후보(s2 검정·L 흰색 + 원본 s2 검정) → FOUND_N틱 확정 →
  선 수 +1 → TURN_N_LINE(1)이면 정지 → TURN_STOP_WAIT_S 뒤 TURN_STOP_CHECK_S 정지 확인 → (회전 정렬 패턴 밖이면 맞춤 → 정지 확인).
  첫 정지 뒤 다음이 따라가기면 킥 없이 전진한다. 안쪽 센서로 선을 확인하면 저속으로 따라가고, s2 감지가 이어지면 평상시 출력으로 돌아간다.
  후보가 확정 전에 사라지거나 상한 시간(turn_max_s_90/_180)·회전 1건 6초(TURN_RUN_MAX_S)·맞춤 한계를 넘으면 정지·실패(되돌아 찾기 없음).
  자동 회전(회전·맞춤·좌우 찾기)은 출발 킥 없이 회전 상한 min(turn_cap_pct, turn_cap_limit, 70). 정지 쓰기 실패는 fault + 실패
(12-02) 선 놓침은 바로 실패하지 않고 한계 안에서 찾음: (회전 되돌아 찾기는 12-03 없앰)
  따라가기 중 00000 → (12-03) 1단계 꺾기 → 한계 넘으면 2단계 정지 뒤 좌우 찾기(SEARCH_SWEEP_DEG, 구간당 SEARCH_TRIES번,
  찾은 뒤 선을 놓치지 않고 SEARCH_RESET_CM 따라가면 횟수 0으로). 후진·정렬 전진은 찾기 없이 바로 실패
  (12-03 3차 실물) 교차점 통과 끝 뒤 SEARCH_NEAR_CM 안에서 놓치면 좌우 찾기 ±SEARCH_NEAR_DEG(가로선 안 잡게) ·
  회전 끝 맞춤(01110 아니면 선 쪽으로 더 돎, 12-03부터 못 맞추면 정지·실패) · 회전 직후 kp × SETTLE_KP_MULT ·
  회전 초당 각도 좌우 분리 TURN_DEG_PER_S_L·_R(설정 turn_deg_per_s_l·_r) ·
실패 (회전 실패, 선 놓침·좌우 찾기 실패, 표식 누락·초과·순서 불일치, 구간 거리·시간 상한)
  → 4모터 정지, 포크·다음 단계 막음, 마지막 구간·센서 패턴·원인 기록·화면 표시
  → 화면 '실패 확인'(현장에서 자세·팔레트 확인 뒤) 전에는 새 작업·포크 시험 막음

안전 (agv_tank.py와 같음)
  - 모든 구동은 Hardware.drive() 하나를 지나며 최종 출력 상한(pwm_max_pct, 50% 이하)을 적용
  - ports_confirmed가 false면 작업·손 조종 주행을 막고 '좌·우 한쪽씩 시험'·'바퀴 하나씩 시험'(100% 이하, 이것만 주행 상한과 별개)만 허용
  - (12-02) wheel_invert {LF,RF,LR,RR}: 바퀴 단위 방향 뒤집기(left/right_invert 위에 한 번 더). '바퀴 하나씩 시험'으로 확인
  - 시작 때 IN 채널 중복·HAT 모터 채널 겹침·포크 채널 충돌을 검사해 문제가 있으면 구동하지 않음
  - (12-02) L298N 두 입력이 같으면 00·11 모두 급정지(EN 켜짐 기준). 자유 회전은 EN을 끌 때만(이 차는 EN 점퍼라 없음)
  - (12-02 Codex 점검) 정지는 한 채널 쓰기가 실패해도 8채널 모두 끄기 시도, 정지 요청은 출력 쓰기 전에 작업을 먼저 비활성으로.
    정지할 때마다 정지 번호(stop_seq)를 올리고 그 전 번호로 온 손 조종·시험 요청은 무시. 센서 읽기가 멈추면(SENSOR_STALE_S) 센서 오류로 정지
  - (12-02) L298N 2개, l298_mode로 고름 (정지·제동은 두 모드 모두 8채널):
    "mirror"(기본, 12-02 확정 배선: 보드 1 = 앞바퀴 2개, 보드 2 = 뒷바퀴 2개) = 두 보드 모두 IN1·IN2 왼쪽 전진·후진,
      IN3·IN4 오른쪽 전진·후진, 같은 값을 같은 틱에
    "side"(옵션) = 보드 하나 = 한 쪽 바퀴 2개. board1_side 쪽은 보드 1(l298_in), 반대쪽은 보드 2(l298_in_b),
      그 보드의 IN1·IN3 = 전진, IN2·IN4 = 후진
    l298_in_b = []이면 모드와 관계없이 예전(보드 1개) 동작.
    보드 2 채널 12~15는 HAT M1·M2 모터 단자 채널과 같아 보드 2에 한해 허용, 화면에 "모터 단자에 꽂지 말 것" 경고
"""
import argparse
import json
import math
import mmap
import os
import re
import signal
import struct
import threading
import time
from collections import deque
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

# ═════════ v4 설정값 (여기 한 곳) · 모두 "임시, 실측 후 수정" ═════════
V4 = {
    "SENSOR_PINS": [6, 13, 19, 26, 5],   # 왼→오 L·s1·s2·s3·R GPIO(BCM) = 물리 31·33·35·37·29번
    "SENSOR_PITCH_CM": 1.23,       # 실측 12-02 · s1·s2·s3 기판(3채널 TCRT5000) 눈 중심 간격 (11-28 1.5)
    "SENSOR_L_OFFSET_CM": 4.4,     # 12-02 대략 실측, 정확히 다시 잴 것 · L(1개짜리 모듈)이 s2에서 왼쪽으로 떨어진 거리
    "SENSOR_R_OFFSET_CM": 4.4,     # 12-03 · R이 s2에서 오른쪽으로 떨어진 거리(약)
    "SENSOR_HEIGHT_MM": 8,         # 실측 11-28 · 센서 높이 (기록용)
    "D_CM": 11.5,                  # 실측 11-28 · 가운데 센서 ~ 회전 중심 앞뒤 거리 (15 미만이어야 시작)
    "ALIGN_DIST_SCALE": 2.0,       # 정렬 전진 거리 적산에 적용하는 배율
    "B_LAST_ALIGN_CM": 0.0,        # (12-09) B 교체 마지막 우회전(XA) 전 정렬 전진 거리. 0 = 전진 없이 바로 회전 · 11.5 = 예전(D_CM)
    "START_LAG_S": 0.5,            # 정지 출발 뒤 이 시간 동안 거리 적산을 0→1로 선형 증가 (0 = 끔)
    "R_CM": 10.0,                  # 임시 · A·B·OUT 정지선에서 후진하는 거리 (12-06 15로 바꿨다가 취소: 17:11:18 실물에서 10으로 A 출구 180° 정상)
    "LANE_GAP_CM": 20.0,           # 실측 11-28 · 세로선 두 개 중심 간격 (상·중·하 모두 20)
    "CROSS_FROM_DOCK_CM": 51.0,    # 실측 11-28 · A·B 정지선 ~ 가로선
    "CROSS_TO_SP_CM": 56.0,        # 실측 11-28 · 가로선 ~ S1·S2 곁가지 (정지선 ~ S = 가로선 + 이 값)
    "TAPE_WIDTH_CM": 2.0,          # 실측 11-28 · 주행 테이프 폭 (판정에는 안 씀, 가상 검사·센서 간격 기준)
    "OUT_FROM_DOCK_CM": 180.0,     # 실측 12-06 · A·B 정지선 ~ OUT 정지선 (A~S1 갈림 107 + S1 갈림~OUT1 정지선 73)
    "SP_BRANCH_CM": 45.0,          # 실측 12-06 · 세로선 ~ SP 정지선
    "CM_PER_SEC": {24: 18.1, 26: 19.2, 32: 22.8},   # 실측 12-06 · 출력 % → cm/s (1 m: 24% 5.54초·26% 5.22초·32% 4.38초, 사이는 직선 보간, 24 아래는 비례·32 위는 22.8 그대로)
    # 제자리 회전 초당 각도 (회전 시간 × 이 값 = 추정 각도). 12-03 좌우 분리(예전 하나 TURN_DEG_PER_S 120, 그 전 150).
    # 화면 손 조종 측정 '이 값으로 적용'은 측정한 방향만 agv_v4_settings.json turn_deg_per_s_l/_r에 저장 → 그 값을 씀(Runner.turn_rate)
    "TURN_DEG_PER_S_L": 100.0,     # 임시 · 12-03 실물 로그 왼쪽 180° 1.76초 ≈ 100°/s (Claude AI 추정, 실측 아님)
    "TURN_DEG_PER_S_R": 120.0,     # 12-02 실측(손 조종 출력 50%, 오른쪽 180° 1.50초)
    # 회전 판정 = 첫 유효한 새 선. 추정 각도는 기록용.
    "TURN_MIN_S_90_L": 0.50,       # 12-05 실물 50% 조건의 조기 후보 제외 시간 (왼쪽)
    "TURN_MIN_S_90_R": 0.40,       # 오른쪽. 하한 전 후보는 다시 벗어나야 인정
    "TURN_MIN_S_180": 1.0,         # 임시 · (12-06) 180° 조기 후보 제외 시간 (좌우 공통). 16:58 후진 끝 01000에서 0.10초·추정 10°에 완료된 것 막기
    #   → 상한 시간은 설정 turn_max_s_90/_180(첫 구동부터), 회전 1건 전체는 TURN_RUN_MAX_S
    "TURN_N_LINE": 1,              # 고정 · 목표가 몇 번째 새 선인지 (12-03 범위 축소: 지도 계산 안 함, 모든 회전 1)
    "TURN_RUN_MAX_S": 6.0,         # 고정 · 회전 1건 전체(회전·정지 확인·맞춤) 마감. 첫 구동 명령 직전에 한 번만 정함
    "TURN_STOP_WAIT_S": 0.15,      # 고정 · 회전·맞춤 끝 정지 뒤 기다림
     "TURN_STOP_CHECK_S": 0.05,     # 고정 · 정지 확인 조건이 끊김 없이 유지돼야 하는 시간
    "TURN_ALIGN_TOTAL_S": 0.6,     # 고정 · 회전 끝 맞춤 단계 전체 시간 한계 (구동 누적 한계는 설정 turn_align_s)
    "TURN_RECOVER_CM": 5.0,        # 임시 · 회전 뒤 안쪽 센서에서 선을 처음 확인할 때까지의 추정 거리 한계
    "TURN_RECOVER_S": 0.6,         # 임시 · 위 선 확인 단계의 시간 한계 (회전 1건 마감도 적용)
    "TURN_RECOVER_PCT": 32.0,      # 회전 뒤 보정 주행의 최종 출력 상한 (트림 적용 후, 킥 없음)
    "TURN_RECOVER_MIN_S": 0.12,    # 임시 · 저속 전진 중 선 위치를 보기 위한 최소 보정 시간
    "TURN_RECOVER_NUDGE_S": 0.08,  # 회전 뒤 선이 한쪽으로 빠르게 밀리면 추가 제자리 보정 1회의 구동 상한
    "TURN_RECOVER_NUDGE_N": 3,     # 회전 1건에서 허용할 추가 보정 횟수
    "SLOW_CORR_MAX": 2.0,          # 저속 따라가기(회전 뒤·꺾기·좌우 찾기 뒤) 보정 한도 %p: min(cap/4, 이 값)
    "SETTLE_KP_MULT": 1.0,       # 임시 · (12-03) 회전 직후(0.5초) 따라가기 kp 배율 (예전 2배 고정 → 지그재그로 보여 1.0)
    # 12-02 결정: 선 놓침은 즉시 실패 대신 한계 안에서 찾아보고 못 찾을 때만 실패 (찾는 동안에도 정지 버튼·작업 취소는 바로 먹음)
    "SEARCH_SWEEP_DEG": 120.0,     # 임시, 실측 후 수정 · 따라가기 중 선 놓침: 마지막 선 쪽 → 반대쪽으로 제자리에서 각각 이 추정 각도까지 찾기
    "SEARCH_SWEEP_S": 6.0,         # 일반 좌우 찾기 전체 시간 한계
    "SEARCH_TRIES": 3,             # 임시(1 → 3, 12-03 실물 A 빈 주행 6번 두 번째 놓침 실패), 실측 후 수정 · 따라가기 구간 하나에서 좌우 찾기 횟수
    "SEARCH_RESET_CM": 15.0,       # 임시, 실측 후 수정 · 좌우 찾기로 찾은 뒤 선을 놓치지 않고 이만큼 따라가면 좌우 찾기 횟수를 0으로 되돌림
    "SEARCH_NEAR_CM": 10.0,        # 임시 · (12-03) 교차점 통과 끝 뒤 이 거리 안에서 놓치면 좌우 찾기 각도를 SEARCH_NEAR_DEG로 줄임(가로선 안 잡게)
    "SEARCH_NEAR_DEG": 30.0,       # 임시 · 교차점 근처 좌우 찾기 각도
    "SEARCH_NEAR_S": 3.0,          # 교차점 근처 좌우 찾기 전체 시간 한계
    "QUICK_SEARCH_PULSE_S": 0.1,   # 180° 회전 뒤 저속 따라가기 중 선 놓침: 짧은 탐색 1회의 제자리 회전 시간
    "QUICK_SEARCH_PAUSE_S": 0.15,  # 짧은 탐색 1회의 정지·센서 확인 시간
    "QUICK_SEARCH_TRIES": 30,       # 회전 복구 단계 하나에서 짧은 탐색 최대 횟수 (다 쓰면 기존 좌우 찾기)
    "TURN_180_OUTSIDE": True,      # 임시, 실측 후 수정 · 180°는 다른 선 반대쪽(바깥)으로 돎
    "PWM_MAX_PCT": 50,             # 임시, 실측 후 수정 · 최종 출력 상한 % (11-27 결정 처음 50%, 50 넘게는 못 씀) · 자동 제자리 회전은 회전 상한(turn_cap) 따로
    "TURN_SETTLE_S": 0.15,         # 임시, 실측 후 수정 · 회전 전 서서 기다림
    "PATTERN_N": 3,                # 임시, 실측 후 수정 · 11111이 이만큼 연속(틱 = 0.01초)이면 1건
    "FOLLOW_PAIR_STRAIGHT_N": 3,   # 평상시 01100·00110이 이만큼까지 연속이면 직진, 이후 약한 보정
    "RELEASE_N": 5,                # 임시, 실측 후 수정 · 1건 뒤 다른 패턴이 이만큼 연속이어야 다음 표식을 받음
    "PASS_CM": 4.0,                # 임시, 실측 후 수정 · (12-03) 통과 교차점: 센 뒤 RELEASE_N틱 + 이 거리 동안 반응 안 함(들어가기 직전 보정 유지)
    "CLEAR_N": 5,                  # 임시, 실측 후 수정 · 회전: 가운데 센서 흰색 연속 = 기존 선 벗어남
    "FOUND_N": 3,                  # 임시, 실측 후 수정 · 회전: s2 검정·L/R 흰색 + 원본(hw.raw) s2 검정 연속 = 새 선 확정
    "TURN_FOUND_GAP_N": 3,
    "MARK_TOL_CM": 100.0,           # 표식이 예상 거리 + 이만큼 지나도 없으면 누락
    "EARLY_FRAC": 0.0,             # 임시 · 정지·회전 준비·후진 표식의 조기 실패 기준
    "BACK_LINE_IGNORE_S": 0.6,     # S1 후진 시작 후 0.6초간 세로선 판정 보류
    "LOST_MAX_CM": 10.0,           # 임시(5.0 → 10.0, 12-03 실물 5.1 cm 실패: A 빈 주행 6번), 실측 후 수정 · 따라가기·후진 중 00000 허용 거리 (가로선 끝 정렬 전진은 예외)
    "START_MARGIN_CM": 5.0,        # 임시, 실측 후 수정 · 시작 검사 여유 (R + 2D + 여유 < 가로선 거리 등)
    "SEG_TIME_FACTOR": 2.0,        # 임시, 실측 후 수정 · 구간 시간 상한 = 예상 시간 × 이 값 + 1초
}

HERE = Path(__file__).resolve().parent
HW_FILE = HERE / "agv_v4_hw.json"              # 하드웨어 설정 (채널, 극성, 보정, 센서 핀 …)
SET_FILE = HERE / "agv_v4_settings.json"       # 주행 설정 (화면에서 바꿈)
STATE_FILE = HERE / "agv_v4_state.json"        # 팔레트 상태 (OUT·SPARE)·AGV 위치
SERVICE = "agv-v4"
N_SENS = 5                                     # 왼→오 L · s1 · s2 · s3 · R
W = [-2.0, -1.0, 0.0, 1.0, 2.0]                 # s2 = 0, 기판 눈 간격 = 1. 바깥 센서 보정은 ±2로 제한

# ───────── 지도 (H자) ─────────
LEFT_OF = {"N": "W", "W": "S", "S": "E", "E": "N"}     # 진행 방향 → 왼쪽 방위
RIGHT_OF = {"N": "E", "E": "S", "S": "W", "W": "N"}    # 진행 방향 → 오른쪽 방위
OPP = {"N": "S", "S": "N", "E": "W", "W": "E"}
LANES = {   # 도크별 세로선. cross·spside = 가로선·S 곁가지가 붙은 쪽 방위, outside = 다른 선 반대쪽
    "A": {"lane": "왼쪽 선", "out": "OUT1", "sp": "S1", "cross": "E", "spside": "W", "outside": "W",
          "other": "B", "xpt": "XA", "jpt": "JA"},
    "B": {"lane": "오른쪽 선", "out": "OUT2", "sp": "S2", "cross": "W", "spside": "E", "outside": "E",
          "other": "A", "xpt": "XB", "jpt": "JB"},
}
# 12-03 교차점 번호 (조민경 결정): 표식(marks)마다 번호·동작(통과/정지/회전 준비)을 붙여 로그·화면에 번호로 보임
JUNCTIONS = {"J1": "A 정지선", "J2": "XA", "J3": "S1 곁가지", "J4": "OUT1 정지선",
             "J5": "B 정지선", "J6": "XB", "J7": "S2 곁가지", "J8": "OUT2 정지선"}
J_OF = {"A": "J1", "XA": "J2", "JA": "J3", "OUT1": "J4", "B": "J5", "XB": "J6", "JB": "J7", "OUT2": "J8"}
J_ACT = {None: "통과", "stop": "정지", "T": "회전 준비", "line": "회전 준비"}


def j_tag(m):
    """표식 → "J3 S1 곁가지(통과)" · 번호가 없는 표식(S1·S2 곁가지 끝 정지선·시험 11111)은 이름 그대로"""
    act = J_ACT.get(m.get("end"), m.get("end"))
    if m.get("j"):
        return f"{m['j']} {JUNCTIONS[m['j']]}({act})"
    return f"{m['name']}({act})"


STATIONS = ("A", "B", "OUT1", "OUT2", "S1", "S2")
PALLETS = ("OUT1", "OUT2", "S1", "S2")
WAIT_POS = {"XA": "A", "XB": "B"}      # 대기 위치(가로선 십자, 북쪽 봄) → 앞에 있는 도크 (11-30)
POSITIONS = ("XA", "XB", "A", "B")     # A·B = 도크 안 정지선(예전 대기 · 도중에 멈췄을 때 고르기용)


MARK = "11111"     # 표식: L·s1·s2·s3·R 모두 검정
CENTER_LINE = "01110"
ON_LINE = (CENTER_LINE, "01100", "00110", "00100")   # s2 검정·L/R 흰색 = 선 위
INNER_SINGLE = ("01000", "00100", "00010")           # 양끝 흰색, 안쪽 센서 한 개 검정
INNER_LINE = (*ON_LINE, "01000", "00010")           # 양끝 흰색, 안쪽 센서가 보는 선
TURN_CENTER_PATTERNS = (CENTER_LINE, "00100", "01100")  # 정지한 차체의 가운데에서 01100 현장 확인(12-03)


def inner_line_seen(pat, raw):
    """유지값과 원본에서 공통으로 선을 보는 안쪽 센서가 있는지 확인."""
    return pat in INNER_LINE and raw in INNER_LINE and any(pat[i] == raw[i] == "1" for i in (1, 2, 3))


def classify(pat):
    """5자리 패턴(L s1 s2 s3 R)의 기록·화면용 판정 이름."""
    if pat == MARK:
        return "표식"
    if pat == "00000":
        return "놓침"
    if pat in (CENTER_LINE, "00100"):
        return "정렬"
    if pat == "10000":
        return "L만(크게 왼쪽)"
    if pat == "00001":
        return "R만(크게 오른쪽)"
    if pat[0] == "1" or pat[-1] == "1":
        return "L/R 감지(세지 않음)"
    return "치우침"


def pos_rate(hist):
    """(12-06 D항) [(시각, 선 위치)] 최근 표본의 최소제곱 기울기 (선 위치/초). 표본 3개 미만·시간 폭 0이면 0"""
    if len(hist) < 3:
        return 0.0
    n = len(hist)
    mt = sum(t for t, _ in hist) / n
    mp = sum(p for _, p in hist) / n
    den = sum((t - mt) ** 2 for t, _ in hist)
    if den <= 1e-12:
        return 0.0
    return sum((t - mt) * (p - mp) for t, p in hist) / den


def bar_pos(line):
    """기판의 가장 긴 검정 덩어리를 우선하고, 바깥 센서 단독 감지는 ±2로 보정."""
    runs = runs_of([False, *line[1:-1]])
    if runs:
        return center_of(max(runs, key=len))
    if line[0] and line[-1]:
        return 0.0
    if line[0]:
        return W[0]
    if line[-1]:
        return W[-1]
    return None


def bar_entering(line):
    """(12-06 20시) 가로선에 걸리는 중: L 또는 R 검정이면서 기판(s1~s3) 검정 2개 이상(01111·11110·01110 아님),
    또는 바깥과 바로 옆 기판만(00011·11000 — 테이프 하나로는 동시에 못 덮음). 11111(표식)은 아님"""
    l, b, r = bool(line[0]), [bool(x) for x in line[1:-1]], bool(line[-1])
    if l and r and all(b):
        return False
    return (l or r) and (sum(b) >= 2 or (l and b[0]) or (r and b[-1]))


def turn_side(h_from, h_to):
    return "L" if LEFT_OF[h_from] == h_to else "R" if RIGHT_OF[h_from] == h_to else None


def cps(pct, table):
    """출력 % → 직진 속도 cm/s (CM_PER_SEC 표 직선 보간 · 임시값)"""
    p = abs(float(pct))
    pts = sorted((float(k), float(v)) for k, v in table.items())
    if p <= 0 or not pts:
        return 0.0
    if p <= pts[0][0]:
        return pts[0][1] * p / pts[0][0]
    for (p0, v0), (p1, v1) in zip(pts, pts[1:]):
        if p <= p1:
            return v0 + (v1 - v0) * (p - p0) / (p1 - p0)
    return pts[-1][1]


def sp_from_dock(g):
    """A·B 정지선 ~ SP 곁가지 = 정지선 ~ 가로선 + 가로선 ~ SP (둘 다 실측 11-28)"""
    return float(g["CROSS_FROM_DOCK_CM"]) + float(g["CROSS_TO_SP_CM"])


def check_geo(g):
    """시작 전 거리 검사 (비어 있으면 통과)"""
    try:
        D, R, C = float(g["D_CM"]), float(g["R_CM"]), float(g["CROSS_FROM_DOCK_CM"])
        SPy, OUTy, BR = sp_from_dock(g), float(g["OUT_FROM_DOCK_CM"]), float(g["SP_BRANCH_CM"])
        GAP, M = float(g["LANE_GAP_CM"]), float(g["START_MARGIN_CM"])
        table = {float(k): float(v) for k, v in g["CM_PER_SEC"].items()}
    except (KeyError, TypeError, ValueError, AttributeError):
        return ["v4 설정값 형식 오류"]
    e = []
    if not 0 < D < 15:
        e.append(f"D_CM {D:g} cm: 0보다 크고 15 미만이어야 합니다.")
    if R <= 0:
        e.append("R_CM은 0보다 커야 합니다.")
    if not R + 2 * D + M < C:
        e.append(f"R_CM + 2×D_CM + 여유 = {R:g} + 2×{D:g} + {M:g} = {R + 2 * D + M:g} cm ≥ 가로선 거리 {C:g} cm "
                 "→ 180° 뒤 센서가 가로선을 이미 지났을 수 있어 시작 안 함.")
    if not SPy - D > C + M:
        e.append(f"SP 곁가지({SPy:g} cm)가 가로선({C:g} cm)보다 D_CM + 여유 이상 아래여야 합니다 (SP에서 나와 가로선 갈림을 세려면).")
    if not OUTy - R - 2 * D > SPy + M:
        e.append(f"OUT({OUTy:g} cm)에서 R + 2D 나온 뒤 SP 곁가지({SPy:g} cm)까지 여유가 없습니다.")
    if not BR - D > M:
        e.append(f"SP 곁가지 길이 {BR:g} cm가 D_CM + 여유보다 짧습니다.")
    if not GAP - D > M:
        e.append(f"세로선 간격 {GAP:g} cm − D_CM이 여유 {M:g} cm보다 작습니다 (가로선 건너기).")
    if not table or any(k <= 0 or v <= 0 for k, v in table.items()):
        e.append("CM_PER_SEC는 양수 표여야 합니다.")
    return e


# ───────── 주행 설정 기본값 (화면에서 바꾸면 agv_v4_settings.json) · 값은 모두 임시 ─────────
SETTINGS_DEFAULT = {
    "speed": 32,             # 주행 출력 % (주행 중 보정·킥과 최종 상한은 별도)
    "kp_diff": 1.0,          # 선 위치에 따른 직진 좌우 보정
    "ki_diff": 0.0,          # 쌓인 보정 (직선만 있으니 0)
    "kd_diff": 0.0,          # (12-06) 비스듬함 보정 %p ÷ (선 위치/초): 평상시 따라가기 corr += kd × 선 위치 변화율(최근 약 0.1초 기울기). 0 = 끔
    "lost_stop_s": 1.0,      # 00000이 이만큼 계속되면 정지 (LOST_MAX_CM과 함께, 먼저 걸리는 쪽)
    "turn_speed_left": 50,   # 제자리 왼쪽 회전 출력 % (임시 · 12-01 40→50, 바닥에서 50% 회전 확인)
    "turn_speed_right": 50,  # 제자리 오른쪽 회전 출력 % (임시 · 12-01 40→50)
    "back_kp_diff": 10.0,    # 후진 중 선이 보이면 좌우 차이 보정 %p (임시, 부호는 하드웨어 back_invert)
    "fork_low": 110,          # 포크 아래 (진입·내려놓기)
    "fork_high": 180,        # 포크 위 (들기)
    "fork_wait_s": 1.0,      # 포크 움직인 뒤 기다림
    "cfg_ver": 1,
    # 12-03 좌우 분리 · 제자리 회전 초당 각도 실측값 (화면 손 조종 측정 → '이 값으로 적용', 측정한 방향만). None = V4 기본 사용
    # (예전 하나짜리 turn_deg_per_s는 이제 안 씀 — 남아 있어도 무시)
    "turn_deg_per_s_l": None,
    "turn_deg_per_s_r": None,
    # (12-03 회전 개선 17항) 자동 제자리 회전 · 화면 '주행 설정'에서 바꿈 (회전 상한 잠금 turn_cap_limit은 agv_v4_hw.json에서만)
    "turn_boost_pct": 0,     # 시작 강화 %p: 벗어남까지 + turn_boost_s 동안 탐색 출력 + 이 값 (후보가 보이면 바로 탐색 출력). 0 = 1단계
    "turn_boost_s": 0.0,     # 벗어남 뒤 강화를 더 유지하는 시간 (0~1.0초)
    "turn_cap_pct": 55,      # 자동 회전 출력 상한 % (47~잠금). 실제 상한 = min(이 값, turn_cap_limit, 70)
    "turn_max_s_90": 6.0,    # 90° 상한 시간 (첫 구동부터, 0.6~2.0초)
    "turn_max_s_180": 2.8,   # 180° 상한 시간 (1.4~3.2초)
    "turn_align_s": 0.6,     # 회전 끝 맞춤 구동 누적 한계 (0.1~0.4초, 단계 전체는 V4 TURN_ALIGN_TOTAL_S 0.6)
    "direction_slow_s": 2.0,   # 회전 뒤와 선을 다시 잡은 뒤의 최소 저속 유지 시간
    "pass_corr_mode": "hold",  # 통과 교차점 보정: "hold" = 들어가기 직전 보정 유지(지금) / "bias" = 통과 중 corr = bias (기본 0 = 직진)
    # (12-06 21시) 탱크식이라 작은 좌우 차이로는 거의 안 돎 → 회전 끝 자세가 비스듬하면 출발 직후 01000·00001이 이어지다 놓침
    "turn_end_align_follow": 1,  # 다음 구간이 따라가기여도 회전 끝 패턴이 01110·00100·01100이 아니면 맞춤 (0 = 끔)
    "steer_inner_ratio": 0.7,    # 꺾기 안쪽 바퀴 비율: _steer 안쪽 바퀴 = 바깥 출력 × 이 값 (0 = 안쪽 0, 지금과 같음)
}
TURN_RATE_RANGE = (50.0, 400.0)    # turn_deg_per_s_l/_r 허용 범위 (°/초)
SPIN_MIN_S = 0.3                   # 손 조종 제자리 회전 측정: 이보다 짧으면 저장 안 함
TURN_MIN_PCT = 47.0                # 자동 회전 최종 출력 하한 % (실물: 약 46% 넘어야 회전) — 트림 적용 뒤 이보다 작으면 작업 시작 거부
TURN_CAP_CEIL = 70.0               # 회전 상한 고정 천장 (12-03 조민경: 70까지 설정 가능, 실제 사용은 정격 확인 뒤)
LIMITS = {"speed": (10, 50), "kp_diff": (0, 50), "ki_diff": (0, 50), "kd_diff": (0, 50), "lost_stop_s": (0.2, 5),
          "turn_speed_left": (TURN_MIN_PCT, TURN_CAP_CEIL), "turn_speed_right": (TURN_MIN_PCT, TURN_CAP_CEIL),
          "back_kp_diff": (0, 50),
          "fork_low": (0, 180), "fork_high": (0, 180), "fork_wait_s": (0, 5), "cfg_ver": (0, 99),
          "turn_boost_pct": (0, TURN_CAP_CEIL), "turn_boost_s": (0, 1.0), "turn_cap_pct": (TURN_MIN_PCT, TURN_CAP_CEIL),
          "turn_max_s_90": (0.6, 8.0), "turn_max_s_180": (1.4, 5.0), "turn_align_s": (0.1, 0.6),
          "direction_slow_s": (0.0, 2.0),
          "turn_end_align_follow": (0, 1), "steer_inner_ratio": (0.0, 0.9)}
NULLABLE = {"fork_low": None, "fork_high": None, "turn_deg_per_s_l": TURN_RATE_RANGE, "turn_deg_per_s_r": TURN_RATE_RANGE}
INT_KEYS = ("cfg_ver",)
PASS_CORR_MODES = ("hold", "bias")

# ───────── (12-06 조민경 결정) 조정 값을 화면 '주행 설정'으로 ─────────
# 기본 = V4 값. 저장(또는 시작 때 읽기)하면 Runner.g의 같은 V4 이름에 덮어씀 → 주행 로직은 그대로 g를 읽음.
# 실측 바닥 치수(LANE_GAP_CM·CROSS_FROM_DOCK_CM·CROSS_TO_SP_CM·D_CM)와 안전 상한은 V4에만 둠.
SET_V4 = {                                     # 설정 이름 → V4 이름
    "r_cm": "R_CM", "out_from_dock_cm": "OUT_FROM_DOCK_CM", "sp_branch_cm": "SP_BRANCH_CM",
    "align_dist_scale": "ALIGN_DIST_SCALE", "b_last_align_cm": "B_LAST_ALIGN_CM",
    "mark_tol_cm": "MARK_TOL_CM", "lost_max_cm": "LOST_MAX_CM", "pass_cm": "PASS_CM",
    "turn_min_s_90_l": "TURN_MIN_S_90_L", "turn_min_s_90_r": "TURN_MIN_S_90_R", "turn_min_s_180": "TURN_MIN_S_180",
    "slow_corr_max": "SLOW_CORR_MAX", "turn_recover_pct": "TURN_RECOVER_PCT",
    "search_sweep_deg": "SEARCH_SWEEP_DEG", "search_near_deg": "SEARCH_NEAR_DEG",
    "follow_pair_straight_n": "FOLLOW_PAIR_STRAIGHT_N",
    "start_lag_s": "START_LAG_S",
}
CPS_KEYS = {"cm_per_sec_24": 24.0, "cm_per_sec_26": 26.0, "cm_per_sec_32": 32.0}   # V4 CM_PER_SEC 세 점 (출력 % → cm/s)
GEO_SET_KEYS = ("r_cm", "out_from_dock_cm", "sp_branch_cm", *CPS_KEYS, "align_dist_scale")   # 저장 때 check_geo 통과해야 함
SETTINGS_DEFAULT.update({k: V4[v] for k, v in SET_V4.items()})
SETTINGS_DEFAULT.update({k: float(V4["CM_PER_SEC"][int(p)]) for k, p in CPS_KEYS.items()})
LIMITS.update({"r_cm": (3, 30), "out_from_dock_cm": (100, 300), "sp_branch_cm": (15, 100),
               "cm_per_sec_24": (5, 60), "cm_per_sec_26": (5, 60), "cm_per_sec_32": (5, 60), "align_dist_scale": (0.5, 3.0),
               "b_last_align_cm": (0, 20),
               "mark_tol_cm": (5, 400), "lost_max_cm": (2, 30), "pass_cm": (0, 20),
               "turn_min_s_90_l": (0, 1.2), "turn_min_s_90_r": (0, 1.2), "turn_min_s_180": (0, 2.5),
               "slow_corr_max": (0, 20), "turn_recover_pct": (20, 50),
               "search_sweep_deg": (10, 120), "search_near_deg": (5, 60), "follow_pair_straight_n": (0, 20),
               "start_lag_s": (0, 1.0)})
INT_KEYS = ("cfg_ver", "follow_pair_straight_n", "turn_end_align_follow")
SET_GROUPS = {                                 # 화면 묶음 · '기본값으로' 버튼 단위 (turn_deg_per_s_l/_r는 측정 '적용'으로만, cfg_ver는 화면 밖)
    "기본 주행": ["speed", "kp_diff", "ki_diff", "kd_diff", "lost_stop_s", "direction_slow_s", "pass_corr_mode",
              "back_kp_diff", "fork_low", "fork_high", "fork_wait_s"],
    "회전": ["turn_speed_left", "turn_speed_right", "turn_boost_pct", "turn_boost_s", "turn_cap_pct",
           "turn_max_s_90", "turn_max_s_180", "turn_align_s", "turn_end_align_follow"],
    "거리": [*GEO_SET_KEYS, "start_lag_s", "b_last_align_cm"],     # start_lag_s는 거리 추정만 (check_geo 대상 아님)
    "판정": ["mark_tol_cm", "lost_max_cm", "pass_cm", "turn_min_s_90_l", "turn_min_s_90_r", "turn_min_s_180",
           "slow_corr_max", "turn_recover_pct", "search_sweep_deg", "search_near_deg", "follow_pair_straight_n",
           "steer_inner_ratio"],
}
LOG_DIR = HERE / "logs"                        # (12-06) 주행 기록 자동 저장·설정 변경 기록 (None = 저장 안 함, 가상 검사용)
LOG_KEEP = 300                                 # 주행 기록 파일 최근 이만큼만 유지
HISTORY_FILE = "settings_history.txt"


def settings_to_g(s, g, keys=None):
    """주행 설정의 거리·판정 값을 v4 값(g)에 덮어씀 (12-06). keys가 있으면 그 설정만. g를 바꾸고 돌려줌"""
    keys = set(s) if keys is None else set(keys)
    for k, v4k in SET_V4.items():
        if k in keys and _num(s.get(k)):
            g[v4k] = int(s[k]) if k in INT_KEYS else float(s[k])
    if keys & set(CPS_KEYS) and all(_num(s.get(k)) for k in CPS_KEYS):
        g["CM_PER_SEC"] = {p: float(s[k]) for k, p in CPS_KEYS.items()}
    return g


def g_copy(g):
    """g 복사 (CM_PER_SEC 실수 키 유지 · json 왕복은 키가 문자열이 됨)"""
    c = dict(g)
    c["CM_PER_SEC"] = dict(g["CM_PER_SEC"])
    return c


def _num(v):
    if not isinstance(v, (int, float)) or isinstance(v, bool):
        return False
    try:
        return math.isfinite(v)
    except OverflowError:
        return False


def turn_cap_of(s, hw_cfg):
    """자동 회전 실제 상한 = min(turn_cap_pct, turn_cap_limit, 70). 값이 이상하면 0 (구동 안 됨)"""
    lim, cap = (hw_cfg or {}).get("turn_cap_limit", 50), s.get("turn_cap_pct")
    if not (_num(lim) and _num(cap)):
        return 0.0
    return float(min(cap, lim, TURN_CAP_CEIL))


def validate_settings(s, hw_cfg):
    """주행 설정 검증 하나 (파일 읽기·저장·작업 시작 모두 이것): 형식·타입·유한수·범위·관계(탐색 ≤ 상한, 탐색 + 강화 ≤ 상한).
    문제 목록을 돌려줌 (비면 통과)"""
    if not isinstance(s, dict):
        return ["설정이 객체(JSON {})가 아닙니다."]
    e = []
    for k, (lo, hi) in LIMITS.items():
        v = s.get(k)
        if v is None and k in NULLABLE:
            continue
        if not _num(v):
            e.append(f"{k}: 숫자가 아님({v!r})")
        elif not lo <= v <= hi:
            e.append(f"{k}: {lo:g}~{hi:g} 밖({v:g})")
        elif k in INT_KEYS and int(v) != v:
            e.append(f"{k}: 정수가 아님")
    for k in ("turn_deg_per_s_l", "turn_deg_per_s_r"):
        v = s.get(k)
        if v is not None and not (_num(v) and TURN_RATE_RANGE[0] <= v <= TURN_RATE_RANGE[1]):
            e.append(f"{k}: None 또는 {TURN_RATE_RANGE[0]:g}~{TURN_RATE_RANGE[1]:g}")
    if s.get("pass_corr_mode") not in PASS_CORR_MODES:
        e.append(f'pass_corr_mode: "hold" 또는 "bias"({s.get("pass_corr_mode")!r})')
    cps_v = [s.get(k) for k in CPS_KEYS]                     # (12-06) 속도표: 출력이 클수록 같거나 빨라야 함
    if all(_num(v) for v in cps_v) and not cps_v[0] <= cps_v[1] <= cps_v[2]:
        e.append("cm_per_sec_24 ≤ cm_per_sec_26 ≤ cm_per_sec_32여야 합니다.")
    for lo_k, hi_k in (("turn_min_s_90_l", "turn_max_s_90"), ("turn_min_s_90_r", "turn_max_s_90"), ("turn_min_s_180", "turn_max_s_180")):
        if _num(s.get(lo_k)) and _num(s.get(hi_k)) and not s[lo_k] < s[hi_k]:
            e.append(f"{lo_k} {s[lo_k]:g}: 상한 시간 {hi_k} {s[hi_k]:g}보다 작아야 합니다.")
    lim = (hw_cfg or {}).get("turn_cap_limit", 50)
    if _num(s.get("turn_cap_pct")) and _num(lim) and s["turn_cap_pct"] > min(lim, TURN_CAP_CEIL):
        e.append(f"turn_cap_pct {s['turn_cap_pct']:g}: 잠금 turn_cap_limit {lim:g}(agv_v4_hw.json) 넘음")
    cap = turn_cap_of(s, hw_cfg)
    for k in ("turn_speed_left", "turn_speed_right"):
        v, b = s.get(k), s.get("turn_boost_pct")
        if _num(v) and v > cap:
            e.append(f"{k} {v:g}: 회전 상한 {cap:g} 넘음")
        if _num(v) and _num(b) and v + b > cap:
            e.append(f"{k} {v:g} + turn_boost_pct {b:g}: 회전 상한 {cap:g} 넘음")
    return e


def turn_floor_errors(s, hw_cfg):
    """두 회전 방향 각각에서 양쪽 바퀴의 트림·상한 적용 후 PWM 명령이 47% 이상인지 검사."""
    cap, e = turn_cap_of(s, hw_cfg), []
    sides = (("left", "왼쪽"), ("right", "오른쪽"))
    for turn, direction in sides:
        pct = s.get(f"turn_speed_{turn}")
        for wheel, name in sides:
            trim = hw_cfg.get(f"{wheel}_trim", 0)
            if _num(pct) and _num(trim):
                factor = 1.0 + trim / 100.0
                out = min(cap, pct * factor)
                if out < TURN_MIN_PCT:
                    e.append(f"{direction} 회전 {name} 바퀴 최종 출력 {out:.1f}% "
                             f"(탐색 {pct:g} × 트림 {factor:.2f}, 상한 {cap:g}) < {TURN_MIN_PCT:g}%")
    return e
STATE_DEFAULT = {"OUT1": False, "OUT2": False, "S1": True, "S2": True,   # True = 팔레트 있음 (화면 시험에서만 검사, MQTT 작업은 MES 기준)
                 "pos": "XB"}           # 첫 대기 위치 (잠정 XB = B 앞 가로선 십자) · 작업 중 멈추면 None → 화면에서 고르기

# ───────── 하드웨어 설정 기본값 (agv_v4_hw.json) ─────────
HAT_MOTOR_CHANNELS = (8, 9, 10, 11, 12, 13, 14, 15)   # Adeept HAT M1~M4 (M1 15·14, M2 12·13, M3 11·10, M4 8·9) · 안 씀
PWM_CEIL = 50.0                                        # 최종 출력 상한의 최댓값 (11-27 결정: 처음 50%)
SIDE_TEST_MAX = 100.0                                  # '좌·우 한쪽씩 시험'(바퀴 든 상태) 전용 상한. 주행 상한(pwm_max_pct ≤ PWM_CEIL)과 별개 (12-01 20→50→100: 50%에서 OUT 2.5 V로 바퀴 안 돎, 최소 출력 실측용)
HW_DEFAULT = {
    "i2c_bus": 1, "pca_addr": 0x5F, "pwm_freq": 50,    # 50 Hz는 포크 서보와 공유 → 바꾸지 않음
    "l298_in": [4, 5, 6, 7],      # 보드 1 IN1~IN4 PCA9685 채널. 보드 2 없을 때(예전): 왼 전진·왼 후진·오른 전진·오른 후진
    "l298_in_b": [12, 13, 14, 15],  # 보드 2 IN1~IN4 (12-02 추가). [] = 보드 2 없음(예전 동작)
                                  # 12~15는 HAT M1·M2 모터 단자 채널과 같음 → 모터 단자는 안 씀(꽂지 말 것)
    "l298_mode": "mirror",        # 보드 2가 있을 때 구동 방식 (12-02): "mirror" = 보드 1(앞)·보드 2(뒤) 같은 값(IN1·IN2 왼쪽, IN3·IN4 오른쪽)
                                  # "side" = 보드 하나 = 한 쪽 바퀴 2개(board1_side 사용, 옵션)
    "board1_side": "left",        # side 모드에서만: 보드 1이 맡는 쪽("left"|"right"), 보드 2는 반대쪽. mirror에서는 무시
                                  # 그 보드의 IN1·IN3 = 그 쪽 전진 값, IN2·IN4 = 그 쪽 후진 값
    "wheel_invert": {"LF": False, "RF": False, "LR": False, "RR": False},
                                  # (12-02) 바퀴 단위 방향 뒤집기 (left/right_invert 위에 한 번 더 · 그 바퀴의 전진·후진 채널을 바꿈)
                                  # mirror 기준 LF = 보드 1 IN1·IN2(왼앞), RF = 보드 1 IN3·IN4(오앞), LR = 보드 2 IN1·IN2(왼뒤), RR = 보드 2 IN3·IN4(오뒤)
                                  # side 모드: 그 쪽 보드 IN1·IN2 = 앞(F), IN3·IN4 = 뒤(R)로 봄(미확인) · 보드 2 없음([]): LF = 왼쪽 채널, RF = 오른쪽 채널, LR·RR 무시
    "left_invert": False,         # 왼쪽 앞으로가 반대로 돌면 true (화면 '좌·우 한쪽씩 시험'으로 확인)
    "right_invert": False,
    "left_trim": 0.0,             # 왼쪽 출력 보정 % (예: +5 = 왼쪽 출력 ×1.05) (임시)
    "right_trim": 0.0,
    "pwm_max_pct": V4["PWM_MAX_PCT"],   # 최종 출력 상한 % (50 이하만 허용) · 손 조종·직진·따라가기·꺾기
    "turn_cap_limit": 55,         # (12-03) 자동 제자리 회전 상한 잠금 % (47~70). 이 파일에서만 바꿈(화면 불가) · 50 초과는 모터·드라이버 정격 확인 뒤
    "brake_on_stop": False,       # 정지 때 IN 둘 다 켬(11) (기본 끔 = 둘 다 0). L298N은 00·11 모두 급정지(EN 켜짐 기준)라 차이는 미확인
    "back_invert": False,         # 후진 보정 부호 뒤집기
    "fork_channel": 1, "fork_min_us": 500, "fork_max_us": 2600,
    "sensor_pins": list(V4["SENSOR_PINS"]),   # 왼→오 L·s1·s2·s3·R. 저장된 3·4개 설정은 경고 후 V4 기본값으로 읽음
    "sensor_active_low": False,   # false = 검정에서 HIGH(1), true = 검정에서 LOW(0) (미확인)
    "ports_confirmed": False,     # 좌·우 방향 확인 전에는 작업·손 조종 주행 금지
    "floor_ok": False,            # 밝은 바닥에서 센서 5개가 흰색으로 읽히는지 확인했는지
}
HW_EDITABLE_BOOL = ("left_invert", "right_invert", "back_invert", "brake_on_stop", "sensor_active_low")
HW_EDITABLE_NUM = {"left_trim": (-30, 30), "right_trim": (-30, 30)}
WHEELS = ("LF", "RF", "LR", "RR")      # 왼앞·오앞·왼뒤·오뒤 (wheel_invert 키 · '바퀴 하나씩 시험')

HEARTBEAT_S = 1.5
MANUAL_HOLD_S = 0.35       # 손 조종·한쪽 시험: 이 시간 신호 없으면 정지
LOOP_HZ = 100
APPROACH_LOWER_DPS = 40.0     # (12-09 조민경) 빈 팔레트 도크로 갈 때 가로선 지난 뒤 포크 내리는 속도 (초당 각도)
KICK_PCT, KICK_S = 3, 0.25 # 출발 때 잠깐 +6%p (상한은 그대로 적용)
SENSOR_STALE_S = 0.10      # 임시 · 12-02 Codex ⑤: 센서 읽기가 이 시간 넘게 안 바뀌면(스레드 멈춤) 센서 오류로 정지
JOB_MAX_S = 600


def load_json(path, default, *, strict=False):
    data = json.loads(json.dumps(default))
    try:
        saved = json.loads(path.read_text(encoding="utf-8"))
        if not isinstance(saved, dict):
            raise ValueError("JSON 객체가 아닙니다.")
        data.update({k: v for k, v in saved.items() if k in default})
    except FileNotFoundError:
        pass
    except (OSError, ValueError) as error:
        if strict:
            raise ValueError(f"{path.name} 읽기 실패: {error}") from error
    return data


def load_settings(hw_cfg, path=None):
    """주행 설정 읽기 (12-03): 파일 없음 = 기본(문제 없음). 깨짐·[]·null·객체 아님·범위 밖·NaN 등 = 기본 위에 읽을 수 있는 것만
    얹고 문제 목록을 돌려줌 → Runner가 화면 경고 + 작업·손 조종 거부. → (설정, 문제 목록)"""
    path = SET_FILE if path is None else path
    data = json.loads(json.dumps(SETTINGS_DEFAULT))
    try:
        saved = json.loads(path.read_text(encoding="utf-8"))
    except FileNotFoundError:
        return data, []
    except (OSError, ValueError) as error:
        msg = [f"agv_v4_settings.json 읽기 실패({error}) → 기본값으로 읽음"]
        print("  · 경고:", msg[0], flush=True)
        return data, msg
    if not isinstance(saved, dict):
        msg = [f"agv_v4_settings.json이 객체가 아님({type(saved).__name__}) → 기본값으로 읽음"]
        print("  · 경고:", msg[0], flush=True)
        return data, msg
    data.update({k: v for k, v in saved.items() if k in SETTINGS_DEFAULT})
    errs = validate_settings(data, hw_cfg)
    if errs:
        print("  · 경고: agv_v4_settings.json 값 이상:", " / ".join(errs), flush=True)
        for k, (lo, hi) in {**LIMITS, "turn_deg_per_s_l": TURN_RATE_RANGE, "turn_deg_per_s_r": TURN_RATE_RANGE}.items():
            v = data[k]
            if v is None and k in NULLABLE:
                continue
            if not _num(v) or not lo <= v <= hi or (k in INT_KEYS and int(v) != v):
                data[k] = SETTINGS_DEFAULT[k]
        if data["pass_corr_mode"] not in PASS_CORR_MODES:
            data["pass_corr_mode"] = SETTINGS_DEFAULT["pass_corr_mode"]
    return data, ["agv_v4_settings.json 값 이상: " + e for e in errs]


def save_json(path, data):
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(data, ensure_ascii=False, indent=1), encoding="utf-8")
    tmp.replace(path)


HW_WARN = []     # 하드웨어 설정 경고 (화면 표시 · 구동은 막지 않음)


def upgrade_pins(hw):
    """구형 3·4핀 설정을 V4 기본 핀으로 읽고 바닥 확인을 초기화."""
    pins = hw.get("sensor_pins")
    if isinstance(pins, list) and len(pins) in (3, 4):
        msg = (f"agv_v4_hw.json의 sensor_pins가 예전 {len(pins)}개 설정 {pins}라 "
               f"V4 기본 5개 {V4['SENSOR_PINS']}로 읽습니다. 바닥 확인을 다시 하세요.")
        hw["sensor_pins"] = list(V4["SENSOR_PINS"])
        hw["floor_ok"] = False
        if msg not in HW_WARN:
            HW_WARN.append(msg)
        print("  · 경고:", msg, flush=True)
    return hw


def load_hw():
    hw = upgrade_pins(load_json(HW_FILE, HW_DEFAULT, strict=True))
    if not HW_FILE.exists():
        save_json(HW_FILE, hw)
    return hw


def check_hw(cfg):
    """구동 전에 막아야 할 하드웨어 설정 오류 목록 (비어 있으면 통과)"""
    errors = []
    ins = cfg.get("l298_in")
    ok_ch = lambda c: type(c) is int and 0 <= c <= 15
    if not isinstance(ins, list) or len(ins) != 4 or not all(ok_ch(c) for c in ins):
        errors.append("l298_in은 PCA9685 채널(0~15) 4개여야 합니다.")
        ins = [c for c in ins if ok_ch(c)] if isinstance(ins, list) else []
    elif len(set(ins)) != 4:
        errors.append(f"l298_in 채널이 겹칩니다: {ins}")
    bad = sorted(set(ins) & set(HAT_MOTOR_CHANNELS))
    if bad:
        errors.append(f"l298_in이 HAT 모터(M1~M4) 채널 {bad}과 겹칩니다.")
    insb = cfg.get("l298_in_b", [])            # 보드 2: [] 허용. HAT 모터 채널과 겹치는 것은 보드 2에 한해 허용(화면 경고)
    if not isinstance(insb, list) or (insb and (len(insb) != 4 or not all(ok_ch(c) for c in insb))):
        errors.append("l298_in_b는 [](보드 2 없음) 또는 PCA9685 채널(0~15) 4개여야 합니다.")
        insb = []
    elif len(set(insb)) != len(insb):
        errors.append(f"l298_in_b 채널이 겹칩니다: {insb}")
    both = sorted(set(insb) & set(ins))
    if both:
        errors.append(f"l298_in_b가 l298_in과 겹칩니다: {both}")
    mode = cfg.get("l298_mode", "mirror")
    if mode not in ("mirror", "side"):
        errors.append('l298_mode는 "mirror" 또는 "side"여야 합니다.')
    elif mode == "side" and cfg.get("board1_side", "left") not in ("left", "right"):   # mirror에서는 board1_side 무시
        errors.append('board1_side는 "left" 또는 "right"여야 합니다 (side 모드).')
    wi = cfg.get("wheel_invert", {w: False for w in WHEELS})
    if not isinstance(wi, dict) or set(wi) != set(WHEELS) or not all(isinstance(v, bool) for v in wi.values()):
        errors.append("wheel_invert는 키 4개(LF·RF·LR·RR)에 참/거짓(true/false)만 됩니다.")
    fork = cfg.get("fork_channel")
    if ok_ch(fork) and fork in insb:
        errors.append(f"포크 채널 {fork}이 보드 2(l298_in_b) 채널과 겹칩니다.")
    if not ok_ch(fork):
        errors.append("fork_channel은 0~15여야 합니다.")
    else:
        if fork in ins:
            errors.append(f"포크 채널 {fork}이 L298N IN 채널과 겹칩니다.")
        if fork in HAT_MOTOR_CHANNELS:
            errors.append(f"포크 채널 {fork}이 HAT 모터 채널과 겹칩니다.")
    pins = cfg.get("sensor_pins")
    if not isinstance(pins, list) or len(pins) != N_SENS or not all(type(p) is int and 2 <= p <= 27 for p in pins) or len(set(pins)) != N_SENS:
        errors.append(f"sensor_pins는 서로 다른 GPIO(2~27) {N_SENS}개(왼→오 L·s1·s2·s3·R)여야 합니다.")
    for k in (*HW_EDITABLE_BOOL, "ports_confirmed", "floor_ok"):
        if not isinstance(cfg.get(k), bool):
            errors.append(f"{k}는 참/거짓이어야 합니다.")
    cap = cfg.get("pwm_max_pct")
    if not isinstance(cap, (int, float)) or isinstance(cap, bool) or not 0 < cap <= PWM_CEIL:
        errors.append(f"pwm_max_pct는 0보다 크고 {PWM_CEIL:.0f} 이하여야 합니다.")
    tl = cfg.get("turn_cap_limit", 50)
    if not _num(tl) or not TURN_MIN_PCT <= tl <= TURN_CAP_CEIL:
        errors.append(f"turn_cap_limit는 {TURN_MIN_PCT:g}~{TURN_CAP_CEIL:g} 숫자여야 합니다.")
    for k, (lo, hi) in HW_EDITABLE_NUM.items():
        v = cfg.get(k)
        if not isinstance(v, (int, float)) or isinstance(v, bool) or not lo <= v <= hi:
            errors.append(f"{k}는 {lo}~{hi} 사이여야 합니다.")
    return errors


def hw_notes(cfg):
    """구동은 막지 않는 하드웨어 안내 (화면 경고 한 줄)"""
    insb = cfg.get("l298_in_b")
    if isinstance(insb, list) and set(insb) & set(HAT_MOTOR_CHANNELS):
        return ["HAT M1~M4 단자에 모터를 꽂지 마세요 (보드 2 신호 채널 "
                f"{sorted(set(insb) & set(HAT_MOTOR_CHANNELS))}이 HAT 모터 단자 채널과 같음)"]
    return []


def runs_of(line):
    out, cur = [], []
    for i, v in enumerate(line):
        if v:
            cur.append(i)
        elif cur:
            out.append(cur)
            cur = []
    if cur:
        out.append(cur)
    return out


def center_of(run):
    return sum(W[i] for i in run) / len(run)


def pattern(line):
    return "".join("–" if v is None else "1" if v else "0" for v in line)


# ───────── 하드웨어 (agv_tank.py와 같음) ─────────
class PCA9685:
    I2C_SLAVE = 0x0703

    def __init__(self, bus, addr, freq):
        import fcntl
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


class FakePCA:
    """가상 PCA9685: 채널별 마지막 값과 쓰기 기록만 남김 (--fake · 시험용)"""

    def __init__(self, freq=50):
        self.freq = freq
        self.duties = {}
        self.history = deque(maxlen=50000)

    def duty(self, ch, v):
        v = max(0.0, min(1.0, float(v)))
        self.duties[ch] = v
        self.history.append((time.monotonic(), ch, v))

    def pulse_us(self, ch, us):
        self.duty(ch, us / (1_000_000 / self.freq))


class Hardware:
    """좌·우 모터(L298N)·포크·센서 5개. 모든 모터 출력은 drive() / stop() / halt()만 지남"""

    def __init__(self, cfg, fake):
        self.cfg = cfg
        self.fake = fake
        self.errors = check_hw(cfg)
        self.pca = FakePCA(cfg["pwm_freq"]) if fake else PCA9685(cfg["i2c_bus"], cfg["pca_addr"], cfg["pwm_freq"])
        self.out_l = 0.0          # 실제로 내보낸 좌·우 출력 % (부호 = 앞/뒤, 극성 뒤집기 전)
        self.out_r = 0.0
        self.braking = False
        self._sign = {"L": 0, "R": 0}
        self._last = {}
        self.fork_angle = None
        self.raw = {}
        self.last_black = {}
        self.run = {}
        self.mm = None
        self.kind = "가상"
        self.fake_levels = {}      # 가상 모드 GPIO 값 (시험에서 바꿈)
        self.raw_t = None          # 12-02 Codex ⑤: 센서를 마지막으로 정상 읽은 시각 (실물 읽기 스레드가 갱신)
        self.stop_failed = []      # 12-02 Codex ①: 마지막 stop()에서 쓰기 실패한 채널
        self.stop_fail_log = []
        self.zero_all()
        if not fake:
            fd = os.open("/dev/gpiomem", os.O_RDONLY | os.O_SYNC)
            self.mm = mmap.mmap(fd, 4096, mmap.MAP_SHARED, mmap.PROT_READ)
            self.kind = "gpiomem"
            threading.Thread(target=self._sense_loop, daemon=True).start()

    # ── 센서 ──
    def black_level(self):
        return 0 if self.cfg.get("sensor_active_low") else 1

    def pins(self):
        p = self.cfg.get("sensor_pins")
        return p if isinstance(p, list) else []

    def gpio(self):
        if self.mm is None:
            white = 1 - self.black_level()
            return {p: self.fake_levels.get(p, white) for p in self.pins()}
        v = struct.unpack_from("<I", self.mm, 0x34)[0]
        return {p: (v >> p) & 1 for p in self.pins()}

    def _sense_loop(self):
        while True:
            try:
                lv = self.gpio()
                now = time.monotonic()
                self.raw = lv
                self.raw_t = now
                black = self.black_level()
                for p in self.pins():
                    if lv[p] == black:
                        self.run[p] = self.run.get(p, 0) + 1
                        if self.run[p] >= 2:
                            self.last_black[p] = now
                    else:
                        self.run[p] = 0
            except Exception:
                time.sleep(0.05)
            time.sleep(0.001)

    def read_line(self):
        if self.mm is None:
            lv = self.gpio()
            self.raw = lv
            return [lv.get(p) == self.black_level() for p in self.pins()]
        lv, now = self.raw, time.monotonic()
        # 12-02 Codex ⑤: 읽기 스레드가 멈추면 last_black이 낡아 00000(선 놓침)으로 보이고 찾기로 움직임 →
        # 마지막 정상 읽기가 SENSOR_STALE_S보다 오래면 None(센서 오류)을 돌려 작업을 정지·실패시킴
        if self.raw_t is None or now - self.raw_t > SENSOR_STALE_S:
            return [None] * len(self.pins())
        return [None if p not in lv else now - self.last_black.get(p, -9.0) <= 0.04 for p in self.pins()]

    # ── 모터 (L298N) ──
    def wheels(self):
        """지금 설정에서 있는 바퀴 → (쪽 L·R, 전진 채널, 후진 채널) (wheel_invert 적용 전)
        보드 2 없음(예전): 보드 1의 왼쪽 = IN1·IN2 → LF, 오른쪽 = IN3·IN4 → RF (LR·RR 없음)
        보드 2 있음 · mirror(기본): 두 보드 같은 값. LF·RF = 보드 1 IN1·IN2·IN3·IN4, LR·RR = 보드 2 (각 IN 홀수 = 전진, 짝수 = 후진)
        보드 2 있음 · side(옵션): 보드 하나 = 한 쪽 바퀴 2개. board1_side 쪽은 보드 1, 반대쪽은 보드 2.
                                  그 보드의 IN1·IN3 = 전진, IN2·IN4 = 후진. IN1·IN2 = 앞(F), IN3·IN4 = 뒤(R)로 봄(미확인)"""
        ins, insb = self.cfg["l298_in"], self.cfg.get("l298_in_b")
        if not (isinstance(insb, list) and len(insb) == 4):
            return {"LF": ("L", ins[0], ins[1]), "RF": ("R", ins[2], ins[3])}
        if self.cfg.get("l298_mode", "mirror") != "side":
            return {"LF": ("L", ins[0], ins[1]), "RF": ("R", ins[2], ins[3]),
                    "LR": ("L", insb[0], insb[1]), "RR": ("R", insb[2], insb[3])}
        lb, rb = (ins, insb) if self.cfg.get("board1_side", "left") == "left" else (insb, ins)
        return {"LF": ("L", lb[0], lb[1]), "LR": ("L", lb[2], lb[3]),
                "RF": ("R", rb[0], rb[1]), "RR": ("R", rb[2], rb[3])}

    def _valid_in(self):
        out = []
        for key in ("l298_in", "l298_in_b"):
            ins = self.cfg.get(key)
            out += [c for c in ins if type(c) is int and 0 <= c <= 15] if isinstance(ins, list) else []
        return out

    def _set(self, ch, v, force=False):
        v = max(0.0, min(1.0, float(v)))
        if force or self._last.get(ch) != v:
            self.pca.duty(ch, v)
            self._last[ch] = v

    def zero_all(self):
        """HAT M1~M4 채널과 L298N IN(보드 1·2)을 모두 0 (시작·예외 때) · 한 채널이 실패해도 나머지 시도(stop과 같음)"""
        return self.stop(force=True)

    def cap(self):
        c = self.cfg.get("pwm_max_pct")
        return min(PWM_CEIL, float(c)) if isinstance(c, (int, float)) and not isinstance(c, bool) else 0.0

    def _side(self, side, pct, only=None):
        """한쪽(왼·오른) 출력 → 그 쪽 바퀴들의 전진·후진 채널 (보드 2가 있으면 mirror = 보드 1·2 같은 값, side = 그 쪽 보드 두 바퀴.
        같은 호출 = 같은 틱). left/right_invert 다음에 wheel_invert(바퀴별로 전진·후진 채널 바꿈).
        only = 바퀴 이름이면 그 바퀴만 출력, 나머지 바퀴는 0 ('바퀴 하나씩 시험')"""
        if self.cfg.get("left_invert" if side == "L" else "right_invert"):
            pct = -pct
        wi = self.cfg.get("wheel_invert") or {}
        on, off = [], []
        for name, (s, f, b) in self.wheels().items():
            if s != side:
                continue
            p = pct if only is None or name == only else 0.0
            if wi.get(name):
                f, b = b, f
            if p > 0:
                on.append((f, p / 100.0)), off.append(b)
            elif p < 0:
                on.append((b, -p / 100.0)), off.append(f)
            else:
                off += [f, b]
        for ch in off:                 # 먼저 반대 방향 채널을 끔
            self._set(ch, 0.0)
        for ch, v in on:
            self._set(ch, v)

    def drive(self, left, right, side_test=False, only=None, cap=None, *, travel_cap=None):
        """좌·우 출력 % (+ 앞, − 뒤). 보정 → 상한 → 방향이 바뀌면 이번 틱은 0 → L298N
        side_test=True('좌·우 한쪽씩 시험'·'바퀴 하나씩 시험')만 상한 SIDE_TEST_MAX, 나머지(주행·손 조종·작업)는 pwm_max_pct(≤ PWM_CEIL)
        cap: 자동 제자리 회전 전용 상한(12-03, Runner.turn_cap() ≤ 70). 없으면 위 규칙
        travel_cap: 주행 상한을 더 낮출 때 쓰는 값. 트림 적용 뒤의 출력에 적용
        only = 바퀴 이름이면 그 바퀴만 돌고 나머지 7채널은 0"""
        if self.errors:
            self.zero_all()
            return
        cap = SIDE_TEST_MAX if side_test else min(float(cap), TURN_CAP_CEIL) if cap is not None else self.cap()
        if travel_cap is not None:
            cap = min(cap, self.cap(), travel_cap)
        outs = {}
        for side, v, trim in (("L", left, self.cfg.get("left_trim", 0)), ("R", right, self.cfg.get("right_trim", 0))):
            v = float(v) * (1.0 + float(trim) / 100.0)
            v = max(-cap, min(cap, v))
            s = (v > 0) - (v < 0)
            if s and self._sign[side] and s != self._sign[side]:
                v, s = 0.0, 0                 # 앞↔뒤 바뀜: 먼저 0을 한 틱
            self._sign[side] = s
            outs[side] = v
            self._side(side, v, only)
        self.out_l, self.out_r = outs["L"], outs["R"]
        self.braking = False

    def stop(self, force=False):
        """정지: L298N IN 모두 0 (보드 1·2 8채널), HAT 모터 채널도 0.
        L298N은 두 입력이 같으면(00이든 11이든) 모두 급정지(fast motor stop, EN 켜짐 기준)이고, 자유 회전은 EN을 끌 때만.
        이 차는 ENA·ENB 점퍼라 IN 00도 급정지 쪽임 (12-02 Codex 점검: 예전 주석 '00 = 자유 회전'은 틀림, 동작은 그대로).
        12-02 Codex ①: 한 채널 쓰기(I²C)가 실패해도 멈추지 않고 나머지 채널을 모두 끄도록 시도. 실패한 채널은
        stop_failed·stop_fail_log에 남기고 목록으로 돌려줌(예외를 밖으로 내지 않음)"""
        failed = []
        for ch in dict.fromkeys(list(self._valid_in()) + list(HAT_MOTOR_CHANNELS)):
            try:
                self._set(ch, 0.0, force)
            except Exception as error:      # I²C 쓰기 실패(OSError 등): 기록하고 다음 채널
                failed.append(ch)
                self._last.pop(ch, None)     # 다음 정지 때 다시 쓰게
                self.stop_fail_log.append({"t": round(time.monotonic(), 3), "ch": ch, "error": str(error)})
        del self.stop_fail_log[:-50]
        self.out_l = self.out_r = 0.0
        self._sign = {"L": 0, "R": 0}
        self.braking = False
        self.stop_failed = failed
        return failed

    def halt(self):
        """주행 중 멈춤: brake_on_stop이면 IN 둘 다 켬(11, 보드 1·2 모두), 아니면 stop()과 같음(IN 00).
        L298N에서는 00·11 모두 급정지라 실제 차이는 미확인(위 stop() 설명). 쓰기가 실패하면 stop()으로 8채널 모두 끄기 시도"""
        if self.cfg.get("brake_on_stop") and not self.errors:
            try:
                for ch in self._valid_in():
                    self._set(ch, 1.0)
            except Exception as error:
                self.stop_fail_log.append({"t": round(time.monotonic(), 3), "ch": ch, "error": str(error)})
                failed = self.stop(force=True)
                self.stop_failed = list(dict.fromkeys([ch, *failed]))
                return self.stop_failed
            self.out_l = self.out_r = 0.0
            self._sign = {"L": 0, "R": 0}
            self.braking = True
            self.stop_failed = []
            return []
        return self.stop()

    # ── 포크 ──
    def fork(self, angle):
        if self.errors:
            raise ValueError("하드웨어 설정 오류로 포크를 움직이지 않습니다: " + " / ".join(self.errors))
        c = self.cfg
        angle = max(0.0, min(180.0, float(angle)))
        lo, hi = c.get("fork_min_us", 500), c.get("fork_max_us", 2600)
        self.pca.pulse_us(c["fork_channel"], lo + (hi - lo) * angle / 180.0)
        self.fork_angle = angle


# ───────── 작업 계획 (H자 · 구간 목록) ─────────
JOBS = {
    "swapA": "A 교체 (A 앞 → A 들기 → OUT1 → S1 → A 내리기 → 가로선 건너 B 앞 XB에서 대기)",
    "swapB": "B 교체 (B 앞 → B 들기 → OUT2 → S2 → B 내리기 → 가로선 건너 A 앞 XA에서 대기)",
}
# (12-09 조민경) 교체 구간 시험: swapA·swapB 계획(XA·XB 대기에서 시작)을 4구간으로 잘라 그대로 실행. 포크 동작 포함.
# AGV는 사람이 손으로 시작 자세에 놓음 → 위치·팔레트 상태 검사 없이 가운데 s2가 선 위(xx1xx)만 확인.
# 놓는 곳 = 바로 앞 구간이 끝나는 자세. 거리는 지도값(R 10·D 11.5) 기준, 회전 중심 위치.
SEG_JOBS = {
    "segA1": "A-1 A 앞 → A 들기 → 180° (놓기: XA 십자에 회전 중심, 북쪽(A)을 봄 · 포크: 팔레트 없음, 높이 무관(시작하면 아래로) · A 도크에 팔레트 · 끝: A 정지선 {rd}cm 아래, 남쪽을 봄, A 팔레트 들고 포크 위)",
    "segA2": "A-2 → OUT1 내려놓기 → 180° (놓기: A 정지선 {rd}cm 아래 왼쪽 선 위, 남쪽(OUT1)을 봄 · 포크: 팔레트 있음, 포크 위 · OUT1 비움 · 끝: OUT1 정지선 {rd}cm 위, 북쪽을 봄, 팔레트 없음·포크 아래)",
    "segA3": "A-3 → S1 빈 팔레트 들기 → 후진 → 90° (놓기: OUT1 정지선 {rd}cm 위 왼쪽 선 위, 북쪽을 봄 · 포크: 팔레트 없음, 포크 아래 · S1에 빈 팔레트 · 끝: S1 갈림 십자에 회전 중심, 북쪽(A)을 봄, 빈 팔레트 들고 포크 위)",
    "segA4": "A-4 → A에 내려놓기 → 후진 → B 앞(XB) 대기 (놓기: S1 갈림 십자에 회전 중심, 북쪽(A)을 봄 · 포크: 빈 팔레트 있음, 포크 위 · 끝: XB 십자에 회전 중심, 북쪽(B)을 봄, 팔레트 없음·포크 아래)",
    "segB1": "B-1 B 앞 → B 들기 → 180° (놓기: XB 십자에 회전 중심, 북쪽(B)을 봄 · 포크: 팔레트 없음, 높이 무관(시작하면 아래로) · B 도크에 팔레트 · 끝: B 정지선 {rd}cm 아래, 남쪽을 봄, B 팔레트 들고 포크 위)",
    "segB2": "B-2 → OUT2 내려놓기 → 180° (놓기: B 정지선 {rd}cm 아래 오른쪽 선 위, 남쪽(OUT2)을 봄 · 포크: 팔레트 있음, 포크 위 · OUT2 비움 · 끝: OUT2 정지선 {rd}cm 위, 북쪽을 봄, 팔레트 없음·포크 아래)",
    "segB3": "B-3 → S2 빈 팔레트 들기 → 후진 → 90° (놓기: OUT2 정지선 {rd}cm 위 오른쪽 선 위, 북쪽을 봄 · 포크: 팔레트 없음, 포크 아래 · S2에 빈 팔레트 · 끝: S2 갈림 십자에 회전 중심, 북쪽(B)을 봄, 빈 팔레트 들고 포크 위)",
    "segB4": "B-4 → B에 내려놓기 → 후진 → A 앞(XA) 대기 (놓기: S2 갈림 십자에 회전 중심, 북쪽(B)을 봄 · 포크: 빈 팔레트 있음, 포크 위 · 끝: 가로선 위 XA에서 B 쪽으로 약 {bx}cm(= D − 'B 교체 마지막 우회전 전 전진'), 북쪽을 보려 함, 팔레트 없음·포크 아래 — 실제 자세 확인 필요)",
}
JOBS.update(SEG_JOBS)
# 짧은 실물 시험 (12-01): 포크·팔레트 상태·AGV 위치를 바꾸지 않음. 시작 검사는 가운데 s2가 선 위(xx1xx)만
TEST_JOBS = {
    "testLine": "직선 따라가기 (시험 · 지금 자리에서 선 따라 앞으로 → 다음 11111에서 정지 · 120 cm 넘으면 실패)",
    "testTurnL": "제자리 90° 왼쪽 (시험 · 회전 중심을 십자 위에 · 첫 새 선 확정·정지 확인이면 끝 · 90° 상한 시간 넘으면 실패)",
    "testTurnR": "제자리 90° 오른쪽 (시험 · 회전 중심을 십자 위에 · 첫 새 선 확정·정지 확인이면 끝 · 90° 상한 시간 넘으면 실패)",
    "testTurn180": "제자리 180° (시험 · 오른쪽으로 돎 · 곁가지 없는 곧은 선에서 · 180° 상한 시간 넘으면 실패)",
}
JOBS.update(TEST_JOBS)
TEST_LINE_MAX_CM = 120.0   # 직선 따라가기 시험 상한 거리 (넘으면 실패로 정지)


def job_texts(g):
    """화면 작업 설명: 구간 카드의 {rd} = 정지선에서 나온 뒤 회전 중심까지 거리(R_CM + D_CM, 현재 설정값)
    {bx} = B-4 끝 회전 중심이 XA에서 B 쪽으로 떨어진 거리(D_CM − B_LAST_ALIGN_CM, 0 미만이면 A 바깥쪽)"""
    rd = f"{float(g['R_CM']) + float(g['D_CM']):g}"
    bx = f"{round(float(g['D_CM']) - float(g['B_LAST_ALIGN_CM']), 1):g}"
    return {k: v.replace("{rd}", rd).replace("{bx}", bx) for k, v in JOBS.items()}


def plan_segment(job, g):
    """(12-09) 구간 시험: XA·XB 대기에서 시작하는 swapA·swapB 계획을 4구간으로 잘라 그 구간만 돌려줌.
    경계 = ① 시작~도크 나오기 180° ② 도크→OUT~OUT 나오기 180° ③ OUT→S~S 나오기 90° ④ S→도크~반대쪽 앞 대기"""
    dock, part = job[3], int(job[4])
    L = LANES[dock]
    full = plan_job(f"swap{dock}", {"pos": L["xpt"]}, g, check_pallets=False)
    starts = [0]
    for name in (f"{dock} → {L['out']}", f"{L['out']} → {L['sp']}", f"{L['sp']} → {dock}"):
        starts.append(next(i for i, s in enumerate(full) if s["group"] == name))
    starts.append(len(full))
    if starts != sorted(starts) or len(set(starts)) != 5:
        raise ValueError(f"{job} 구간 나누기 실패 (계획 구조가 바뀜)")
    return full[starts[part - 1]:starts[part]]


def plan_test(job):
    """시험 작업 → 구간 1개 (기존 follow·turn 동작 그대로)"""
    group = TEST_JOBS[job].split(" (")[0]
    if job == "testLine":
        return [dict(group=group, k="follow", pt="-", heading="앞", skip_start=True,
                     marks=[{"name": "다음 11111", "pat": MARK, "cm": TEST_LINE_MAX_CM, "end": "stop", "free": True}])]
    deg, side = {"testTurnL": (90, "L"), "testTurnR": (90, "R"), "testTurn180": (180, "R")}[job]
    return [dict(group=group, k="turn", pt="-", deg=deg, side=side, to="새 선", n_line=int(V4["TURN_N_LINE"]))]


def lane_marks(L, heading, y_from, y_to, g):
    """세로선 위에서 센서가 y_from → y_to(도크 정지선에서 아래로 cm)로 갈 때 사이에 있는 갈림길 십자 (차례대로, 모두 11111)"""
    marks = [("가로선 갈림", float(g["CROSS_FROM_DOCK_CM"]), J_OF[L["xpt"]]), (f"{L['sp']} 갈림", sp_from_dock(g), J_OF[L["jpt"]])]
    if heading == "S":
        sel = sorted((m for m in marks if y_from < m[1] < y_to), key=lambda m: m[1])
        return [{"name": n, "pat": MARK, "cm": round(y - y_from, 2), "end": None, "j": j} for n, y, j in sel]
    sel = sorted((m for m in marks if y_to < m[1] < y_from), key=lambda m: -m[1])
    return [{"name": n, "pat": MARK, "cm": round(y_from - y, 2), "end": None, "j": j} for n, y, j in sel]


def plan_job(job, state, g, check_pallets=True):
    """작업 → 구간 목록. 각 구간 {"group", "k", "pt", ..., "ev_start", "ev_end"}
    k: fork(포크) / back_out(정지선에서 R 후진) / turn(제자리 90°·180°) / follow(따라가기 + 예상 표식 차례)
       / align(D 전진, 회전 중심 맞춤) / back_line(S 나오기: 세로선 11111까지 후진) / wait(대기)
    ev_start·ev_end: 구간 시작·끝에 보낼 agv/event 이름 (연동_MQTT_v4.md 2절 · 아직 발행 안 함)
    시작 위치: XA·XB(가로선 십자 대기, 11-30) 또는 A·B(도크 정지선 안)
    check_pallets: 화면 시험 = 로컬 팔레트 상태 검사. MQTT 작업(나중)은 MES 기준이라 False로 부름"""
    if job not in ("swapA", "swapB"):
        raise ValueError("모르는 작업입니다.")
    dock = job[-1]
    pos = state.get("pos")
    if pos not in POSITIONS:
        raise ValueError("AGV가 어디 있는지 몰라요. 화면 'AGV 위치'에서 지금 위치(A 앞·B 앞 대기 또는 도크 안)를 고르세요.")
    L = LANES[dock]
    out, sp, other = L["out"], L["sp"], L["other"]
    Lo = LANES[other]
    if pos == other:
        raise ValueError(f"AGV가 {other} 도크 안에 있어요. 먼저 손 조종으로 {other} 앞 대기 위치({Lo['xpt']})로 옮기고 'AGV 위치'를 고치세요.")
    if check_pallets:
        if state.get(out):
            raise ValueError(f"{out}이 차 있어요. 비운 뒤 '팔레트 상태'를 고치세요. (v4는 같은 쪽 OUT만 씀)")
        if not state.get(sp):
            raise ValueError(f"{sp}에 빈 팔레트가 없어요. 채운 뒤 '팔레트 상태'를 고치세요. (v4는 같은 쪽 S만 씀)")
    D, R, C = float(g["D_CM"]), float(g["R_CM"]), float(g["CROSS_FROM_DOCK_CM"])
    SPy, OUTy, BR, GAP = sp_from_dock(g), float(g["OUT_FROM_DOCK_CM"]), float(g["SP_BRANCH_CM"]), float(g["LANE_GAP_CM"])
    segs = []

    def add(group, k, pt, **kw):
        segs.append(dict(group=group, k=k, pt=pt, **kw))

    def stop(at, cm):
        return {"name": f"{at} 정지선", "pat": MARK, "cm": round(cm, 2), "end": "stop", "j": J_OF.get(at)}   # S1·S2 끝 = 번호 없음

    def leave_end(at, heading_in):
        """세로선 끝(A·B·OUT)에서 나오기: 정지선에서 R 후진 → 제자리 180° (12-10 조민경: 오른쪽 1.7초 시간 회전)"""
        add(f"{at}에서 나오기", "back_out", at, at=at, cm=R)
        sec = 1.6 if at == "OUT2" else 1.7          # (12-10 조민경) OUT2에서 나올 때만 1.6초
        add(f"{at}에서 나오기", "spin", at, side="R", sec=sec, to=OPP[heading_in])

    def cross_over(Lf, Lt, heading_in, group, ev_start=None, align_cm=D):
        """Lf 선의 가로선 십자(회전 중심이 십자 위, heading_in을 봄) → 90° → 가로선 따라 Lt 선 11111 → D 전진 → 90° 북쪽.
        끝나면 회전 중심이 Lt 선 가로선 십자 위, 북쪽을 봄 (= Lt 도크 앞 대기 자세)"""
        add(group, "turn", Lf["xpt"], deg=90, side=turn_side(heading_in, Lf["cross"]), to=Lf["cross"], ev_start=ev_start)
        add(group, "follow", Lt["xpt"], heading=Lf["cross"],
            marks=[{"name": f"{Lt['lane']}(세로선)", "pat": MARK, "cm": round(GAP - D, 2), "end": "line", "j": J_OF[Lt["xpt"]]}])
        if align_cm > 0:
            add(group, "align", Lt["xpt"], cm=align_cm, allow_lost=True)
        add(group, "turn", Lt["xpt"], deg=90, side=turn_side(Lf["cross"], "N"), to="N")

    # ⓪ 대기 위치 → X 정지선 (포크 내린 채 진입)
    if pos in WAIT_POS:
        add(f"{dock} 진입 준비", "fork", pos, at=pos, op="low")
        if WAIT_POS[pos] == other:                       # 예외: 반대쪽 도크 앞에서 대기 중 → 가로선 건너기 먼저
            cross_over(Lo, L, "N", f"{other} 앞 → {dock} 앞", ev_start="MOVING")
            ev0 = None
        else:
            ev0 = "MOVING"
        add(f"{L['xpt']} → {dock}", "follow", dock, heading="N", marks=lane_marks(L, "N", C - D, 0.0, g) + [stop(dock, C - D)],
            ev_start=ev0, ev_end="AT_DOCK", extra_s=0.1)
    # ① X 들기 → X에서 나오기 → 같은 쪽 OUT
    add(f"{dock} 들기", "fork", dock, at=dock, op="lift", ev_end="LIFTED",
        ev_start="AT_DOCK" if pos == dock else None)            # 도크 안에서 시작하면 바로 AT_DOCK
    leave_end(dock, "N")
    segs[-2]["ev_start"] = "MOVING"
    y = R + 2 * D
    add(f"{dock} → {out}", "follow", out, heading="S", marks=lane_marks(L, "S", y, OUTy, g) + [stop(out, OUTy - y)],
        ev_end="AT_OUT")
    add(f"{out} 내리기", "fork", out, at=out, op="drop", ev_end="DROPPED")
    # ② OUT에서 나오기 → S 갈림에서 90° → S
    out_to_sp = f"{out} → {sp}"
    leave_end(out, "S")
    segs[-2]["ev_start"] = "MOVING"
    y = OUTy - R - 2 * D
    add(out_to_sp, "follow", L["jpt"], heading="N",
        marks=lane_marks(L, "N", y, SPy, g) + [{"name": f"{sp} 갈림", "pat": MARK, "cm": round(y - SPy, 2), "end": "T",
                                                "j": J_OF[L["jpt"]]}])
    if dock != "B":
        add(out_to_sp, "align", L["jpt"], cm=D)
    add(out_to_sp, "turn", L["jpt"], deg=90, side=turn_side("N", L["spside"]), to=L["spside"])
    add(f"{out} → {sp}", "follow", sp, heading=L["spside"], marks=[stop(sp, BR - D)], ev_end="AT_SPARE")
    add(f"{sp} 들기", "fork", sp, at=sp, op="lift", ev_end="LIFTED")
    # ③ S 나오기: 후진 → 세로선 11111 → D 전진 → 90° → X
    add(f"{sp} 나오기", "back_line", L["jpt"], at=sp, cm=BR, ev_start="MOVING")
    add(f"{sp} 나오기", "align", L["jpt"], cm=D)
    add(f"{sp} 나오기", "turn", L["jpt"], deg=90, side=turn_side(L["spside"], "N"), to="N")
    y = SPy - D
    add(f"{sp} → {dock}", "follow", dock, heading="N", marks=lane_marks(L, "N", y, 0.0, g) + [stop(dock, y)],
        ev_end="AT_DOCK", lower_after_cross=True)
    add(f"{dock} 내리기", "fork", dock, at=dock, op="drop", ev_end="DROPPED")
    # ④ 빈 팔레트 내려놓은 뒤 후진하여 반대편 대기소 이동
    add(f"{dock} 나오기", "back_line", L["xpt"], at=dock, cm=C)
    add(f"{dock} → {L['xpt']}", "align", L["xpt"], cm=D, ev_end="DONE")
    cross_over(L, Lo, "N", f"{other} 앞으로",
               align_cm=float(g["B_LAST_ALIGN_CM"]) if dock == "B" else D)   # (12-09 조민경) B 교체 마지막 우회전만 따로
    add(f"{other} 앞 대기", "wait", Lo["xpt"], at=Lo["xpt"])
    return segs


def seg_label(s):
    ev = "".join(f" [{w} {s[key]}]" for key, w in (("ev_start", "시작"), ("ev_end", "끝")) if s.get(key))
    return _seg_label(s) + ev


def _seg_label(s):
    k = s["k"]
    if k == "fork":
        return f"{s['at']} 포크 " + {"lift": "들기", "drop": "내리기", "low": "아래로(진입 준비)", "none": "없음"}[s["op"]]
    if k == "back_out":
        return f"{s['at']} 정지선에서 {s['cm']:g} cm 후진"
    if k == "spin":
        return f"제자리 {'오른쪽' if s['side'] == 'R' else '왼쪽'} {s['sec']:g}초 회전 → {s['to']} 방향"
    if k == "turn":
        return (f"제자리 {s['deg']}° {'왼쪽' if s['side'] == 'L' else '오른쪽'} → {s['to']} 방향 "
                f"(새 선 {s.get('n_line', V4['TURN_N_LINE'])}번째)")
    if k == "follow":
        return f"따라가기({s['heading']}): " + " → ".join(f"{j_tag(m)} {m['pat']} @{m['cm']:g}cm" for m in s["marks"])
    if k == "align":
        return f"{s['cm']:g} cm 전진 (회전 중심 맞춤{', 00000 허용' if s.get('allow_lost') else ''})"
    if k == "back_line":
        return f"{s['at']}에서 후진 → 세로선 11111 (@{s['cm']:g}cm)"
    if k == "wait":
        return f"{s['at']} 대기"
    return k


# ───────── 주행 ─────────
class Runner:
    def __init__(self, hw, sim, loop=True):
        self.hw = hw
        self.cfg = hw.cfg
        self.sim = sim
        self.g = json.loads(json.dumps(V4))
        self.g["CM_PER_SEC"] = {float(k): float(v) for k, v in self.g["CM_PER_SEC"].items()}
        self.set, self.set_err = load_settings(hw.cfg)
        settings_to_g(self.set, self.g)                    # (12-06) 화면 주행 설정의 거리·판정 값 → g
        self.set_history = deque(maxlen=20)                # (12-06) 설정 변경 기록 최근 20줄 (파일 LOG_DIR/settings_history.txt)
        self.log_warn = None                               # (12-06) 기록·설정 기록 저장 실패 경고 (주행은 막지 않음)
        self.last_log_file = None
        self.seg_log = []                                  # (12-06) 구간별 시작·끝 기록 (요약 표용, 주행 판정에는 안 씀)
        self.summary = None                                # (12-06) 작업 끝 요약 표
        try:
            if LOG_DIR is not None and (LOG_DIR / HISTORY_FILE).exists():
                self.set_history.extend((LOG_DIR / HISTORY_FILE).read_text(encoding="utf-8").splitlines()[-20:])
        except OSError:
            pass
        self.state = load_json(STATE_FILE, STATE_DEFAULT)
        if self.state.get("pos") not in POSITIONS:
            self.state["pos"] = None
        self.lock = threading.RLock()
        self.active = False
        self.job = None
        self.token = None
        self.segs = []
        self.si = 0
        self.sg = {}
        self.report = None
        self.fail = None              # 마지막 실패 (확인 전에는 새 작업·포크 막음)
        self.log = []
        self.samples = deque(maxlen=3000)
        self.mark_events = []         # 표식 판정 (실제 입력 + 판정 시점)
        self.turn_events = []         # 회전 결과
        self.search_events = []       # 따라가기 좌우 찾기 결과 (12-02 · 회전 되돌아 찾기는 turn_events search에)
        self.agv_events = []          # 구간 시작·끝의 agv/event 이름 (연동_MQTT_v4.md · 아직 발행 안 함)
        self.pattern_log = []         # 패턴이 바뀐 시점 (실제 GPIO 값 포함)
        self.applied = None
        self.alive = 0.0
        self.started = 0.0
        self.line = [None] * N_SENS
        self._last_pat = None
        self._prev_t = None
        self.reason = "대기"
        self.fault = None
        self.manual = None
        self._spin = None             # 손 조종 제자리 회전 측정 중 (첫 출력 틱부터)
        self.turn_meas = None         # 마지막 손 조종 제자리 회전 {side, sec, pct}
        self.sensor_seen_at = [None] * N_SENS
        self.stop_seq = 0             # 12-02 Codex ②: 정지할 때마다 +1. 화면은 손 조종·시험 요청에 마지막으로 본 번호를 같이 보냄
        self.stale_manual = 0         # 정지 전에 만들어진(번호가 옛것인) 손 조종·시험 요청을 무시한 횟수
        for k in ("fork_low", "fork_high"):
            if self.set.get(k) is None:
                self.set[k] = SETTINGS_DEFAULT[k]
        if hw.stop_failed:
            self._record_stop_fault(hw.stop_failed)
        if not (hw.errors or self.fault or self.set_err):
            hw.fork(self.set["fork_low"])             # 시작할 때 포크 아래
        self._reset()
        if loop:
            threading.Thread(target=self._loop, daemon=True).start()

    def _reset(self):
        self.bias = 0.0
        self._bias_t = None
        self.last_pos = 0.0
        self._corr_last = 0.0      # (12-03) 마지막 따라가기 보정값 — 통과 교차점에서 그대로 유지
        self.moving_since = None
        self.start_t = None        # (12-06 20시) 정지에서 출발한 시각 (START_LAG_S 거리 적산용)
        self.settle_until = 0.0

    def _log(self, message):
        self.log.append([time.strftime("%H:%M:%S"), message])
        del self.log[:-300]
        print("  ·", message, flush=True)

    def sp(self):
        return float(self.set["speed"])

    def turn_rate(self, side):
        """제자리 회전 초당 각도 (12-03 좌우 분리): side "L"/"R". 설정 turn_deg_per_s_l/_r(실측 적용값)이 있으면 그것,
        없으면 V4 TURN_DEG_PER_S_L/_R → (값, "실측"/"기본")"""
        sfx = "l" if side == "L" else "r"
        v = self.set.get(f"turn_deg_per_s_{sfx}")
        if isinstance(v, (int, float)) and not isinstance(v, bool) and TURN_RATE_RANGE[0] <= v <= TURN_RATE_RANGE[1]:
            return float(v), "실측"
        return float(self.g[f"TURN_DEG_PER_S_{sfx.upper()}"]), "기본"

    def turn_rates(self):
        return {s: dict(zip(("value", "source"), self.turn_rate(s))) for s in ("L", "R")}

    # ── 손 조종 제자리 회전 시간 측정 (12-02) ──
    def _spin_tick(self, now, m):
        """손 조종이 출력을 낸 틱마다: 제자리 회전(fwd 0·turn ≠ 0)만이면 첫 출력 틱부터 시간을 잼. 앞뒤·대각선·다른 시험·
        반대 방향이 섞이면 이번 누름은 저장 안 함"""
        if m.get("kind") != "drive":       # 한쪽·바퀴 시험: 측정 안 함 (진행 중이던 것도 버림)
            self._spin = None
            return
        spin = m.get("fwd") == 0 and m.get("turn") in (-1, 1)
        if self._spin is None:
            self._spin = {"side": None, "t0": None, "pct": None, "mixed": False}
        run = self._spin
        if not spin:
            run["mixed"] = True
            return
        side = "R" if m["turn"] > 0 else "L"
        if run["side"] is not None and side != run["side"]:
            run["mixed"] = True
        if run["t0"] is None and self.hw.out_l != 0:
            run.update(side=side, t0=now, pct=round(abs(self.hw.out_l), 1))
        elif run["pct"] is not None and round(abs(self.hw.out_l), 1) != run["pct"]:
            run["mixed"] = True       # 누르는 중 출력이 바뀜

    def _spin_end(self, now):
        """누름이 끝남(버튼 뗌·MANUAL_HOLD_S 만료·정지). now = None이면 저장하지 않고 버림"""
        run, self._spin = self._spin, None
        if now is None or not run or run["t0"] is None or run["mixed"]:
            return
        sec = now - run["t0"]
        if sec < SPIN_MIN_S:
            return
        self.turn_meas = {"side": run["side"], "sec": round(sec, 2), "pct": run["pct"]}
        self._log(f"손 조종 제자리 회전 · {'왼쪽' if run['side'] == 'L' else '오른쪽'} · {sec:.2f}초 · 출력 {run['pct']:g}%")

    def set_turn_rate(self, deg_per_s, side=None):
        """'이 값으로 적용': 실제로 돈 각도 ÷ 측정 시간 → 측정한 방향만 agv_v4_settings.json turn_deg_per_s_l/_r
        (50~400, 작업 중 불가). side가 없으면 마지막 측정(turn_meas)의 방향"""
        with self.lock:
            if self.active:
                raise ValueError("작업 중에는 적용할 수 없어요.")
            side = side or (self.turn_meas or {}).get("side")
            if side not in ("L", "R"):
                raise ValueError("어느 방향을 잰 값인지 몰라요. 손 조종 ⟲·⟳로 먼저 재세요.")
            lo, hi = TURN_RATE_RANGE
            if not isinstance(deg_per_s, (int, float)) or isinstance(deg_per_s, bool) or not lo <= deg_per_s <= hi:
                raise ValueError(f"초당 각도는 {lo:g}~{hi:g}°/초만 됩니다.")
            key = f"turn_deg_per_s_{side.lower()}"
            cand = dict(self.set, **{key: round(float(deg_per_s), 1)})
            bad = validate_settings(cand, self.cfg)
            if bad:
                raise ValueError("설정 거부: " + " / ".join(bad))
            save_json(SET_FILE, cand)
            self.set = cand
            self._log(f"제자리 회전 초당 각도 적용({'왼쪽' if side == 'L' else '오른쪽'}): {self.set[key]:g}°/초 "
                      f"(실측 · 기본 {float(self.g['TURN_DEG_PER_S_' + side]):g})")
            return self.snapshot()

    def v(self, pct=None):
        return cps(self.sp() if pct is None else pct, self.g["CM_PER_SEC"])

    def ready(self):
        return bool(self.cfg.get("floor_ok"))

    def _blocked(self):
        if self.hw.errors:
            return "하드웨어 설정 오류: " + " / ".join(self.hw.errors)
        if self.fault:
            return self.fault
        return None

    def _seg(self):
        return self.segs[self.si] if self.si < len(self.segs) else None

    # ── 루프 ──
    def _loop(self):
        period = 1.0 / LOOP_HZ
        while True:
            t0 = time.monotonic()
            with self.lock:
                try:
                    self._tick(time.monotonic())     # 12-03: 판정용 시각은 잠금을 잡은 뒤 다시 읽음 (잠금 대기만큼 낡지 않게)
                except Exception as error:
                    was_active = self.active
                    self.active = False
                    self.manual = None
                    self._spin = None
                    self.stop_seq += 1
                    self.fault = f"주행 루프 오류: {error}"
                    try:
                        if was_active:
                            self._fail(time.monotonic(), self.fault)
                        else:
                            self._stop_hw()
                    except Exception:
                        pass
            time.sleep(max(0.0, period - (time.monotonic() - t0)))

    def _tick(self, now):
        line = self.hw.read_line()
        self.line = line
        pat = pattern(line)
        for i, v in enumerate(line):
            if v:
                self.sensor_seen_at[i] = now
        if not self.active:
            self._prev_t = now
            m = self.manual
            if m is not None:
                if now - m["t"] < MANUAL_HOLD_S and not self._blocked():
                    l, r = self._manual_lr(m)
                    self.hw.drive(l, r, side_test=(m["kind"] in ("side", "wheel")), only=m.get("wheel"))
                    self._spin_tick(now, m)
                    self.reason = f"손 조종 · 좌 {self.hw.out_l:+.0f}% · 우 {self.hw.out_r:+.0f}% · {pat}"
                else:
                    self.manual = None
                    self._stop_hw()
                    self._spin_end(now)          # MANUAL_HOLD_S 만료(신호 끊김)·막힘 → 여기까지 잰 시간
                    self.reason = "손 조종 멈춤"
            return
        if self._prev_t is None:
            self._prev_t = now
        if pat != self._last_pat:
            self._last_pat = pat
            self.pattern_log.append({"t": round(now - self.started, 3), "pat": pat, "seg": self.si + 1,
                                     "raw": [self.hw.raw.get(p) for p in self.hw.pins()]})
            del self.pattern_log[:-5000]
        if now - self.alive >= HEARTBEAT_S:
            return self._fail(now, "화면 연결이 끊겨 정지했습니다.")
        if now - self.started >= JOB_MAX_S:
            return self._fail(now, "작업 시간이 너무 길어 정지했습니다.")
        if any(v is None for v in line):
            return self._fail(now, "센서 입력이 끊겨 정지했습니다.")
        seg = self._seg()
        if seg["k"] in ("follow", "back_out", "back_line", "align"):
            off_line = pat == "00000"
            if off_line and not self.sg.get("off_line"):
                self.sg["lost_n"] = self.sg.get("lost_n", 0) + 1
            self.sg["off_line"] = off_line
        getattr(self, "_s_" + seg["k"])(now, line, pat, seg, self.sg)
        self._prev_t = now
        if self.active and (not self.samples or now - self.samples[-1]["_t"] >= 0.1):
            self.samples.append({"_t": now, "t": round(now - self.started, 2), "line": pat,
                                 "l": round(self.hw.out_l, 1), "r": round(self.hw.out_r, 1),
                                 "seg": self.si + 1, "k": seg["k"], "cm": round(self.sg.get("cm", 0.0), 1),
                                 "why": self.reason})

    @staticmethod
    def _manual_lr(m):
        if m["kind"] in ("side", "wheel"):          # wheel: 그 바퀴 쪽만 출력, 다른 바퀴는 drive(only=)가 0으로
            return (m["pct"], 0.0) if m["side"] == "L" else (0.0, m["pct"])
        p, f, t = m["pct"], m["fwd"], m["turn"]
        if f and not t:
            return f * p, f * p
        if t and not f:
            return t * p, -t * p                      # 제자리 회전 (오른쪽 = 왼쪽 앞으로·오른쪽 뒤로)
        if f and t:
            outer, inner = f * p, f * p * 0.5         # 대각선: 바깥쪽 그대로, 안쪽 절반 (반대로 안 돎)
            return (outer, inner) if t > 0 else (inner, outer)
        return 0.0, 0.0

    # ── 기본 동작 (모두 hw.drive / hw.halt 를 지남) ──
    def _drive(self, now, direction=1, pct=None, corr=0.0):
        """직진·후진: L = 기본 + 보정, R = 기본 − 보정. 한쪽이 반대로 돌지 않게 0에서 자름
        기본이 상한(50)이면 바깥 바퀴는 hw.drive에서 50으로 잘려 안쪽 바퀴만 줄어듦 → 안쪽이 약 46% 미만이면 멈출 수 있음(12-01)"""
        if self.moving_since is None:
            self.moving_since = self.start_t = now
        kick = KICK_PCT if now - self.moving_since < KICK_S else 0
        base = (self.sp() if pct is None else float(pct)) + kick
        left, right = direction * base + corr, direction * base - corr
        if direction > 0:
            left, right = max(0.0, left), max(0.0, right)
        else:
            left, right = min(0.0, left), min(0.0, right)
        self.hw.drive(left, right)

    def turn_cap(self):
        """자동 제자리 회전 상한 = min(turn_cap_pct, turn_cap_limit, 70) (12-03)"""
        return turn_cap_of(self.set, self.cfg)

    def turn_pct(self, side):
        return float(self.set["turn_speed_right" if side == "R" else "turn_speed_left"])

    def _rotate(self, now, side, pct=None):
        """자동 제자리 회전(회전·맞춤·좌우 찾기): 오른쪽 = 왼쪽 앞으로·오른쪽 뒤로, 왼쪽 = 반대 (반대 부호는 여기서만).
        12-03: 출발 킥 없음, 상한 = turn_cap(). pct 없으면 그 방향 탐색 출력 turn_speed_left/right"""
        if self.moving_since is None:
            self.moving_since = self.start_t = now
        p = self.turn_pct(side) if pct is None else float(pct)
        cap = self.turn_cap()
        
        if side == "R":
            left_p = max(TURN_MIN_PCT, p - 3.0)
            self.hw.drive(left_p, -p, cap=cap)
        else:
            self.hw.drive(-p, p, cap=cap)


    def _halt(self, now=None):
        """멈춤. 12-03: 정지 쓰기 실패(stop_failed)면 fault로 막고 작업을 실패로 끝냄 → True (호출한 쪽은 바로 return, 재구동 금지)"""
        failed = self.hw.halt()
        self.moving_since = None
        if failed:
            self._record_stop_fault(failed)
            if self.active:
                self._fail(time.monotonic() if now is None else now, self.fault, code="정지 쓰기 실패")
            return True
        return False

    def _advance(self, now):
        """직진·후진 거리 추정: 지난 틱에 낸 좌·우 출력 평균 → CM_PER_SEC (임시값) × 시간"""
        dt = max(0.0, min(0.05, now - (self._prev_t if self._prev_t is not None else now)))
        add = self.v((abs(self.hw.out_l) + abs(self.hw.out_r)) / 2.0) * dt
        lag = float(self.g.get("START_LAG_S") or 0.0)
        if lag > 0 and self.start_t is not None:      # (12-06 20시) 정지 출발 직후 과대 추정 보정: 0 → 1 선형
            add *= max(0.0, min(1.0, (now - self.start_t) / lag))
        self.sg["cm"] += add

    def _time_cap(self, cm):
        return cm / max(0.5, self.v()) * float(self.g["SEG_TIME_FACTOR"]) + 1.0

    def _start_seg(self, now):
        self.sg = {"t0": now, "cm": 0.0, "pat": None, "n": 0, "hold": None, "rn": 0, "mi": 0,
                   "left": False, "lost_t": None, "lost_cm": None}
        seg = self._seg()
        if seg is not None:
            self.seg_log.append({"no": self.si + 1, "name": seg["group"], "kind": seg["k"], "label": seg_label(seg),
                                 "_t0": now})          # (12-06) 요약 표용 기록
            self._log(f"구간 {self.si + 1}/{len(self.segs)} · {seg['group']} · {seg_label(seg)}")
            self._agv_event(now, seg.get("ev_start"))

    def _close_seg(self, now):
        """(12-06) 열린 구간 기록을 닫음: 걸린 시간·추정 거리·선 놓침 최대·회전 직후 방향 보정 횟수 (기록만)"""
        if self.seg_log and "_t0" in self.seg_log[-1]:
            rec = self.seg_log[-1]
            rec.update(s=round(now - rec.pop("_t0"), 2), cm=round(float(self.sg.get("cm", 0.0)), 1),
                       lost_max_cm=round(float(self.sg.get("lost_max", 0.0)), 1), nudges=int(self.sg.get("nudge_n", 0)))
            rec.update(lost_n=self.sg.get("lost_n", 0), quick_n=self.sg.get("quick_pulses", 0),
                       sweep_n=self.sg.get("sweep_n", 0))
            if "steer_n" in self.sg:
                rec["_steer_n"] = int(self.sg["steer_n"])   # (12-06 20시) 꺾기 시작 횟수 (요약 steer_n)

    def _agv_event(self, now, name):
        """agv/event 이름 기록 (나중에 MQTT로 보낼 자리 · 지금은 기록만)"""
        if name:
            self.agv_events.append({"t": round(now - self.started, 3), "seg": self.si + 1, "name": name})
            self._log(f"agv/event {name} (기록만, 발행 안 함)")

    def _next(self, now):
        seg = self._seg()
        if seg is not None:
            self._agv_event(now, seg.get("ev_end"))
        self._close_seg(now)
        self.si += 1
        if self.si >= len(self.segs):
            return self._finish("완료", "계획이 끝났습니다.", now)
        self._start_seg(now)

    def _raw(self):
        return [self.hw.raw.get(p) for p in self.hw.pins()]

    def _raw_pattern(self):
        levels, black = self.hw.raw, self.hw.black_level()
        return pattern([levels[p] == black if levels.get(p) in (0, 1) else None for p in self.hw.pins()])

    def _event(self, now, seg, name, pat, exp_cm):
        self.mark_events.append({"t": round(now - self.started, 3), "seg": self.si + 1, "group": seg["group"],
                                 "k": seg["k"], "name": name, "pat": pat, "raw": self._raw(), "n": self.sg.get("n"),
                                 "est_cm": round(self.sg["cm"], 2), "exp_cm": exp_cm,
                                 "motor_l": round(self.hw.out_l, 1), "motor_r": round(self.hw.out_r, 1)})
        del self.mark_events[:-500]

    def _lost_over(self, now, line, sg, where):
        """00000 허용 범위를 넘었으면 실패 문구, 아니면 None. L/R 단독 검정도 선을 본 것으로 처리."""
        if any(line):
            sg["lost_t"] = sg["lost_cm"] = None
            return None
        if sg["lost_t"] is None:
            sg["lost_t"], sg["lost_cm"] = now, sg["cm"]
        moved, held = sg["cm"] - sg["lost_cm"], now - sg["lost_t"]
        sg["lost_max"] = max(sg.get("lost_max", 0.0), moved)      # (12-06) 요약 기록만
        if moved > float(self.g["LOST_MAX_CM"]) or held > float(self.set["lost_stop_s"]):
            return f"{where}: 선 놓침(00000) {moved:.1f} cm · {held:.2f}초 — 허용 {self.g['LOST_MAX_CM']} cm·{self.set['lost_stop_s']}초 초과"
        return None

    def _lost(self, now, line, sg, where):
        """00000 허용 범위를 넘으면 True(바로 실패 처리함) — 후진·정렬 전진용 (좌우 찾기 없음)"""
        msg = self._lost_over(now, line, sg, where)
        if msg:
            self._fail(now, msg)
            return True
        return False

    # ── 좌우 찾기 (12-02): 따라가기 중 선 놓침 → 정지 → 마지막 선 쪽 SEARCH_SWEEP_DEG → 반대쪽 −SEARCH_SWEEP_DEG → 가운데로.
    #    ON_LINE(s2 검정·L/R 흰색) FOUND_N 연속이면 찾음 → 따라가기 이어서(거리·표식 이어서). 구간당 SEARCH_TRIES번, SEARCH_SWEEP_S 상한
    def _sweep_start(self, now, seg, sg, msg):
        if self._halt(now):
            return
        first = "R" if self.last_pos > 0 else "L"        # 마지막 보정 방향(선이 있던 쪽) 먼저 · 가운데(0)면 왼쪽 먼저
        sg["tries"] = sg.get("tries", 0) + 1
        sg["sweep_n"] = sg.get("sweep_n", 0) + 1
        # 12-03: 교차점 통과 끝 뒤 SEARCH_NEAR_CM 안에서 놓쳤으면 각도를 SEARCH_NEAR_DEG로 줄임 (가로선을 잡지 않게)
        near = bool(sg.get("loss_near"))
        lim = float(self.g["SEARCH_NEAR_DEG" if near else "SEARCH_SWEEP_DEG"])
        sg["sweep"] = {"t0": now, "tp": now, "ang": 0.0, "phase": 0, "first": first, "found": 0, "msg": msg, "max_abs": 0.0,
                       "lim": lim, "near": near}
        self._log(f"{seg['group']} 따라가기: 선 놓침 → 좌우 찾기 시작 ({'왼쪽' if first == 'L' else '오른쪽'} 먼저 · "
                  f"±{lim:g}°{' (교차점 근처)' if near else ''} · {sg['tries']}/{int(self.g['SEARCH_TRIES'])}번째)")
        self.reason = "선 놓침 → 좌우 찾기"

    def _sweep(self, now, line, pat, seg, sg):
        """찾는 동안 거리(cm)는 늘지 않음. 각도 ang: 왼쪽 +, 추정 = 시간 × 초당 각도(지난 틱의 출력 방향으로)"""
        w = sg["sweep"]
        lim = w["lim"]
        dt = max(0.0, min(0.05, now - w["tp"]))
        w["tp"] = now
        if self.hw.out_l < 0 < self.hw.out_r:              # 지난 틱 왼쪽으로 돎 → 왼쪽 초당 각도 (12-03 좌우 분리)
            w["ang"] += self.turn_rate("L")[0] * dt
        elif self.hw.out_r < 0 < self.hw.out_l:
            w["ang"] -= self.turn_rate("R")[0] * dt
        w["max_abs"] = max(w["max_abs"], abs(w["ang"]))
        w["found"] = w["found"] + 1 if pat in ON_LINE else 0
        sgn = 1.0 if w["first"] == "L" else -1.0
        # 12-02 Codex ④: 한계(탐색 시간·단계 끝)를 성공 판정보다 먼저 — 한계를 넘은 틱의 표본은 성공 아님
        # 단계: 0 = 첫 쪽으로 +lim까지 · 1 = 반대쪽 −lim까지 · 2 = 가운데(0)로 · 3 = 끝(못 찾음)
        a = w["ang"] * sgn                               # 첫 쪽 기준 각도
        if w["phase"] == 0 and a >= lim:
            w["phase"] = 1
        elif w["phase"] == 1 and a <= -lim:
            w["phase"] = 2
        elif w["phase"] == 2 and a >= 0:
            w["phase"] = 3
        max_s = float(self.g["SEARCH_NEAR_S" if w.get("near") else "SEARCH_SWEEP_S"])
        if w["phase"] == 3 or now - w["t0"] > max_s:
            if self._stop_hw():
                return self._fail(now, self.fault, code="정지 쓰기 실패")
            self.moving_since = None
            self._search_event(now, seg, "좌우", w, "못 찾음")
            self._log(f"{seg['group']} 따라가기: 좌우 찾기 실패 · 최대 {w['max_abs']:.0f}° · {now - w['t0']:.2f}초 · {pat}")
            return self._fail(now, w["msg"] + f" · 좌우 ±{lim:g}° 찾았지만 못 찾음")
        if w["found"] >= int(self.g["FOUND_N"]):
            if self._halt(now):
                return
            el = now - w["t0"]
            self._search_event(now, seg, "좌우", w, "찾음")
            self._log(f"{seg['group']} 따라가기: 좌우 찾기로 선 찾음 · {w['ang']:+.0f}°(왼쪽 +) · {el:.2f}초 · {pat} → 따라가기 이어서")
            sg.pop("sweep")
            sg["t0"] += el                               # 찾는 시간은 구간 시간 상한에서 뺌
            sg["lost_t"] = sg["lost_cm"] = None
            self.bias, self._bias_t = 0.0, None
            self.last_pos = self._corr_last = 0.0
            self.settle_until = now + 0.5
            self._start_follow_slow(now)
            self.reason = "좌우 찾기 성공 → 따라가기"
            return
        go =w["first"] if w["phase"] in (0, 2) else ("R" if w["first"] == "L" else "L")
        if go != w.get("go"):
            self.moving_since = None                     # 방향 바뀌면 출발 킥 다시
            w["go"] = go
        self._rotate(now, go)
        self.reason = f"좌우 찾기 · {'왼쪽' if go == 'L' else '오른쪽'} · {w['ang']:+.0f}°(±{lim:g}) · {pat} · 선 위 {w['found']}"

    def _search_event(self, now, seg, kind, w, result):
        self.search_events.append({"t": round(now - self.started, 3), "seg": self.si + 1, "group": seg["group"], "k": seg["k"],
                                   "kind": kind, "first": w.get("first"), "deg": round(w.get("ang", 0.0), 1),
                                   "max_deg": round(w.get("max_abs", 0.0), 1), "s": round(now - w["t0"], 3),
                                   "lim": w.get("lim"), "result": result, "line": pattern(self.line), "raw": self._raw()})
        del self.search_events[:-200]

    # ── 1단계 꺾기 (12-03): 따라가기(앞으로) 중 00000 → 멈추지 않고 마지막으로 선을 본 쪽으로 꺾으며 전진
    #    (안쪽 바퀴 0 · 바깥쪽 지금 주행 출력, 상한 50% 안은 hw.drive가 지킴 · 마지막 쪽 모름(11111 직후·가운데 01110) → 직진).
    #    순서: ① 한계 LOST_MAX_CM·lost_stop_s(00000 시작부터, 꺾는 동안 검정이 잠깐 보여도 다시 재지 않음)를 먼저 →
    #    넘으면 2단계 좌우 찾기(구간당 SEARCH_TRIES번, 다 썼으면 실패) ② ON_LINE FOUND_N틱 연속 → "꺾어서 찾음" → 따라가기 이어서
    #    (거리·표식 세기 그대로) ③ 11111 → 꺾기 끝, 보통 따라가기(표식 판정)로. True = 이 틱 처리 끝
    def _steer(self, now, pat, pos, seg, sg):
        st = sg.get("steer")
        if st is None:
            side = "R" if self.last_pos > 0 else "L" if self.last_pos < 0 else None
            st = sg["steer"] = {"t0": now, "cm0": sg["cm"], "side": side, "found": 0}
            sg["steer_n"] = sg.get("steer_n", 0) + 1   # (12-06 20시) 요약용: 찾음·한계·11111 끝 모두 1회
            sg["on_cm0"] = None
            pe = sg.get("pass_end_cm")                 # 12-03: 교차점 통과 끝 뒤 SEARCH_NEAR_CM 안에서 놓침?
            sg["loss_near"] = pe is not None and sg["cm"] - pe <= float(self.g["SEARCH_NEAR_CM"])
            self._bias_t = None
            self._log(f"{seg['group']} 따라가기: 선 놓침(00000) → 꺾기 "
                      f"({'오른쪽' if side == 'R' else '왼쪽' if side == 'L' else '직진(마지막 쪽 모름)'})")
        moved, held = sg["cm"] - st["cm0"], now - st["t0"]
        sg["lost_max"] = max(sg.get("lost_max", 0.0), moved)      # (12-06) 요약 기록만
        if moved > float(self.g["LOST_MAX_CM"]) or held > float(self.set["lost_stop_s"]):      # ① 한계 먼저
            sg.pop("steer")
            msg = (f"{seg['group']} 따라가기: 선 놓침(00000) {moved:.1f} cm · {held:.2f}초 — 허용 {self.g['LOST_MAX_CM']} cm·"
                   f"{self.set['lost_stop_s']}초 초과(꺾기로 못 찾음)")
            if sg.get("tries", 0) < int(self.g["SEARCH_TRIES"]):
                self._sweep_start(now, seg, sg, msg)
            else:
                self._fail(now, msg + f" · 좌우 찾기 {int(self.g['SEARCH_TRIES'])}번 이미 씀")
            return True
        slow = self._follow_cap(now)
        found_line = pat in ON_LINE if slow is None else inner_line_seen(pat, self._raw_pattern())
        st["found"] = st["found"] + 1 if found_line else 0
        if st["found"] >= int(self.g["FOUND_N"]):                                               # ② 찾음
            sg.pop("steer")
            self._start_follow_slow(now)
            self._log(f"{seg['group']} 따라가기: 꺾어서 찾음 {moved:.1f} cm · {held:.2f}초 · {pat} → 따라가기 이어서")
            self.search_events.append({"t": round(now - self.started, 3), "seg": self.si + 1, "group": seg["group"],
                                       "k": seg["k"], "kind": "꺾기", "first": st["side"], "deg": 0.0, "max_deg": 0.0,
                                       "cm": round(moved, 2), "s": round(held, 3), "result": "찾음",
                                       "line": pattern(self.line), "raw": self._raw()})
            del self.search_events[:-200]
            return False
        if pat == MARK:                                                                          # ③ 11111
            sg.pop("steer")
            self._log(f"{seg['group']} 따라가기: 꺾는 중 11111 → 꺾기 끝 ({moved:.1f} cm)")
            return False
        p = self.sp() if slow is None else slow
        inner = p * float(self.set.get("steer_inner_ratio") or 0.0)   # (12-06 21시) 안쪽 바퀴 = 바깥 × 비율 (0 = 지금처럼 0)
        if st["side"] == "R":
            self.hw.drive(p, inner, travel_cap=slow)    # 오른쪽으로 꺾기: 왼쪽(바깥) 주행 출력 · 오른쪽(안쪽) 0
        elif st["side"] == "L":
            self.hw.drive(inner, p, travel_cap=slow)
        else:
            self._drive_follow(now)
        self.reason = (f"선 놓침 → 꺾기 {'오른쪽' if st['side'] == 'R' else '왼쪽' if st['side'] == 'L' else '직진'} · "
                       f"{moved:.1f}/{float(self.g['LOST_MAX_CM']):g} cm · {held:.2f}초 · {pat} · 선 위 {st['found']}")
        return True

    # ── 구간: 따라가기 + 예상 표식 ──
    def _start_follow_slow(self, now):
        self.sg["slow_until"] = now + float(self.set["direction_slow_s"])
        self.sg.pop("steering_centered", None)

    def _follow_cap(self, now):
        if "turn_recovery" in self.sg or now < self.sg.get("slow_until", 0.0):
            return min(self.sp(), self.hw.cap(), float(self.g["TURN_RECOVER_PCT"]))
        return None

    def _drive_follow(self, now, corr=0.0):
        """회전 뒤에는 킥 없이 낮은 출력으로 보정하며 표식을 통과한다."""
        cap = self._follow_cap(now)
        if cap is None:
            self._drive(now, corr=corr)
        else:
            max_corr = min(cap / 4.0, float(self.g["SLOW_CORR_MAX"]))   # 주행 32%일 때 트림 전 26% ± 6%p
            corr = max(-max_corr, min(max_corr, corr))
            base = cap - max_corr
            self.hw.drive(base + corr, base - corr, travel_cap=cap)
            if self.moving_since is None:                 # (12-06 20시) 정지에서 출발한 시각 (START_LAG_S용 · 킥과 별개)
                self.start_t = now
            self.moving_since = now - KICK_S              # 저속 뒤 일반 출력에 출발 킥이 붙지 않게
        return cap

    def _follow_heading_nudge(self, now, sg, recovery):
        """짧게 제자리에서 방향을 보정한다. 이 동안 전진 거리를 적산하지 않는다."""
        move = sg["heading_nudge"]
        if now >= recovery["turn_deadline"]:
            return self._fail(now, "회전 뒤 방향 보정 중 회전 1건 시간 한계", code="6초 한계")
        if move.get("rest_until") is not None:
            if now >= move["rest_until"]:
                sg.pop("heading_nudge")
                self._start_follow_slow(now)
            return
        pat = self._raw_pattern()
        if now >= move["until"] or pat not in move["edge"]:
            if self._halt(now):
                return
            move["rest_until"] = now + float(self.g["TURN_STOP_WAIT_S"])
            self.reason = "회전 뒤 방향 보정 정지 · 센서 확인"
            return
        self._rotate(now, move["side"])

    def _follow_turn_recovery(self, now, pat, seg, sg, recovery):
        """안쪽 선 확인 한계를 적용하고, 확인 뒤에는 s2가 돌아올 때까지 저속으로 따라간다."""
        needed = int(self.g["FOUND_N"])
        raw = self._raw_pattern()
        if "slow_until" not in sg:
            self._start_follow_slow(now)
        if not recovery["following"]:
            limit = float(self.g["TURN_RECOVER_CM"])
            if now >= recovery["deadline"] or sg["cm"] >= limit or pat not in INNER_LINE:
                self._fail(now, f"{seg['group']}: 회전 뒤 선 복귀 못 함 · {pat} · 추정 {sg['cm']:.1f}/{limit:g} cm",
                           code="회전 뒤 선 복귀 실패")
                return True
            recovery["seen"] = min(needed, recovery["seen"] + 1) if inner_line_seen(pat, raw) else 0
            if now - sg["t0"] >= float(self.g["TURN_RECOVER_MIN_S"]) - 1e-9 and recovery["seen"] == needed:
                recovery["following"] = True
                self._log(f"{seg['group']} 회전 뒤 따라가기 전환 · {pat} · 추정 {sg['cm']:.1f} cm")
        centered = pat in ON_LINE and raw in ON_LINE and "pass" not in sg
        recovery["found"] = min(needed, recovery["found"] + 1) if centered else 0
        if recovery["found"] == needed:
            recovery["center_seen"] = True
            if recovery["following"] and now >= sg["slow_until"] - 1e-9:
                sg.pop("turn_recovery")
                self.moving_since = now - KICK_S
                self._log(f"{seg['group']} 회전 뒤 평상시 출력 복귀 · {pat} · 추정 {sg['cm']:.1f} cm")
            return False
        edge = ("01000", "11000") if raw in ("01000", "11000") else ("00010", "00011")
        drifting = raw in edge and pat in edge and "pass" not in sg
        recovery["edge_ticks"] = recovery.get("edge_ticks", 0) + 1 if drifting else 0
        pulse = float(self.g["TURN_RECOVER_NUDGE_S"])
        if (recovery["following"] and recovery.get("center_seen") and recovery["edge_ticks"] >= 2
                and recovery.get("nudges", 0) < int(self.g["TURN_RECOVER_NUDGE_N"])
                and now + pulse + float(self.g["TURN_STOP_WAIT_S"]) < recovery["turn_deadline"]):
            if self._halt(now):
                return True
            side = "L" if edge[0] == "01000" else "R"
            sg["heading_nudge"] = {"side": side, "edge": edge, "until": now + pulse}
            recovery.update(nudges=recovery.get("nudges", 0) + 1, edge_ticks=0, center_seen=False, found=0)
            sg["nudge_n"] = sg.get("nudge_n", 0) + 1     # (12-06) 요약 기록만
            self._log(f"{seg['group']} 회전 뒤 선이 한쪽으로 밀림 · {pat} → 전진 멈춤·방향 보정")
            self.reason = f"회전 뒤 방향 보정 · {pat}"
            return True
        return False

    # ── 짧은 탐색 (12-08): 180° 회전 뒤 저속 따라가기 중 00000 → 정지 → 마지막 선 쪽 제자리 회전·정지 확인 반복.
    #    횟수(quick_n)는 turn_recovery 안에 두어 회전 복구 단계가 끝나면 함께 사라진다. 못 찾거나 방향을 모르면 기존 좌우 찾기
    def _quick_start(self, now, seg, sg):
        if self._halt(now):
            return
        pe = sg.get("pass_end_cm")                     # 꺾기(_steer)와 같은 교차점 근처 판단 (좌우 찾기로 넘어갈 때 씀)
        sg["loss_near"] = pe is not None and sg["cm"] - pe <= float(self.g["SEARCH_NEAR_CM"])
        sg["on_cm0"] = None
        self._bias_t = None
        side = "R" if self.last_pos > 0 else "L" if self.last_pos < 0 else None
        sg["quick"] = {"side": side, "phase": "ready", "until": now, "found": 0}
        self.reason = "회전 뒤 선 놓침 → 정지"
        if side is None:
            self._quick_to_sweep(now, seg, sg, "마지막 쪽 모름")

    def _quick_to_sweep(self, now, seg, sg, why):
        sg.pop("quick")
        msg = f"{seg['group']} 따라가기: 180° 회전 뒤 선 놓침(00000) · 짧은 탐색 {why}"
        self._log(msg)
        if sg.get("tries", 0) < int(self.g["SEARCH_TRIES"]):
            self._sweep_start(now, seg, sg, msg)
        else:
            self._fail(now, msg + f" · 좌우 찾기 {int(self.g['SEARCH_TRIES'])}번 이미 씀")

    def _quick_search(self, now, pat, seg, sg):
        """회전·정지 동안 거리(cm)는 늘지 않음. 선 확인 = 유지값·원본 모두 ON_LINE으로 FOUND_N틱"""
        q, recovery = sg["quick"], sg["turn_recovery"]
        q["found"] = q["found"] + 1 if pat in INNER_LINE and self._raw_pattern() in INNER_LINE else 0
        if q["found"] >= int(self.g["FOUND_N"]):
            if self._halt(now):
                return
            sg.pop("quick")
            sg["lost_t"] = sg["lost_cm"] = None
            self.bias, self._bias_t = 0.0, None
            self.last_pos = self._corr_last = 0.0
            self._start_follow_slow(now)
            self._log(f"{seg['group']} 짧은 탐색으로 선 찾음 · {pat} · 누적 {recovery.get('quick_n', 0)}회 → 저속 따라가기")
            self.reason = "짧은 탐색 성공 → 저속 따라가기"
            return
        pulse, pause = float(self.g["QUICK_SEARCH_PULSE_S"]), float(self.g["QUICK_SEARCH_PAUSE_S"])
        tries = int(self.g["QUICK_SEARCH_TRIES"])
        if q["phase"] == "pulse" and now >= q["until"] - 1e-9:
            if self._halt(now):
                return
            q.update(phase="pause", until=now + pause)
        elif q["phase"] != "pulse" and now >= q["until"] - 1e-9:
            if recovery.get("quick_n", 0) >= tries:
                return self._quick_to_sweep(now, seg, sg, f"{tries}회 안에 못 찾음")
            if "quick_deadline" not in recovery:
                recovery["quick_deadline"] = now + 10.0

            if now + pulse + pause >= recovery["quick_deadline"]:
                return self._quick_to_sweep(now, seg, sg, "짧은 탐색 시간 한계")
            recovery["quick_n"] = recovery.get("quick_n", 0) + 1
            sg["quick_pulses"] = sg.get("quick_pulses", 0) + 1
            q.update(phase="pulse", until=now + pulse)
            self._log(f"{seg['group']} 짧은 탐색 {recovery['quick_n']}/{tries} · {'왼쪽' if q['side'] == 'L' else '오른쪽'}")
        if q["phase"] == "pulse":
            self._rotate(now, q["side"], 55.0)
        self.reason = (f"짧은 탐색 {recovery['quick_n']}/{tries} · {'왼쪽' if q['side'] == 'L' else '오른쪽'} "
                       f"{'회전' if q['phase'] == 'pulse' else '정지 확인'} · {pat}")

    def _fork_lower_step(self, now, sg):
        """(12-09 조민경) 가로선 지난 뒤 도크까지 가는 동안 포크를 fork_low 쪽으로 천천히 내림"""
        lo = self.set["fork_low"]
        if lo is None or self.hw.fork_angle is None:
            return
        if "fl0" not in sg:
            sg["fl0"] = (now, self.hw.fork_angle)
        t0, a0 = sg["fl0"]
        d = lo - a0
        step = min(abs(d), APPROACH_LOWER_DPS * (now - t0))
        self.hw.fork(a0 + (step if d >= 0 else -step))

    def _s_follow(self, now, line, pat, seg, sg):
        if seg.get("lower_after_cross") and sg["mi"] >= 1 and not self.fail:   # 가로선 갈림 지난 뒤
            self._fork_lower_step(now, sg)
        if "extra" in sg:                              # (12-09 조민경) 정지선 지나 extra_s초 더 간 뒤 정지
            if now - sg["extra"] >= float(seg["extra_s"]):
                if self._halt(now):
                    return
                return self._next(now)
            self._drive(now)
            self.reason = f"{seg['group']} · 정지선 지나 {seg['extra_s']:g}초 더 감"
            return
        if "sweep" in sg:                              # 좌우 찾기 중: 거리·표식 세기 멈춤                              # 좌우 찾기 중: 거리·표식 세기 멈춤
            return self._sweep(now, line, pat, seg, sg)
        if "quick" in sg:                              # 180° 회전 뒤 짧은 탐색 중: 거리·표식 세기 멈춤
            return self._quick_search(now, pat, seg, sg)
        if "heading_nudge" in sg:
            return self._follow_heading_nudge(now, sg, sg["turn_recovery"])
        self._advance(now)
        recovery = sg.get("turn_recovery")
        if recovery is not None and self._follow_turn_recovery(now, pat, seg, sg, recovery):
            return
        marks = seg["marks"]
        exp = marks[sg["mi"]]
        N, tol = int(self.g["PATTERN_N"]), float(self.g["MARK_TOL_CM"])
        if seg.get("skip_start") and "init" not in sg:  # 시험: 시작 때 이미 밟고 있는 11111은 세지 않음
            sg["init"] = True
            if pat == MARK:
                sg["hold"], sg["rn"] = pat, 0
        if pat == sg["pat"]:
            sg["n"] += 1
        else:
            sg["pat"], sg["n"] = pat, 1
        if sg["hold"] is not None:                     # 방금 센 표식에서 벗어나야 다음 표식을 받음
            sg["rn"] = sg["rn"] + 1 if pat != sg["hold"] else 0
            if sg["rn"] >= int(self.g["RELEASE_N"]):
                sg["hold"] = None
        # 12-02 Codex ④: 거리·시간 한계를 표식(성공) 판정보다 먼저 — 한계를 넘은 틱의 11111은 세지 않음 (예: 직선 시험 121 cm)
        if exp.get("free") and sg["cm"] > exp["cm"]:      # 시험: 거리 상한만 (여유 없음)
            return self._fail(now, f"{exp['name']}({exp['pat']})이 상한 {exp['cm']:g} cm 안에 없습니다 "
                                   f"(추정 {sg['cm']:.1f} cm, 마지막 패턴 {pat}).")
        if sg["cm"] > exp["cm"] + tol:
            return self._fail(now, f"누락: {exp['name']}({exp['pat']})이 예상 {exp['cm']:g} cm + {tol:g} cm까지 없습니다 "
                                   f"(추정 {sg['cm']:.1f} cm, 마지막 패턴 {pat}).")
        if now - sg["t0"] > self._time_cap(marks[-1]["cm"] + tol):
            return self._fail(now, f"구간 시간 상한: {now - sg['t0']:.1f}초 동안 {exp['name']}에 못 감.")
        if "pass" in sg:                               # 통과 교차점 지나는 중 (12-03): 반응 안 함
            ps = sg["pass"]
            ps["rn"] = ps["rn"] + 1 if pat != MARK else 0
            if ps["rn"] < int(self.g["RELEASE_N"]) or sg["cm"] - ps["cm0"] < float(self.g["PASS_CM"]):
                self._drive_follow(now, corr=ps["corr"])  # 들어가기 직전 보정과 저속 유지
                self.reason = (f"{ps['jn']} 통과 중 · {pat} · 보정 유지 {ps['corr']:+.1f} · "
                               f"{sg['cm'] - ps['cm0']:.1f}/{float(self.g['PASS_CM']):g} cm · 다음 {j_tag(exp)}")
                return
            sg.pop("pass")                             # 통과 끝: 마지막 선 쪽 = 들어가기 직전 쪽 (뒤에 00000이면 그쪽으로 꺾기)
            sg["hold"] = None
            sg["pass_end_cm"] = sg["cm"]               # 12-03: 이 뒤 SEARCH_NEAR_CM 안 놓침은 좌우 찾기 각도를 줄임
            self.last_pos, self._bias_t = ps["pos"], None
            self._log(f"{ps['jn']} 통과 끝 · {sg['cm'] - ps['cm0']:.1f} cm · {pat} · 다음 {j_tag(exp)}")
        if sg["hold"] is None and sg["n"] >= N and pat == MARK:      # 셀 수 있는 건 11111뿐 (01110 정렬·11100 등은 세지 않음)
            return self._mark(now, line, pat, seg, sg, exp)
        if pat == MARK and exp["end"] is None and "steer" not in sg:   # 통과 교차점에 들어감(아직 안 셈): 직전 보정 유지
            frz = sg.setdefault("frz", {"corr": self._pass_corr(), "pos": self.last_pos})
            self._drive_follow(now, corr=frz["corr"])
            self.reason = (f"{j_tag(exp)} 들어감 · {pat} · 보정 {self.set.get('pass_corr_mode')} {frz['corr']:+.1f} · "
                           f"{sg['cm']:.1f}/{exp['cm']:g} cm")
            return
        sg.pop("frz", None)
        pos = bar_pos(line)
        if (pos is None and "steer" not in sg and sg.get("turn_recovery", {}).get("turn_deg") in (90, 180)):
            return self._quick_start(now, seg, sg)     # 180° 회전 뒤 저속 따라가기 중 00000 (최초 복귀 확인 중이면 위에서 이미 실패)
        if ("steer" in sg or pos is None) and self._steer(now, pat, pos, seg, sg):   # 00000: 1단계 꺾기(12-03)
            return
        if ("turn_recovery" in sg and exp["end"] is None and pat != MARK
                and line[2] and (line[0] or line[-1])):
            # 가로선이 보이기 시작해도 마지막 세로선 보정을 교차점에 넘긴다.
            self._drive_follow(now, corr=self._pass_corr())
            self.reason = f"{j_tag(exp)} 저속 진입 · {pat} · 직전 보정 유지"
            return
        # 좌우 찾기 횟수 되돌림(12-03): 찾은 뒤 선을 놓치지 않고 SEARCH_RESET_CM 이상 따라가면 0으로
        if sg.get("tries"):
            if sg.get("on_cm0") is None:
                sg["on_cm0"] = sg["cm"]
            elif sg["cm"] - sg["on_cm0"] >= float(self.g["SEARCH_RESET_CM"]):
                self._log(f"{seg['group']} 따라가기: 좌우 찾기 뒤 {sg['cm'] - sg['on_cm0']:.1f} cm 정상 → 찾기 횟수 {sg['tries']} → 0")
                sg["tries"], sg["on_cm0"] = 0, None
        if exp["end"] is None and bar_entering(line):
            # (12-06 20시) 가로선 진입 중(01111·11110·00011·11000 등): 한 틱의 bar_pos 0이 직전 선 위치·보정을 0으로 덮던 문제
            # (swapA 12.0초 00010 → 01111 → frz 0 → 통과 끝 '직진 꺾기') → last_pos·_corr_last 갱신 안 하고 직전 보정 그대로.
            # frz·pass·통과 끝 꺾기 방향은 이 유지값을 씀
            # (조민경 12-06 확정) 통과 교차점에서만. 정지선·회전 준비 교차점 진입은 예전처럼(모든 표식 적용 시 (e) 흔들림
            # 4건 새 실패 — S1 정지 자세 비뚤어짐 · 통과 한정 323/338 새 실패 없음)
            sg["lost_t"] = sg["lost_cm"] = None
            self._drive_follow(now, corr=self._corr_last)
            self.reason = (f"가로선 진입 중 · {pat} · 직전 보정 유지 {self._corr_last:+.1f} (선 {self.last_pos:+.1f}) · "
                           f"다음 {j_tag(exp)} · {sg['cm']:.1f}/{exp['cm']:g} cm")
            return
        if pat == MARK:
            sg["lost_t"] = sg["lost_cm"] = None
            self.last_pos = 0.0                        # 11111 직후 00000은 마지막 쪽을 모름 → 꺾기는 직진
            self._drive_follow(now)                    # 11111(십자·정지선) 위: 보정 없이 직진
            self.reason = f"표식 위 직진 · {pat} · 다음 {j_tag(exp)} · {sg['cm']:.1f}/{exp['cm']:g} cm"
            return
        sg["lost_t"] = sg["lost_cm"] = None
        self.last_pos = pos
        dt = 0.0 if self._bias_t is None else max(0.0, min(0.05, now - self._bias_t))
        self._bias_t = now
        recovering = "turn_recovery" in sg
        pair = pat in ("01100", "00110")
        brief_offset = pair and sg["n"] <= int(self.g["FOLLOW_PAIR_STRAIGHT_N"])
        if not recovering:
            if (pat in INNER_SINGLE and not line[2]) or (pair and not brief_offset):
                if pat in ("01000", "00010"):
                    self._start_follow_slow(now)
                sg["steering_centered"] = 0
            elif "steering_centered" in sg:
                on_line = pat in ON_LINE and self._raw_pattern() in ON_LINE
                sg["steering_centered"] = sg["steering_centered"] + 1 if on_line else 0
                if sg["steering_centered"] >= int(self.g["FOUND_N"]):
                    self._start_follow_slow(now)
        keep_straight = not recovering and (pat in (CENTER_LINE, "00100") or brief_offset)
        if abs(pos) >= 0.5 and not keep_straight:
            self.bias += float(self.set["ki_diff"]) * pos * dt
        lim = self.sp()
        self.bias = max(-lim, min(lim, self.bias))
        # 회전 직후(settle_until) kp 배율: 12-03 2배 고정 → V4 SETTLE_KP_MULT(1.0, 임시 · 3차 실물에서 회전 직후 지그재그)
        kp = float(self.set["kp_diff"]) * (float(self.g["SETTLE_KP_MULT"]) if now < self.settle_until else 1.0)
        # (12-06) D항: 선 위치 변화율 = 최근 약 0.1초(10틱) 기울기(최소제곱, 한 틱 차분 안 씀).
        #   이 분기(평상시 따라가기)에서만 표본을 쌓고, 다른 단계(통과·표식·꺾기·찾기)를 거쳐 끊기면 새로 시작.
        #   회전 뒤 저속(turn_recovery)·방향 전환 뒤 저속(slow_until) 동안은 끔. keep_straight(01110·00100)에도 적용.
        hist = sg.setdefault("pos_hist", [])
        if hist and now - hist[-1][0] > 0.05:
            hist.clear()
        hist.append((now, pos))
        del hist[:-10]
        rate = pos_rate(hist)
        corr = 0.0 if keep_straight else self.bias + kp * pos

        # 중앙으로 복귀 중이면 보정량 감소
        if abs(pos) >= 0.5 and pos * rate < 0:
            corr *= 0.5

        self._corr_last = corr
        cap = self._drive_follow(now, corr=self._corr_last)
        if recovering:
            phase = "저속 따라가기" if recovery["following"] else "선 확인 중"
            self.reason = (f"회전 뒤 {phase} · {pat} · s2 {recovery['found']}/{int(self.g['FOUND_N'])}"
                           f" · 출력 상한 {cap:g}% · 추정 {sg['cm']:.1f} cm")
            return
        mode = "저속 따라가기" if cap is not None else "따라가기"
        self.reason = (f"{mode} · {pat} · 선 {pos:+.1f} · 다음 {j_tag(exp)} · "
                       f"{sg['cm']:.1f}/{exp['cm']:g} cm")

    def _mark(self, now, line, pat, seg, sg, exp):
        if exp["end"] is not None and not exp.get("free") and sg["cm"] < exp["cm"] * float(self.g["EARLY_FRAC"]):
            self._event(now, seg, exp["name"] + " (너무 일찍)", pat, exp["cm"])
            return self._fail(now, f"초과 의심: {exp['name']}({pat})이 예상 {exp['cm']:g} cm보다 너무 일찍 "
                                   f"{sg['cm']:.1f} cm에서 나왔습니다.")
        self._event(now, seg, exp["name"], pat, exp["cm"])
        jn = f"{exp['j']} {JUNCTIONS[exp['j']].split()[0]}" if exp.get("j") else exp["name"]
        self._log(f"표식: {jn} {J_ACT.get(exp['end'], exp['end'])} · {exp['name']} {pat} · 추정 {sg['cm']:.1f} cm "
                  f"(예상 {exp['cm']:g})")
        if exp["end"] is None:                          # 통과 교차점 (12-03): 세기만, 들어가기 직전 보정 유지
            sg["mi"] += 1
            sg["hold"], sg["rn"] = pat, 0
            frz = sg.pop("frz", None) or {"corr": self._pass_corr(), "pos": self.last_pos}
            sg["pass"] = {"cm0": sg["cm"], "rn": 0, "corr": frz["corr"], "pos": frz["pos"], "jn": jn}
            self._drive_follow(now, corr=frz["corr"])
            return
        if exp["end"] == "stop" and seg.get("extra_s"):   # (12-09 조민경) 정지선에서 바로 서지 않고 조금 더 감
            sg["extra"] = now
            return
        if exp["end"] == "stop" and self._halt(now):
            return
        return self._next(now)                         # T·세로선: 이어서 D 전진

    def _pass_corr(self):
        """통과 교차점 보정 (12-03 pass_corr_mode): "hold" = 들어가기 직전 보정(bias + kp × pos) 그대로(기존),
        "bias" = bias만(ki_diff 기본 0이면 0 = 좌우 같은 출력). 첫 11111부터 통과 끝까지, last_pos는 둘 다 유지"""
        return self.bias if self.set.get("pass_corr_mode") == "bias" else self._corr_last

    # ── 구간: D 전진 (회전 중심 맞춤) ──
    def _s_align(self, now, line, pat, seg, sg):
        self._advance(now)
        if not seg.get("allow_lost") and self._lost(now, line, sg, f"{seg['group']} 정렬 전진"):
            return
        if now - sg["t0"] > self._time_cap(seg["cm"]):
            return self._fail(now, f"정렬 전진 시간 상한 ({sg['cm']:.1f}/{seg['cm']:g} cm)")
        if sg["cm"] * float(self.g["ALIGN_DIST_SCALE"]) >= seg["cm"]:
            if self._halt(now):
                return
            return self._next(now)
        self._drive(now)
        self.reason = f"{seg['group']} · 정렬 전진 {sg['cm']:.1f}/{seg['cm']:g} cm · {pat}"

    def _back_corr(self, line, pat):
        runs = runs_of([False, *line[1:-1]])          # 후진 보정은 기판 s1·s2·s3만
        if len(runs) == 1 and len(runs[0]) <= 2:     # 후진 중 바로잡기: 01100·00110·01000·00010·00100 (부호는 back_invert)
            return float(self.set["back_kp_diff"]) * (-1.0 if self.cfg.get("back_invert") else 1.0) * center_of(runs[0])
        return 0.0

    def _left_stop(self, now, pat, sg, at):
        """정지선(11111)에서 벗어났는지: 11111이 아닌 패턴이 RELEASE_N 연속"""
        if sg["left"]:
            return
        sg["rn"] = sg["rn"] + 1 if pat != MARK else 0
        if sg["rn"] >= int(self.g["RELEASE_N"]):
            sg["left"] = True
            self._log(f"{at} 정지선 벗어남 · 추정 {sg['cm']:.1f} cm")

    # ── 구간: 세로선 끝 정지선에서 R 후진 ──
    def _s_back_out(self, now, line, pat, seg, sg):
        self._advance(now)
        self._left_stop(now, pat, sg, seg["at"])
        if sg["left"] and self._lost(now, line, sg, f"{seg['at']} 후진"):
            return
        if now - sg["t0"] > self._time_cap(seg["cm"]):
            return self._fail(now, f"{seg['at']} 후진 시간 상한 ({sg['cm']:.1f}/{seg['cm']:g} cm)")
        if sg["cm"] >= seg["cm"]:
            if not sg["left"]:
                return self._fail(now, f"{seg['at']}: {seg['cm']:g} cm 후진했는데 정지선(11111)을 못 벗어났습니다.")
            if self._halt(now):
                return
            return self._next(now)
        self._drive(now, -1, corr=self._back_corr(line, pat))
        self.reason = f"{seg['at']}에서 후진 {sg['cm']:.1f}/{seg['cm']:g} cm · {pat}"

    # ── 구간: SP 나오기 (세로선 11111까지 후진 · 센서 줄이 세로선과 나란해져 4개 모두 검정) ──
    
    def _s_back_line(self, now, line, pat, seg, sg):
        self._advance(now)
        tol = float(self.g["MARK_TOL_CM"])
        elapsed = now - sg["t0"]
        ignore_s = float(self.g.get("BACK_LINE_IGNORE_S", 0.6))
        max_cm = seg["cm"] + tol

        if sg["cm"] > max_cm:
            return self._fail(
                now,
                f"누락: {seg['at']}에서 "
                f"{seg['cm']:g} + {tol:g} cm 후진해도 "
                f"세로선(11111)이 없습니다."
            )

        if elapsed > self._time_cap(max_cm):
            return self._fail(now, f"{seg['at']} 후진 시간 상한")

        if not sg["left"]:
            # 처음 팔레트 정지선에서 벗어나는 과정
            self._left_stop(now, pat, sg, seg["at"])

        else:
            if elapsed < ignore_s:
                # 처음 0.6초는 11111을 세로선으로 인정하지 않음
                sg["pat"], sg["n"] = None, 0

            elif not sg.get("back_mark_ready", False):
                # 0.6초가 지난 뒤에도 먼저 정지선이 아닌
                # 패턴을 확인해야 새로운 11111을 인정
                sg["pat"], sg["n"] = None, 0

                if pat != MARK:
                    sg["back_mark_ready"] = True

            else:
                # 새로운 세로선 감지
                if pat == sg["pat"]:
                    sg["n"] += 1
                else:
                    sg["pat"], sg["n"] = pat, 1

                if pat == MARK and sg["n"] >= int(self.g["PATTERN_N"]):
                    min_cm = seg["cm"] * float(self.g["EARLY_FRAC"])

                    if sg["cm"] < min_cm:
                        return self._fail(now, f"{seg['at']} 후진 중 세로선 조기 감지")

                    self._event(now, seg, "세로선(SP 나오기)", pat, seg["cm"])
                    self._log(
                        f"{seg['at']} 나오기: 세로선 11111 · "
                        f"추정 {sg['cm']:.1f} cm (예상 {seg['cm']:g})"
                    )

                    if self._halt(now):
                        return

                    return self._next(now)

            # 기존 선 이탈 안전 확인 유지
            if self._lost(now, line, sg, f"{seg['at']} 후진"):
                return

        # 계속 후진
        self._drive(now, -1, corr=self._back_corr(line, pat))
        self.reason = (
            f"{seg['at']} 나오기 · 후진 "
            f"{sg['cm']:.1f}/{seg['cm']:g} cm · {pat}"
        )


    # ── 구간: 제자리 회전 (12-03 회전 개선 17항 · 범위 축소: 목표 = 첫 새 선(n_line 1 고정), 원본 = hw.raw의 s2) ──
    #   단계: settle(정지 TURN_SETTLE_S) → rot(회전) → stop(정지 확인) → [필요하면 align(맞춤) → stop] → 다음 구간
    #   rot: 벗어남(s2 흰색 CLEAR_N틱) → 후보(ON_LINE + 원본 s2 검정) → 90°의 이른 후보 제외 → FOUND_N틱 확정.
    #        후보가 보였다가 확정 전에 사라지면 정지·실패 '선 확정 못 함'. 이른 선 무시·과회전 배율·판정 미룸·되돌아 찾기는 없앰
    #   출력: 탐색 turn_speed_left/right, 시작 강화 = 벗어남까지 + turn_boost_s 동안 + turn_boost_pct (후보가 보이면 바로 탐색 출력).
    #        출발 킥 없음, 상한 turn_cap() (_rotate)
    #   한계(모두 >=, 성공 판정보다 먼저, 만료 시 복구 없이 _fail): 회전 1건 마감(첫 구동 직전에 한 번만 저장, TURN_RUN_MAX_S,
    #        회전·정지 확인·맞춤 전부) · 상한 시간 turn_max_s_90/_180(첫 구동부터) · 맞춤 구동 누적 turn_align_s · 맞춤 단계 TURN_ALIGN_TOTAL_S
    #   정지 쓰기 실패(_halt)는 fault + 실패 (재구동 없음)
    def _raw_s2_black(self):
        pins = self.hw.pins()
        return len(pins) > 2 and self.hw.raw.get(pins[2]) == self.hw.black_level()

    def _cand(self, pat):
        """새 선 후보와 기본 정지 확인 조건: 유지값 ON_LINE + 원본 s2 검정."""
        return pat in ON_LINE and self._raw_s2_black()

    def _turn_max_s(self, seg):
        return float(self.set["turn_max_s_180" if seg["deg"] == 180 else "turn_max_s_90"])

    def _turn_applied(self, seg):
        """이 회전에 적용한 설정값 (turn_events·로그)"""
        return {"turn_speed": 55.0, "boost_pct": float(self.set["turn_boost_pct"]),
                "boost_s": float(self.set["turn_boost_s"]), "cap": self.turn_cap(), "max_s": self._turn_max_s(seg),
                "align_s": float(self.set["turn_align_s"]), "run_max_s": float(self.g["TURN_RUN_MAX_S"]),
                "trim": [self.cfg.get("left_trim", 0), self.cfg.get("right_trim", 0)]}

    def _s_turn(self, now, line, pat, seg, sg):
        txt = f"{'왼쪽' if seg['side'] == 'L' else '오른쪽'} {seg['deg']}°"
        ph = sg.get("ph", "settle")
        if ph == "settle":
            if self._halt(now):
                return
            self.reason = f"{txt} 준비 · 정지"
            if now - sg["t0"] < float(self.g["TURN_SETTLE_S"]):
                return
            # 첫 구동 명령 직전: 회전 1건 마감 시각을 여기서 한 번만 저장 (뒤에서 다시 정하지 않음)
            ap = self._turn_applied(seg)
            sg.update(ph="rot", rot_t=now, deadline=now + ap["run_max_s"], clear=0, found=0, gap=0, left=False, t_left=None,
                      lines=0, n_line=int(seg.get("n_line", self.g["TURN_N_LINE"])), cand_seen=False, applied=ap)
            ph = "rot"
            self._log(f"{txt} 시작 · 새 선 {sg['n_line']}번째 · 탐색 {ap['turn_speed']:g}% · 강화 +{ap['boost_pct']:g}%p/"
                      f"{ap['boost_s']:g}초 · 상한 {ap['cap']:g}% · 상한 시간 {ap['max_s']:g}초 · 맞춤 {ap['align_s']:g}초 · "
                      f"1건 {ap['run_max_s']:g}초")
        if now >= sg["deadline"]:
            return self._turn_fail(now, "6초 한계",
                                   f"{txt}: 회전 1건 {float(sg['applied']['run_max_s']):g}초 한계 (단계 {ph} · {pat})")
        if ph == "rot":
            return self._turn_rot(now, line, pat, seg, sg, txt)
        if ph == "stop":
            return self._turn_stop(now, line, pat, seg, sg, txt)
        return self._turn_align(now, line, pat, seg, sg, txt)

    def _turn_rot(self, now, line, pat, seg, sg, txt):
        el = now - sg["rot_t"]
        mx = self._turn_max_s(seg)
        if now >= sg["rot_t"] + mx:                     # 상한 시간 (성공 판정보다 먼저)
            if sg["left"]:
                return self._turn_fail(now, "상한 시간", f"{txt}: 상한 {mx:g}초 안에 새 선을 못 셈 "
                                       f"(선 {sg['lines']}/{sg['n_line']} · {pat}) → 십자 위치·회전 중심·출력 확인")
            return self._turn_fail(now, "벗어남 실패", f"{txt}: 상한 {mx:g}초 안에 기존 선을 못 벗어남 "
                                   f"(s2 흰색 {int(self.g['CLEAR_N'])}틱 없음 · {pat}) → 바퀴가 도는지 확인")
        N = int(self.g["FOUND_N"])
        candidate = sg["left"] and self._cand(pat)
        if candidate:
            sg["cand_seen"] = True                      # 이른 후보에서도 부스트 종료는 기존대로
        min_s = (float(self.g[f"TURN_MIN_S_90_{seg['side']}"]) if seg["deg"] == 90
                 else float(self.g["TURN_MIN_S_180"]) if seg["deg"] == 180 else None)   # 12-06: 180°도 같은 방식
        if min_s is not None:
            if candidate and now < sg["rot_t"] + min_s:
                if "early_clear" not in sg:
                    self._log(f"{txt} 이른 선 제외 · {el:.3f}/{min_s:g}초 · {pat}")
                sg["early_clear"] = 0
            if "early_clear" in sg:
                if line[2] or self._raw_s2_black():
                    sg["early_clear"] = 0
                else:
                    sg["early_clear"] += 1
                    if sg["early_clear"] >= int(self.g["CLEAR_N"]):
                        del sg["early_clear"]           # 안정적으로 벗어난 뒤 새로 잡힌 선만 센다
                candidate = False
        if not sg["left"]:
            sg["clear"] = 0 if line[2] else sg["clear"] + 1
            if sg["clear"] >= int(self.g["CLEAR_N"]):
                sg["left"], sg["t_left"] = True, now
        elif candidate:
            sg["found"] += 1
            sg["gap"] = 0
            if sg["found"] >= N:                         # 확정 → 선 수 +1
                sg["lines"] += 1
                sg["found"] = 0
                if sg["lines"] >= sg["n_line"]:
                    sg["rot_s"], sg["end_pat"] = el, pat
                    if self._halt(now):
                        return
                    self._log(f"{txt} 새 선 확정 · 선 {sg['lines']}/{sg['n_line']} · 회전 {el:.2f}초 "
                              f"(추정 {el * self.turn_rate(seg['side'])[0]:.0f}°) · {pat} → 정지 확인")
                    sg.update(ph="stop", stop_t=now, chk_t=None, stop_from="rot")
                    self.reason = f"{txt} · 정지 확인 대기 · {pat}"
                    return
                sg.update(left=False, clear=0, cand_seen=False)   # n_line > 1이면 다음 선 (지금은 쓰지 않음)
        
        elif sg["found"]:
            sg["gap"] = sg.get("gap", 0) + 1

        if sg["gap"] > int(self.g["TURN_FOUND_GAP_N"]):
            return self._turn_fail(
                now,
                "선 확정 못 함",
                f"{txt}: 새 선이 {sg['gap']}틱 동안 감지되지 않음 ({pat})"
            )

        base = 55.0
        boost = float(self.set["turn_boost_pct"])
        boosting = boost > 0 and not sg["cand_seen"] and (
            not sg["left"] or now - sg["t_left"] < float(self.set["turn_boost_s"]))
        self._rotate(now, seg["side"], base + boost if boosting else base)
        self.reason = (f"{txt} · 회전 {el:.2f}/{mx:g}초 · {pat} · 벗어남 {'예' if sg['left'] else '아니오'} · "
                       f"후보 {sg['found']} · 선 {sg['lines']}/{sg['n_line']}{' · 강화' if boosting else ''}")

    def _turn_stop(self, now, line, pat, seg, sg, txt):
        """정지 뒤 선을 확인하고 다음이 따라가기면 저속에서 안쪽 선 감지를 다시 확인한다."""
        if self._halt(now):
            return
        if now - sg["stop_t"] < float(self.g["TURN_STOP_WAIT_S"]):
            self.reason = f"{txt} · 정지 확인 대기 · {pat}"
            return
        follow = self.si + 1 < len(self.segs) and self.segs[self.si + 1]["k"] == "follow"
        confirm_pat = None
        if sg["stop_from"] == "rot" and follow and pat in INNER_SINGLE and self._raw_pattern() == pat:
            confirm_pat = pat
        if confirm_pat is None and not self._cand(pat) and "1" not in pat:    # (12-10 조민경) 선을 완전히 놓쳤을 때만 실패
            return self._turn_fail(now, "정지 확인 실패",
                                   f"{txt}: 정지 {float(self.g['TURN_STOP_WAIT_S']):g}초 뒤 s2 검정·L/R 흰색이 아님 "
                                   f"({pat} · 원본 s2 {'검정' if self._raw_s2_black() else '흰색'}"
                                   f"{' · 맞춤 뒤' if sg['stop_from'] == 'align' else ''})")
        if not follow and pat in TURN_CENTER_PATTERNS:
            if self._raw_pattern() != pat:
                sg["chk_t"] = None
                self.reason = f"{txt} · 정지 중 원본 패턴 다시 확인 · {pat}"
                return
            confirm_pat = pat
        if sg["chk_t"] is None or sg.get("stop_confirm_pat") != confirm_pat:
            sg["chk_t"], sg["stop_confirm_pat"] = now, confirm_pat
        if now - sg["chk_t"] < float(self.g["TURN_STOP_CHECK_S"]) - 1e-9:
            self.reason = f"{txt} · 정지 확인 {now - sg['chk_t']:.2f}초 · {pat}"
            return
        # (12-06 21시) turn_end_align_follow 켬: 다음 구간이 따라가기여도 회전 끝 패턴이 정렬 패턴이 아니면 아래 기존 맞춤으로
        align_follow = follow and int(self.set.get("turn_end_align_follow") or 0) == 1
        if follow and not (align_follow and sg["stop_from"] == "rot" and pat not in TURN_CENTER_PATTERNS):
            return self._turn_done(now, line, pat, seg, sg, txt, recover=True)
        if sg["stop_from"] == "rot" and pat not in TURN_CENTER_PATTERNS:
            pos = bar_pos(line)
            side = "R" if (pos or 0) > 0 else "L" if (pos or 0) < 0 else seg["side"]
            sg.update(ph="align", al={"t0": now, "tp": now, "drive_s": 0.0, "side": side, "found": 0, "start": pat})
            self._log(f"{txt}: 끝 패턴 {pat} → 회전 끝 맞춤 ({'왼쪽' if side == 'L' else '오른쪽'}으로 · 구동 "
                      f"{float(self.set['turn_align_s']):g}초 · 단계 {float(self.g['TURN_ALIGN_TOTAL_S']):g}초)")
            self.reason = f"{txt} · 회전 끝 맞춤 시작 · {pat}"
            return
        return self._turn_done(now, line, pat, seg, sg, txt)

    def _turn_align(self, now, line, pat, seg, sg, txt):
        """회전 끝 맞춤: 선 쪽으로 더 돌아 회전 정렬 패턴(유지값과 원본이 일치) FOUND_N틱 → 정지 확인.
        구동 누적 turn_align_s 또는 단계 TURN_ALIGN_TOTAL_S를 넘으면(>=) 정지·실패 '맞춤 실패' (12-03부터 실패 없이 진행하지 않음)"""
        a = sg["al"]
        el = now - a["t0"]
        dt = max(0.0, now - a["tp"])
        a["tp"] = now
        if self.hw.out_l < 0 < self.hw.out_r or self.hw.out_r < 0 < self.hw.out_l:   # 지난 틱 실제로 돌렸으면 구동 누적
            a["drive_s"] += dt
        lim_d, lim_t = float(self.set["turn_align_s"]), float(self.g["TURN_ALIGN_TOTAL_S"])
        if a["drive_s"] >= lim_d - 1e-9 or el >= lim_t - 1e-9:
            sg["align_rec"] = {"drive_s": round(a["drive_s"], 3), "s": round(el, 3), "result": "못 함", "start": a["start"], "line": pat}
            return self._turn_fail(now, "맞춤 실패", f"{txt}: 회전 끝 맞춤 못 함 · {a['start']} → {pat} "
                                   f"(구동 {a['drive_s']:.2f}/{lim_d:g}초 · 단계 {el:.2f}/{lim_t:g}초)")
        centered = pat in TURN_CENTER_PATTERNS
        a["found"] = a["found"] + 1 if centered and self._raw_pattern() == pat else 0
        if a["found"] >= int(self.g["FOUND_N"]):
            if self._halt(now):
                return
            sg["align_rec"] = {"drive_s": round(a["drive_s"], 3), "s": round(el, 3), "result": "맞춤", "start": a["start"], "line": pat}
            self._log(f"{txt}: 회전 끝 맞춤 · {a['start']} → {pat} (구동 {a['drive_s']:.2f}초) → 정지 확인")
            sg.update(ph="stop", stop_t=now, chk_t=None, stop_from="align")
            return
        if centered:                                       # 정렬된 선 위: 멈춘 채 연속 확인
            if self._halt(now):
                return
            self.reason = f"{txt} · 회전 끝 맞춤 · {pat} · 정렬 {a['found']}/{int(self.g['FOUND_N'])}"
            return
        pos = bar_pos(line)
        if pos is not None and pos != 0:                  # 반대쪽으로 넘어가면 방향 바꿈
            a["side"] = "R" if pos > 0 else "L"
        self._rotate(now, a["side"])
        self.reason = f"{txt} · 회전 끝 맞춤 {'왼쪽' if a['side'] == 'L' else '오른쪽'} · 구동 {a['drive_s']:.2f}초 · {pat}"

    def _turn_done(self, now, line, pat, seg, sg, txt, recover=False):
        self._turn_event(now, seg, sg, "새 선", pat)
        al = sg.get("align_rec")
        self._log(f"{txt} 끝 · 선 {sg['lines']}/{sg['n_line']} · 회전 {sg['rot_s']:.2f}초 · 끝 {sg['end_pat']}"
                  + (f" · 맞춤 {al['start']} → {al['line']}" if al else "") + f" · 정지 확인 {pat}")
        self.bias, self._bias_t, self.last_pos, self._corr_last = 0.0, None, 0.0, 0.0
        self.settle_until = now + 0.5
        self._next(now)
        if recover:
            self.sg["turn_recovery"] = {"deadline": min(sg["deadline"], now + float(self.g["TURN_RECOVER_S"])),
                                        "turn_deadline": sg["deadline"], "seen": 0, "following": False, "found": 0,
                                        "turn_deg": seg["deg"]}
            self._log(f"{txt}: 정지 확인 {pat} · 다음 따라가기에서 선 복귀")

    def _turn_fail(self, now, code, msg):
        """회전 실패: 실패 코드와 함께 turn_events에 남기고 복구 없이 정지·실패"""
        return self._fail(now, f"{msg} [{code}]", code=code)

    def _turn_event(self, now, seg, sg, result, pat):
        if sg.get("evt"):
            return
        sg["evt"] = True
        rot_s = sg.get("rot_s", now - sg["rot_t"] if "rot_t" in sg else 0.0)
        rate = self.turn_rate(seg["side"])[0]
        self.turn_events.append({"t": round(now - self.started, 3), "seg": self.si + 1, "group": seg["group"],
                                 "deg": seg["deg"], "side": seg["side"], "to": seg["to"],
                                 "n_line": sg.get("n_line", int(seg.get("n_line", self.g["TURN_N_LINE"]))),
                                 "lines": sg.get("lines", 0), "phase": sg.get("ph", "settle"),
                                 "rot_s": round(rot_s, 3), "est_deg": round(rot_s * rate, 1), "deg_per_s": rate,
                                 "result": result, "line": sg.get("end_pat", pat), "end_line": pat, "raw": self._raw(),
                                 "align": sg.get("align_rec"), "applied": sg.get("applied") or self._turn_applied(seg)})
        del self.turn_events[:-200]
    # ── 구간: 시간 회전 (12-10 조민경) ──
    def _s_spin(self, now, line, pat, seg, sg):
        txt = f"제자리 {'오른쪽' if seg['side'] == 'R' else '왼쪽'}"
        if now - sg["t0"] >= float(seg["sec"]):
            if self._halt(now):
                return
            self._log(f"{txt} {seg['sec']:g}초 회전 끝 · {pat}")
            self.bias, self._bias_t, self.last_pos, self._corr_last = 0.0, None, 0.0, 0.0
            self.settle_until = now + 0.5
            return self._next(now)
        self._rotate(now, seg["side"])
        self.reason = f"{txt} 시간 회전 {now - sg['t0']:.2f}/{seg['sec']:g}초 · {pat}"
    # ── 구간: 포크 ──
        # ── 구간: 포크 ──
    def _s_fork(self, now, line, pat, seg, sg):
        if self._halt(now):
            return
        at, op = seg["at"], seg["op"]
        lo, hi = self.set["fork_low"], self.set["fork_high"]
        if op == "none" or lo is None or hi is None:
            self.reason = f"{at} · 포크 {'생략(각도 미설정)' if op != 'none' else '없음'}"
            if now - sg["t0"] >= 0.5:
                return self._next(now)
            return
        target = hi if op == "lift" else lo
        if op == "lift":                                                   # 올릴 때: 한 번에 목표 각도로
            if "sent" not in sg:
                self.hw.fork(target)
                sg["sent"] = True
            done = now - sg["t0"] >= float(self.set["fork_wait_s"])
        else:                                                              # 내릴 때: 천천히 (초당 50°)
            start = sg.setdefault("f0", self.hw.fork_angle if self.hw.fork_angle is not None else hi)
            ramp = min(abs(target - start), 50.0 * (now - sg["t0"]))
            self.hw.fork(start + (ramp if target >= start else -ramp))
            done = (ramp >= abs(target - start)
                    and now - sg["t0"] >= abs(target - start) / 50.0 + float(self.set["fork_wait_s"]))
        self.reason = f"{at} · 포크 {self.hw.fork_angle:.0f}° → {target:.0f}°"
        if done:
            if at in PALLETS:
                self.state[at] = op == "drop"
                save_json(STATE_FILE, self.state)
            self._log(f"{at} 포크 {'들기' if op == 'lift' else '아래로' if op == 'low' else '내리기'} 끝")
            return self._next(now)

    # ── 구간: 대기 ──
    def _s_wait(self, now, line, pat, seg, sg):
        if self._halt(now):
            return
        self.state["pos"] = seg["at"]
        save_json(STATE_FILE, self.state)
        self.si += 1
        return self._finish("완료", f"{WAIT_POS.get(seg['at'], seg['at'])} 앞 가로선 십자({seg['at']})에 도착해 대기합니다.", now)

    # ── 작업 시작·정지 ──
    def begin(self, job, token):
        with self.lock:
            if self.active:
                raise ValueError("이미 작업 중입니다.")
            why = self._blocked()
            if why:
                raise ValueError(why)
            if self.fail:
                raise ValueError("직전 실패를 먼저 확인하세요: 현장에서 AGV 자세·팔레트를 확인하고 'AGV 위치'·'팔레트 상태'를 맞춘 뒤 '실패 확인'.")
            if not self.cfg.get("ports_confirmed"):
                raise ValueError("좌·우 모터 방향 확인 전에는 작업을 시작할 수 없어요. '좌·우 한쪽씩 시험' 뒤 '방향 확인 완료'를 켜세요.")
            if job not in JOBS:
                raise ValueError("모르는 작업입니다.")
            if not isinstance(token, str) or not re.fullmatch(r"[A-Za-z0-9-]{16,80}", token):
                raise ValueError("화면을 새로 열어 주세요.")
            geo = check_geo(self.g)
            if geo:
                raise ValueError("v4 설정값 검사 실패 → 시작 안 함: " + " / ".join(geo))
            if self.set_err:
                raise ValueError("설정 파일 문제 → 시작 안 함 (화면 '주행 설정'에서 고쳐 저장): " + " / ".join(self.set_err))
            bad = validate_settings(self.set, self.cfg) + turn_floor_errors(self.set, self.cfg)
            if bad:
                raise ValueError("주행 설정 검사 실패 → 시작 안 함: " + " / ".join(bad))
            if not self.ready():
                raise ValueError("밝은 바닥에서 '바닥 확인'을 먼저 하세요.")
            line = self.hw.read_line()
            if any(v is None for v in line):
                raise ValueError("센서 입력을 읽을 수 없습니다.")
            test = job in TEST_JOBS
            part = job in SEG_JOBS
            segs = (plan_test(job) if test else plan_segment(job, self.g) if part
                    else plan_job(job, self.state, self.g))
            pos = self.state.get("pos")
            if test or part:
                if not line[2]:      # 시험·구간 작업: 가운데 s2가 선 위(xx1xx)만 확인 (구간은 손으로 시작 자세에 놓음)
                    raise ValueError(f"가운데 센서(s2)가 선 위(xx1xx)에 오게 두세요. 지금 {pattern(line)}")
            elif pos in WAIT_POS:
                if not line[2]:      # 대기 위치: 가운데 s2가 세로선 위(xx1xx)
                    raise ValueError(f"AGV를 {WAIT_POS[pos]} 앞 가로선 십자({pos})에 회전 중심을 맞추고 북쪽을 보게 두세요 "
                                     f"(가운데 센서 s2가 선 위 xx1xx여야 함). 지금 {pattern(line)}")
            elif pattern(line) != MARK:
                raise ValueError(f"AGV를 {pos} 도크 끝까지 넣어 센서 {N_SENS}개가 정지선 위({MARK})에 오게 두세요. 지금 {pattern(line)}")
            self._reset()
            self.segs, self.si = segs, 0
            self.job, self.token = job, token
            self.started = self.alive = time.monotonic()
            self._prev_t = None
            self._last_pat = None
            self.manual = None
            self._spin = None
            self.samples.clear()
            self.mark_events, self.turn_events, self.pattern_log, self.agv_events = [], [], [], []
            self.search_events = []
            self.seg_log, self.summary = [], None
            self.applied = {"settings": dict(self.set), "v4": json.loads(json.dumps(self.g)),
                            "turn_deg_per_s": self.turn_rates(), "turn_cap": self.turn_cap(),
                            "hw": {k: self.cfg.get(k) for k in HW_DEFAULT if k not in ("i2c_bus",)},
                            "pwm_cap": self.hw.cap(), "speed_cm_s": round(self.v(), 2)}
            self.log.clear()
            self.report = None
            self.active = True
            if not test:             # 시험 작업은 AGV 위치를 바꾸지 않음
                self.state["pos"] = None
                save_json(STATE_FILE, self.state)
            self._log(f"시작: {job_texts(self.g)[job]} · 출력 {self.sp():.0f}% (추정 {self.v():.1f} cm/s) · 상한 {self.hw.cap():.0f}% · "
                      f"회전 탐색 왼 {self.turn_pct('L'):g}·오 {self.turn_pct('R'):g}% · 회전 상한 {self.turn_cap():g}% · "
                      f"강화 +{float(self.set['turn_boost_pct']):g}%p/{float(self.set['turn_boost_s']):g}초 · "
                      f"상한 시간 90° {float(self.set['turn_max_s_90']):g}·180° {float(self.set['turn_max_s_180']):g}초 · "
                      f"맞춤 {float(self.set['turn_align_s']):g}초 · 통과 보정 {self.set['pass_corr_mode']}")
            self._start_seg(self.started)
            return self.snapshot()

    def _record_stop_fault(self, failed):
        self.fault = f"정지 쓰기 실패: 채널 {failed} → 전원 확인 뒤 프로그램 다시 시작"
        self._log(self.fault)

    def _stop_hw(self):
        """8채널 정지 시도. 쓰기 실패 채널이 있으면 기록하고 fault(새 작업·손 조종 막음)"""
        failed = self.hw.stop(force=True)
        if failed:
            self._record_stop_fault(failed)
        return failed

    def _finish(self, outcome, detail, now=None):
        now = time.monotonic() if now is None else now
        self.active = False                          # 출력 쓰기 전에 먼저 비활성 (12-02 Codex ①)
        self.manual = None
        if outcome != "실패":
            failed = self.hw.halt()
            if failed:
                self._record_stop_fault(failed)
                return self._fail(now, self.fault, code="정지 쓰기 실패")
        self.report = {"result": outcome, "detail": detail, "seconds": round(now - self.started, 1),
                       "seg": min(self.si + 1, len(self.segs)), "segs": len(self.segs), "turns": len(self.turn_events),
                       "marks": len(self.mark_events)}
        self.moving_since = None
        threading.Timer(0.3, self._release).start()
        self.reason = detail
        self._log(detail)
        self._close_seg(now)                       # (12-06) 요약 표·기록 자동 저장 (주행은 이미 끝남)
        try:
            self.summary = self._build_summary()
        except Exception as error:                 # 요약 실패가 정지·실패 처리를 막지 않게
            self.summary = None
            self.log_warn = f"주행 요약 만들기 실패: {error}"
        self._save_run_log()

    def _build_summary(self):
        """(12-06) 작업 끝 요약 표: 기존 기록(seg_log·mark_events·turn_events·search_events)에서 계산"""
        rep = self.report or {}
        stop_no = self.fail["seg"] if (rep.get("result") == "실패" and self.fail) else rep.get("seg")
        stop_seg = next((r for r in self.seg_log if r["no"] == stop_no), None)
        applied = (self.applied or {}).get("settings") or self.set
        rows = []
        for rec in self.seg_log:
            no = rec["no"]
            row = {k: v for k, v in rec.items() if not k.startswith("_")}
            row["marks"] = [{"name": e["name"], "est_cm": e["est_cm"], "exp_cm": e["exp_cm"],
                             "diff_cm": None if e["exp_cm"] is None else round(e["est_cm"] - float(e["exp_cm"]), 1)}
                            for e in self.mark_events if e["seg"] == no]
            if rec["kind"] == "follow":
                se = [e for e in self.search_events if e["seg"] == no]
                # (12-06 20시) 꺾기 = 시작 횟수 (예전엔 '찾음'만 세서 한계로 끝난 꺾기가 0으로 보였음)
                row.update(steer_n=int(rec.get("_steer_n", 0)),
                           sweep_ok=sum(e["kind"] == "좌우" and e["result"] == "찾음" for e in se),
                           sweep_fail=sum(e["kind"] == "좌우" and e["result"] != "찾음" for e in se))
            if rec["kind"] == "turn":
                te = next((e for e in self.turn_events if e["seg"] == no), None)
                if te:
                    row["turn"] = {"deg": te["deg"], "side": te["side"], "rot_s": te["rot_s"], "est_deg": te["est_deg"],
                                   "end_pat": te["line"], "align": bool(te.get("align")), "result": te["result"]}
            rows.append(row)
        return {"result": rep.get("result"), "stop_seg": stop_no, "stop_name": stop_seg["name"] if stop_seg else None,
                "reason": rep.get("detail"), "job": self.job,
                "settings": {k: applied.get(k) for k in ("speed", "kp_diff", "kd_diff")},
                "seconds": rep.get("seconds"),
                "totals": {"marks": len(self.mark_events), "turns": len(self.turn_events),
                           "lost": sum(r.get("lost_n", 0) for r in self.seg_log),
                           "quick": sum(r.get("quick_n", 0) for r in self.seg_log),
                           "sweeps": sum(r.get("sweep_n", 0) for r in self.seg_log),
                           "steer": sum(int(r.get("_steer_n", 0)) for r in self.seg_log),
                           "sweep_ok": sum(e["kind"] == "좌우" and e["result"] == "찾음" for e in self.search_events),
                           "sweep_fail": sum(e["kind"] == "좌우" and e["result"] != "찾음" for e in self.search_events),
                           "nudges": sum(r.get("nudges", 0) for r in self.seg_log)},
                "segments": rows}

    def _save_run_log(self):
        """(12-06) export() 내용(요약 포함)을 LOG_DIR/YYYYMMDD_HHMMSS_<작업>_<결과>.json으로 저장, 최근 LOG_KEEP개만 유지.
        실패는 화면 경고만 (주행 막지 않음)"""
        if LOG_DIR is None:
            return
        try:
            LOG_DIR.mkdir(parents=True, exist_ok=True)
            # 파일 이름은 영문(노트북 배치 파일·scp에서 한글 이름 문제를 피함): 완료 = done, 실패(화면 정지 포함) = fail
            result = {"완료": "done", "실패": "fail"}.get((self.report or {}).get("result"), "end")
            name = f"{time.strftime('%Y%m%d_%H%M%S')}_{self.job}_{result}.json"
            path = LOG_DIR / name
            n = 1
            while path.exists():                   # 같은 초에 두 번 끝나면 번호
                n += 1
                path = LOG_DIR / name.replace(".json", f"_{n}.json")
            save_json(path, self.export())
            self.last_log_file = path.name
            olds = sorted(p for p in LOG_DIR.glob("[0-9]" * 8 + "_*.json"))
            for p in olds[:-LOG_KEEP]:
                p.unlink()
            if self.log_warn and self.log_warn.startswith("주행 기록"):
                self.log_warn = None
        except (OSError, TypeError, ValueError) as error:
            self.log_warn = f"주행 기록 저장 실패: {error}"
            self._log(self.log_warn)

    def _release(self):
        with self.lock:
            if not self.active and self.manual is None:
                failed = self._stop_hw()
                if failed and self.report and self.report.get("result") == "완료":
                    self._fail(time.monotonic(), self.fault, code="정지 쓰기 실패")

    def _fail(self, now, cause, code=None):
        """4모터 정지 · 작업 중단 · 마지막 구간·센서 패턴·원인 기록 (확인 전 새 작업·포크 막음)
        code: 실패 코드 (12-03 회전: 벗어남 실패/선 확정 못 함/상한 시간/6초 한계/정지 확인 실패/맞춤 실패/정지 쓰기 실패)"""
        if not self.active and self.fail is not None and self.report and self.report.get("result") == "실패":
            return                                   # 이미 실패로 끝남 (같은 틱에 두 번 부르지 않게)
        self.active = False                          # 출력 쓰기 전에 먼저 비활성 (12-02 Codex ①)
        self.manual = None
        if self._stop_hw() and code != "정지 쓰기 실패":
            cause = f"{cause} · {self.fault}"
            code = "정지 쓰기 실패"
        self.moving_since = None
        seg = self._seg()
        if seg is not None and seg["k"] == "turn" and not self.sg.get("evt"):   # 회전 중 다른 이유로 끝남(화면 정지·센서 끊김 등)
            self._turn_event(now, seg, self.sg, code or "중단: " + cause[:40], pattern(self.line))
        self.fail = {"cause": cause, "code": code, "time": time.strftime("%H:%M:%S"),
                     "t": round(now - self.started, 2) if self.started else None,
                     "seg": self.si + 1, "segs": len(self.segs),
                     "group": seg["group"] if seg else "-", "label": seg_label(seg) if seg else "-",
                     "pattern": pattern(self.line), "raw": self._raw(), "est_cm": round(self.sg.get("cm", 0.0), 1)}
        self._log(f"실패 · 구간 {self.si + 1} {self.fail['group']} · 패턴 {self.fail['pattern']} · {cause}")
        self._finish("실패", cause, now)

    def abort(self, why):
        """화면 정지·작업 취소. 12-02 Codex ①②: 출력 쓰기 전에 작업을 먼저 비활성으로 잠그고, 정지 번호를 올려
        그 전에 만들어진(늦게 도착한) 손 조종·시험 요청을 무시. 정지 쓰기가 실패해도 비활성은 그대로"""
        with self.lock:
            was_active = self.active
            self.active = False
            self.manual = None
            self.stop_seq += 1
            self._spin_end(time.monotonic())    # 화면 정지 = 누름 끝
            if was_active:
                self._fail(time.monotonic(), why)
            else:
                self._stop_hw()

    def _stale(self, seq):
        """화면이 보낸 정지 번호가 지금보다 옛것이면 True (정지 뒤 늦게 도착한 요청). seq 없음(옛 화면·검사) = 그대로 받음"""
        if seq is None:
            return False
        if not isinstance(seq, int) or isinstance(seq, bool):
            raise ValueError("정지 번호가 올바르지 않습니다.")
        if seq != self.stop_seq:
            self.stale_manual += 1
            return True
        return False

    def clear_fail(self):
        with self.lock:
            if self.active:
                raise ValueError("작업 중입니다.")
            if self.fail:
                self._log(f"실패 확인: {self.fail['cause']}")
            self.fail = None
            return self.snapshot()

    def heartbeat(self, token):
        with self.lock:
            if self.active and self.token == token:
                self.alive = time.monotonic()
            return self.snapshot()

    def stop(self):
        with self.lock:
            self.abort("화면에서 정지했습니다.")
            return self.snapshot()

    def manual_drive(self, pct, fwd, turn, seq=None):
        """손 조종: fwd(−1·0·1) 앞/뒤, turn(−1·0·1) 왼/오른 (제자리 회전). 누르는 동안만.
        seq: 화면이 마지막으로 본 정지 번호 → 옛 번호면 구동 요청은 무시 (멈춤 요청 pct 0은 늘 받음)"""
        with self.lock:
            if pct != 0 and (fwd or turn) and self._stale(seq):
                return self.snapshot()
            if self.active:
                raise ValueError("작업 중에는 손 조종을 할 수 없어요.")
            why = self._blocked()
            if why:
                raise ValueError(why)
            if not self.cfg.get("ports_confirmed"):
                raise ValueError("좌·우 방향 확인 전에는 손 조종 주행을 막아요. '좌·우 한쪽씩 시험'을 쓰세요.")
            if self.set_err and pct != 0 and (fwd or turn):
                raise ValueError("설정 파일 문제로 손 조종을 막아요 (화면 '주행 설정'에서 고쳐 저장): " + " / ".join(self.set_err))
            if (not isinstance(pct, (int, float)) or isinstance(pct, bool) or not 0 <= pct <= 100
                    or fwd not in (-1, 0, 1) or turn not in (-1, 0, 1)):
                raise ValueError("손 조종 값이 올바르지 않습니다.")
            if pct == 0 or (fwd == 0 and turn == 0):
                self.manual = None
                self._stop_hw()
                self._spin_end(time.monotonic())    # 버튼 뗌 = 누름 끝
                return self.snapshot()
            self.manual = {"kind": "drive", "pct": float(pct), "fwd": fwd, "turn": turn, "t": time.monotonic()}
            return self.snapshot()

    def side_test(self, side, pct, seq=None):
        """좌·우 한쪽씩 시험: 누르는 동안만, 출력 100% 이하(바퀴 든 상태에서만). 방향 확인 전에도 허용 · seq는 manual_drive와 같음"""
        with self.lock:
            if pct != 0 and self._stale(seq):
                return self.snapshot()
            if self.active:
                raise ValueError("작업 중에는 안 돼요.")
            why = self._blocked()
            if why:
                raise ValueError(why)
            if side not in ("L", "R") or not _num(pct) or abs(pct) > SIDE_TEST_MAX:
                raise ValueError(f"한쪽 시험은 L/R, 출력 −{SIDE_TEST_MAX:.0f}~{SIDE_TEST_MAX:.0f}%만 됩니다.")
            if pct == 0:
                self.manual = None
                self._stop_hw()
                return self.snapshot()
            self.manual = {"kind": "side", "side": side, "pct": float(pct), "t": time.monotonic()}
            return self.snapshot()

    def wheel_test(self, wheel, pct, seq=None):
        """바퀴 하나씩 시험(12-02): 누르는 동안만 그 바퀴 하나만 앞으로, 출력 SIDE_TEST_MAX 이하(바퀴 든 상태에서만).
        그 쪽 극성 뒤집기·그 바퀴 wheel_invert 적용. 방향 확인 전에도 허용 · seq는 manual_drive와 같음"""
        with self.lock:
            if pct != 0 and self._stale(seq):
                return self.snapshot()
            if self.active:
                raise ValueError("작업 중에는 안 돼요.")
            why = self._blocked()
            if why:
                raise ValueError(why)
            if not isinstance(pct, (int, float)) or isinstance(pct, bool) or not 0 <= pct <= SIDE_TEST_MAX:
                raise ValueError(f"바퀴 하나씩 시험은 앞으로 0~{SIDE_TEST_MAX:.0f}%만 됩니다.")
            ws = self.hw.wheels()                 # _blocked()가 설정 오류를 먼저 막으므로 채널은 정상
            if wheel not in ws:
                raise ValueError(f"바퀴 이름은 {'·'.join(ws)} 중 하나 (보드 2가 없으면 LF·RF만)")
            if pct == 0:
                self.manual = None
                self._stop_hw()
                return self.snapshot()
            self.manual = {"kind": "wheel", "wheel": wheel, "side": ws[wheel][0], "pct": float(pct), "t": time.monotonic()}
            return self.snapshot()

    def set_ports(self, confirmed):
        with self.lock:
            if self.active:
                raise ValueError("작업을 정지한 뒤 하세요.")
            if not isinstance(confirmed, bool):
                raise ValueError("값이 올바르지 않습니다.")
            if confirmed and self.hw.errors:
                raise ValueError("하드웨어 설정 오류부터 고치세요: " + " / ".join(self.hw.errors))
            self.manual = None
            self._spin = None
            if self._stop_hw():
                raise ValueError(self.fault)
            self.cfg["ports_confirmed"] = confirmed
            save_json(HW_FILE, self.cfg)
            self._log(f"좌·우 방향 확인: {'완료' if confirmed else '해제'}")
            return self.snapshot()

    def set_hw(self, values):
        """화면에서 바꿀 수 있는 하드웨어 값 (극성·보정·제동·센서 극성). 채널·핀은 agv_v4_hw.json에서만"""
        with self.lock:
            if self.active:
                raise ValueError("작업을 정지한 뒤 바꾸세요.")
            if not isinstance(values, dict):
                raise ValueError("값이 올바르지 않습니다.")
            for k, v in values.items():
                if k in HW_EDITABLE_BOOL:
                    if not isinstance(v, bool):
                        raise ValueError(f"{k}: 참/거짓만")
                elif k in HW_EDITABLE_NUM:
                    lo, hi = HW_EDITABLE_NUM[k]
                    if not isinstance(v, (int, float)) or isinstance(v, bool) or not lo <= v <= hi:
                        raise ValueError(f"{k}: {lo}~{hi} 사이로 넣으세요.")
                elif k == "wheel_invert":          # 바뀐 바퀴만 보내도 됨 → 나머지는 지금 값과 합침
                    if not isinstance(v, dict) or not set(v) <= set(WHEELS) or not all(isinstance(x, bool) for x in v.values()):
                        raise ValueError("wheel_invert: LF·RF·LR·RR에 참/거짓만")
                else:
                    raise ValueError(f"화면에서 바꿀 수 없는 값: {k}")
            if "wheel_invert" in values:
                values = dict(values, wheel_invert=dict(self.cfg.get("wheel_invert") or {w: False for w in WHEELS}, **values["wheel_invert"]))
            self.manual = None
            self._spin = None
            if self._stop_hw():
                raise ValueError(self.fault)
            if any(k in values and values[k] != self.cfg.get(k) for k in ("left_invert", "right_invert", "wheel_invert")):
                self.cfg["ports_confirmed"] = False      # 극성을 바꾸면 방향 확인을 다시
            if "sensor_active_low" in values and values["sensor_active_low"] != self.cfg.get("sensor_active_low"):
                self.cfg["floor_ok"] = False
            self.cfg.update(values)
            self.hw.errors = check_hw(self.cfg)
            save_json(HW_FILE, self.cfg)
            return self.snapshot()

    def fork_test(self, angle):
        with self.lock:
            if self.active:
                raise ValueError("작업 중에는 안 돼요.")
            if self.fault:
                raise ValueError(self.fault)
            if self.fail:
                raise ValueError("직전 실패 확인 전에는 포크를 움직이지 않아요. 현장 확인 뒤 '실패 확인'을 누르세요.")
            if not isinstance(angle, (int, float)) or isinstance(angle, bool) or not 0 <= angle <= 180:
                raise ValueError("포크 각도는 0~180°")
            self.hw.fork(angle)
            return self.snapshot()

    def calibrate(self):
        """바닥 확인: 밝은 바닥 위에서 센서 5개가 모두 흰색(00000)으로 읽혀야 통과."""
        with self.lock:
            if self.active:
                raise ValueError("작업을 정지한 뒤 하세요.")
            lv = self.hw.gpio()
            black = self.hw.black_level()
            bad = [p for p in self.hw.pins() if lv.get(p) == black]
            self.cfg["floor_ok"] = not bad and len(lv) == N_SENS
            save_json(HW_FILE, self.cfg)
            if bad:
                raise ValueError(f"밝은 바닥인데 검정으로 읽히는 센서: GPIO {bad}. 센서 높이·가변저항 또는 sensor_active_low를 확인하세요.")
            return self.snapshot()

    def set_settings(self, values, note=None):
        """note: 기록 줄 끝에 붙는 짧은 말 (예: '기본값으로(거리)')"""
        with self.lock:
            if self.active:
                raise ValueError("작업을 정지한 뒤 바꾸세요.")
            if not isinstance(values, dict):
                raise ValueError("값이 올바르지 않습니다.")
            for k in values:
                if k not in LIMITS and k != "pass_corr_mode":       # turn_deg_per_s_l/_r는 측정 '적용'으로만
                    raise ValueError(f"모르는 설정: {k}")
            # 12-03: 검증 하나(validate_settings)로 합친 전체를 검사 → 저장 성공 뒤에만 메모리에 반영. 저장 때 손 조종 정지
            cand = dict(self.set, **values)
            bad = validate_settings(cand, self.cfg)
            if bad:
                raise ValueError("설정 거부: " + " / ".join(bad))
            changed = [k for k in values if values[k] != self.set.get(k)]     # 26과 26.0은 같은 값
            if any(k in GEO_SET_KEYS for k in changed):         # (12-06) 거리 묶음은 check_geo 통과해야 저장
                geo = check_geo(settings_to_g(cand, g_copy(self.g), changed))
                if geo:
                    raise ValueError("거리 검사 실패 → 저장 안 함: " + " / ".join(geo))
            self.manual = None
            self._spin = None
            if self._stop_hw():
                raise ValueError(self.fault)
            save_json(SET_FILE, cand)
            old = self.set
            self.set = cand
            self.set_err = []
            settings_to_g(cand, self.g, changed)
            self._log("주행 설정 저장: " + ", ".join(f"{k}={v}" for k, v in values.items()))
            self._history(old, changed, note)
            return self.set

    def _history(self, old, changed, note=None):
        """(12-06) 바뀐 값만 '시각 · 이름 · 이전 → 새 값' 한 줄씩 LOG_DIR/settings_history.txt에 추가. 실패는 화면 경고만"""
        if not changed:
            return
        ts = time.strftime("%Y-%m-%d %H:%M:%S")
        tail = f" · {note}" if note else ""
        lines = [f"{ts} · {k} · {old.get(k)} → {self.set.get(k)}{tail}" for k in changed]
        self.set_history.extend(lines)
        if LOG_DIR is None:
            return
        try:
            LOG_DIR.mkdir(parents=True, exist_ok=True)
            with open(LOG_DIR / HISTORY_FILE, "a", encoding="utf-8") as f:
                f.write("\n".join(lines) + "\n")
        except OSError as error:
            self.log_warn = f"설정 기록 저장 실패: {error}"
            self._log(self.log_warn)

    def set_state(self, values):
        with self.lock:
            if self.active:
                raise ValueError("작업을 정지한 뒤 바꾸세요.")
            if not isinstance(values, dict) or not all((k in PALLETS and isinstance(v, bool)) or (k == "pos" and v in POSITIONS)
                                                        for k, v in values.items()):
                raise ValueError("값이 올바르지 않습니다.")
            self.state.update(values)
            save_json(STATE_FILE, self.state)
            return self.state

    def snapshot(self):
        with self.lock:
            now = time.monotonic()
            black = self.hw.black_level()
            seg = self._seg()
            return {
                "service": SERVICE, "sim": self.sim, "active": self.active, "job": self.job,
                "ready": self.ready(), "fault": self.fault, "fail": self.fail, "hwErrors": list(self.hw.errors),
                "hwWarn": list(HW_WARN), "hwNotes": hw_notes(self.cfg),
                "wheels": [] if self.hw.errors else list(self.hw.wheels()),"patternKind": classify(pattern(self.line)) if None not in self.line else "-",
                "geoErrors": check_geo(self.g),
                "geo": dict({k: self.g[k] for k in ("D_CM", "R_CM", "LANE_GAP_CM", "CROSS_FROM_DOCK_CM", "CROSS_TO_SP_CM",
                                                    "TAPE_WIDTH_CM", "OUT_FROM_DOCK_CM", "SP_BRANCH_CM", "TURN_DEG_PER_S_L",
                                                    "TURN_DEG_PER_S_R", "TURN_N_LINE", "TURN_RUN_MAX_S", "TURN_STOP_WAIT_S",
                                                    "TURN_STOP_CHECK_S", "TURN_ALIGN_TOTAL_S", "CLEAR_N", "FOUND_N",
                                                     "SETTLE_KP_MULT",
                                                    "SEARCH_SWEEP_DEG", "SEARCH_SWEEP_S", "SEARCH_TRIES",
                                                    "SEARCH_RESET_CM", "SEARCH_NEAR_CM", "SEARCH_NEAR_DEG", "PASS_CM", "PATTERN_N", "MARK_TOL_CM", "LOST_MAX_CM")},
                            SP_FROM_DOCK_CM=sp_from_dock(self.g)),
                "turnRate": self.turn_rates(), "turnRateRange": list(TURN_RATE_RANGE),
                "turnCap": self.turn_cap(), "turnCapLimit": self.cfg.get("turn_cap_limit"), "turnMinPct": TURN_MIN_PCT,
                "setErrors": list(self.set_err),
                "turnFloorErrors": turn_floor_errors(self.set, self.cfg),
                "turn_meas": self.turn_meas,
                "speedCm": round(self.v(), 1),
                "portsConfirmed": bool(self.cfg.get("ports_confirmed")), "line": list(self.line),
                "lastPattern": pattern(self.line),
                "sensors": [{"pin": p, "raw": self.hw.raw.get(p), "black": black,
                             "recent": seen is not None and now - seen < 1.0}
                            for p, seen in zip(self.hw.pins(), self.sensor_seen_at)],
                "motorL": round(self.hw.out_l, 1), "motorR": round(self.hw.out_r, 1), "braking": self.hw.braking,
                "cap": self.hw.cap(), "fork": self.hw.fork_angle,
                "hw": {k: self.cfg.get(k) for k in ("l298_in", "l298_in_b", "l298_mode", "board1_side", "fork_channel", "sensor_pins", "sensor_active_low",
                                                    "left_invert", "right_invert", "wheel_invert", "left_trim", "right_trim",
                                                    "back_invert", "brake_on_stop", "pwm_max_pct")},
                "manual": None if self.manual is None else {k: v for k, v in self.manual.items() if k != "t"},
                "stopSeq": self.stop_seq, "staleManual": self.stale_manual, "stopFailed": list(self.hw.stop_failed),
                "segs": [{"group": s["group"], "k": s["k"], "pt": s["pt"], "label": seg_label(s)} for s in self.segs],
                "segIndex": self.si, "segLabel": seg_label(seg) if (seg and self.active) else None,
                "segCm": round(self.sg.get("cm", 0.0), 1) if self.active else None,
                "elapsed": round(now - self.started, 1) if self.active else 0,
                "reason": self.reason, "report": self.report, "log": list(reversed(self.log[-16:])),
                "state": self.state,
                "summary": None if self.active else self.summary,      # (12-06) 작업 끝 요약 표
                "setHistory": list(self.set_history), "logWarn": self.log_warn, "lastLogFile": self.last_log_file,
            }

    def export(self):
        with self.lock:
            return {"applied_settings": self.applied, "job": self.job, "report": self.report, "fail": self.fail,
                    "summary": self.summary,
                    "plan": [dict(s, label=seg_label(s)) for s in self.segs],
                    "settings": self.set, "log": self.log,
                    "mark_events": list(self.mark_events), "turn_events": list(self.turn_events), "search_events": list(self.search_events),
                    "agv_events": list(self.agv_events),
                    "pattern_log": list(self.pattern_log),
                    "samples": [{k: v for k, v in s.items() if k != "_t"} for s in self.samples]}


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def send(self, status, data, ctype):
        self.send_response(status)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(data)

    def reply(self, value, status=200):
        self.send(status, json.dumps(value, ensure_ascii=False).encode("utf-8"), "application/json; charset=utf-8")

    def do_GET(self):
        r = self.server.runner
        if self.path == "/":
            self.send(200, (HERE / "agv_v4.html").read_bytes(), "text/html; charset=utf-8")
        elif self.path == "/api/state":
            self.reply(r.snapshot())
        elif self.path == "/api/jobs":
            self.reply(job_texts(r.g))
        elif self.path == "/api/settings":
            self.reply(r.set)
        elif self.path == "/api/settings_meta":          # (12-06) 화면 묶음·기본값('기본값으로' 버튼)·범위
            self.reply({"default": SETTINGS_DEFAULT, "groups": SET_GROUPS,
                        "limits": {k: list(v) for k, v in LIMITS.items()}})
        elif self.path == "/api/report":
            self.reply(r.export())
        else:
            self.reply({"error": "없는 주소"}, 404)

    def do_POST(self):
        if self.headers.get_content_type() != "application/json":
            return self.reply({"error": "JSON만 받습니다."}, 415)
        try:
            n = int(self.headers.get("Content-Length", "0"))
            if not 2 <= n <= 8192:
                raise ValueError("요청 크기 오류")
            b = json.loads(self.rfile.read(n))
            if not isinstance(b, dict):
                raise ValueError("요청 형식 오류")
            r = self.server.runner
            p = self.path
            if p == "/api/start":
                out = r.begin(b.get("job"), b.get("token"))
            elif p == "/api/heartbeat":
                out = r.heartbeat(b.get("token"))
            elif p == "/api/stop":
                out = r.stop()
            elif p == "/api/clear_fail":
                out = r.clear_fail()
            elif p == "/api/manual":
                out = r.manual_drive(b.get("pct"), b.get("fwd"), b.get("turn"), b.get("seq"))
            elif p == "/api/side":
                out = r.side_test(b.get("side"), b.get("pct"), b.get("seq"))
            elif p == "/api/wheel":
                out = r.wheel_test(b.get("wheel"), b.get("pct"), b.get("seq"))
            elif p == "/api/turn_rate":
                out = r.set_turn_rate(b.get("deg_per_s"), b.get("side"))
            elif p == "/api/ports":
                out = r.set_ports(b.get("confirmed"))
            elif p == "/api/hw":
                out = r.set_hw(b.get("values"))
            elif p == "/api/fork":
                out = r.fork_test(b.get("angle"))
            elif p == "/api/calibrate":
                out = r.calibrate()
            elif p == "/api/settings":
                note = b.get("note")
                out = r.set_settings(b.get("values"), note if isinstance(note, str) and len(note) <= 30 else None)
            elif p == "/api/pallets":
                out = r.set_state(b.get("values"))
            else:
                return self.reply({"error": "없는 주소"}, 404)
        except (ValueError, TypeError) as e:
            return self.reply({"error": str(e)}, 400)
        except OSError as e:
            return self.reply({"error": f"장치 접근 실패: {e}"}, 503)
        self.reply(out)


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--port", type=int, default=8004)
    ap.add_argument("--fake", "--sim", dest="fake", action="store_true", help="가상 PCA9685·GPIO (PC 확인용)")
    a = ap.parse_args()
    try:
        cfg = load_hw() if not a.fake else json.loads(json.dumps(HW_DEFAULT))
    except (OSError, ValueError) as error:
        raise SystemExit(f"하드웨어 설정 오류 (구동 안 함): {error}") from error
    try:
        hw = Hardware(cfg, a.fake)
    except OSError as e:
        raise SystemExit(f"AGV 장치 연결 실패: {e} · HAT 전원·I2C·권한 확인")
    if hw.errors:
        print("하드웨어 설정 오류 (구동 안 함):", " / ".join(hw.errors), flush=True)
    geo = check_geo(V4)
    if geo:
        print("v4 설정값 검사 실패 (작업 시작 안 됨):", " / ".join(geo), flush=True)
    with ThreadingHTTPServer(("127.0.0.1", a.port), Handler) as server:
        server.runner = Runner(hw, a.fake)
        for name in ("SIGTERM", "SIGHUP"):
            if hasattr(signal, name):
                signal.signal(getattr(signal, name), lambda *_: (_ for _ in ()).throw(KeyboardInterrupt))
        print(f"AGV v4(H자) 시험 준비 · http://127.0.0.1:{server.server_port} · {'가상 장치' if a.fake else '실물'}", flush=True)
        try:
            server.serve_forever()
        except KeyboardInterrupt:
            pass
        finally:
            server.runner.abort("프로그램 종료")
            hw.stop(force=True)


if __name__ == "__main__":
    main()
