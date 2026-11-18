# AGV

- 담당: R6 조민경
- 하는 일: Raspberry Pi 4 지게차형 AGV(앞바퀴 조향·뒷바퀴 구동)가 검은 전기 테이프 선을 따라 천천히 주행하고, 포크로 팔레트를 옮깁니다. 반출 판단(배차)은 이 폴더의 **배차 프로그램**(`dispatcher/`, PC에서 MES와 따로 실행)이 하고, `agv_remote.py`는 실제 주행 프로그램입니다.
- 현재 상태: 라인 트레이싱(PID 조향)과 손 조종까지 구현. 교차점 회전·팔레트 작업은 팀 테이프 배치가 정해진 뒤 추가합니다.

## 파일

| 파일 | 내용 |
|---|---|
| `agv_remote.py` | AGV 본 프로그램 (Pi에서 실행, 파이썬 기본 기능만 사용). 라인 센서 5눈 → PID 조향, 손 조종, 정지 사유 기록 |
| `agv_remote.html` | 조종·상태 화면 (`http://<AGV주소>:8000`) |
| `run_agv.sh` | Pi에서 실행: 와이파이 절전 끄기 → 예전 프로그램 종료 → 새로 실행 |
| `AGV_START.bat` / `agv_start.ps1` | PC에서 한 번에: AGV 찾기 → 프로그램 보내기 → 실행 → 조종 화면 열기 |
| `docs/작업_테이프_배치.png` | 테이프 배치 초안 |
| `dispatcher/` | **AGV 배차 프로그램** (C#, PC에서 실행). R1 교체 요청(`SWAP_REQUEST`) → 대기열·예비 팔레트 예약 → `agv/cmd` SWAP, ACK 재전송·시간 초과, 일시정지·재개. MES와 같은 DB 사용 |

## 실행 방법

- **PC에서 (보통):** AGV 전원을 켜고, PC와 AGV를 같은 와이파이에 연결한 뒤 `AGV_START.bat` 실행. 처음 한 번만 Pi 비밀번호를 물어봅니다.
- **Pi에서 직접:** `bash run_agv.sh`
- **하드웨어 없이 화면만 시험:** `python3 agv_remote.py --sim`

## 배차 프로그램 (`dispatcher/`)

R1 「역할 분담 v2 연동 협의안」(2026-11-18) 3절: MES 웹을 다시 켜도 AGV 작업이 끊기지 않도록 배차를 MES 밖으로 뺐습니다.

- 실행: `dispatcher/run_dispatcher.bat` (MES와 같은 PC, 창을 켜 둠). 설정은 `dispatcher/dispatcher.json` — DB·브로커가 MES `appsettings.json`과 같아야 함
- 받는 것: `line/mes/cmd`·`line/req`의 `SWAP_REQUEST`·`SWAP_STATUS?` (R1), `agv/dispatch/cmd` (MES 웹·WPF: `DISPATCH`·`RETURN_PALLET`·`PAUSE`·`RESUME`·`STATUS?`), `agv/event`·`agv/state` (AGV)
- 보내는 것: `mes/line/reply` (R1에 `SWAP_ACK/PROGRESS/DONE/ERR`, 예전과 같은 토픽·작업 ID), `agv/cmd` (AGV), `agv/dispatch/reply`·`agv/dispatch/event` (MES·WPF), `agv/dispatch/state` (유지, 5초마다 · 꺼지면 `online:false`)
- `agv/dispatch/*` 토픽 이름과 AGV `PAUSE`/`RESUME` 명령은 R6 제안 — 미정 / 담당 R1·R7 확인
- 시험: `mes/tests/WaferMes.Tests/AgvDispatcherTests.cs` (`mes/run_tests.bat`)

## 하드웨어

Raspberry Pi 4 + Adeept Robot HAT (PCA9685 I2C 0x5f, 50 Hz) · 뒷바퀴 모터 M1 · 앞바퀴 조향 서보 MG90S 0번 채널 · 포크 서보 1번 채널 · 라인 센서 5눈 GPIO 5, 6, 13, 19, 26

## 안전

- 손 조종은 신호가 1초, 라인 모드는 1.5초 끊기면 정지합니다.
- 프로그램이 끝나거나 창이 닫히면 모터를 멈춘 뒤 종료합니다.
