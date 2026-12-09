# AGV

- 담당: R6 조민경
- 하는 일: Raspberry Pi 4 지게차형 AGV(앞바퀴 조향·뒷바퀴 구동)가 검은 전기 테이프 선을 따라 천천히 주행하고, 포크로 팔레트를 옮깁니다. 반출 판단(배차)은 이 폴더의 **배차 프로그램**(`dispatcher/`, PC에서 MES와 따로 실행)이 하고, `agv_remote.py`는 실제 주행 프로그램입니다.
- 현재 상태: 라인 트레이싱(PID 조향)과 손 조종까지 구현. 차량의 MQTT 명령 수신과 교차점 회전·팔레트 작업은 통합 시험이 남아 있습니다.

## 파일

| 파일 | 내용 |
|---|---|
| `agv_remote.py` | AGV 본 프로그램 (Pi에서 실행, 파이썬 기본 기능만 사용). 라인 센서 5눈 → PID 조향, 손 조종, 정지 사유 기록 |
| [`v4/agv_v4_mqtt.py`](v4/README.md) | Pi의 v4 주행 시험판에 연결하는 MQTT 실행본. 수신 여부 조회와 이전 명령 차단을 SQLite에 저장 |
| `agv_remote.html` | 조종·상태 화면 (`http://<AGV주소>:8000`) |
| `run_agv.sh` | Pi에서 실행: 와이파이 절전 끄기 → 예전 프로그램 종료 → 새로 실행 |
| `AGV_START.bat` / `agv_start.ps1` | PC에서 한 번에: AGV 찾기 → 프로그램 보내기 → 실행 → 조종 화면 열기 |
| `docs/작업_테이프_배치.png` | 테이프 배치 초안 |
| `dispatcher/` | **AGV 배차 프로그램** (C#, PC에서 실행). R1 교체 요청(`SWAP_REQUEST`·`SWAP_TEST`) → 대기열·예비 팔레트 확인 → R1 도크 사용 허가 → `agv/cmd` SWAP, ACK 재전송·시간 초과, 일시정지·재개. MES와 같은 DB 사용 |

## 실행 방법

- **PC에서 (보통):** AGV 전원을 켜고, PC와 AGV를 같은 와이파이에 연결한 뒤 `AGV_START.bat` 실행. 처음 한 번만 Pi 비밀번호를 물어봅니다.
- **Pi에서 직접:** `bash run_agv.sh`
- **하드웨어 없이 화면만 시험:** `python3 agv_remote.py --sim`

## 배차 프로그램 (`dispatcher/`)

R1 「역할 분담 v2 연동 협의안」(2026-11-18) 3절: MES 웹을 다시 켜도 AGV 작업이 끊기지 않도록 배차를 MES 밖으로 뺐습니다.

- 실행: `dispatcher/run_dispatcher.bat` (MES와 같은 PC, 창을 켜 둠). 설정은 `dispatcher/dispatcher.json` — DB·브로커가 MES `appsettings.json`과 같아야 함
- 받는 것: `line/mes/cmd`의 `SWAP_REQUEST`·`SWAP_TEST`·`SWAP_STATUS?`, `line/agv/dock/reply`의 `DOCK_ACCESS_RESULT` (R1. 자동 교체와 조회는 `line/agv/cmd`·`line/req`도 받음), `agv/dispatch/cmd` (MES 웹·WPF: `DISPATCH`[시험 설정에서만]·`RETURN_PALLET`·`PAUSE`·`RESUME`·`STATUS?`), `agv/event`·`agv/state` (AGV)
- 만재 전 수동 교환은 `line/mes/cmd`의 `SWAP_TEST`를 사용합니다. R1 도크 허가가 필요하며, 기존 팔레트의 실제 적재량을 보존합니다. WPF에서 실제 장비까지의 연동 조건은 [수동 점검 R6 회신](../docs/협의/2026-11-24_수동점검/회신_R6.md)을 확인합니다.
- 보내는 것: `mes/line/reply` (R1에 `SWAP_ACK/PROGRESS/DONE/ERR`, `agv/line/reply`에도 같이), `agv/line/dock/request` (R1에 `DOCK_ACCESS_REQUEST`), `agv/cmd` (AGV), `agv/dispatch/reply`·`agv/dispatch/event` (MES·WPF), `agv/dispatch/state` (유지, 5초마다 · 꺼지면 `online:false`)
- 안전 (R7 PR #24 검토 2026-11-19): 일시정지 중에는 AGV에 명령을 보내지 않음(새 작업·재전송·도크 허가 요청). 다시 켰을 때나 브로커에 다시 붙었을 때 끝나지 않은 작업이 있으면 **일시정지로 시작** → 차량·팔레트를 확인하고 WPF에서 [재개]. 끊기기 직전 발행 대기열에 남은 SWAP도 재개 전에는 버리고, 재개 뒤 같은 번호로 다시 보냄
- 작업 중 재개 (R1 2026-11-20): 작업자가 도크 안/밖을 고르고, 차량 `agv/state`(`jobId`·30초 이내·`lastStep`)가 기록과 맞으면 R1에 재개 허가(`resume:true`) → 허가 뒤 `agv/cmd` `RESUME`. 빈 팔레트를 놓은 뒤 20초(`ExitTimeoutS`) 안에 이탈선 `DONE`이 없으면 R1에 `DELAYED`(`AGV_EXIT_TIMEOUT`)
- v4 교체 도중 정지는 차량과 두 팔레트의 실제 위치를 확인하고 MES에서 [수동 교체 완료 확인]으로 같은 작업을 정리합니다. [v4 현장 절차](v4/README.md#교체-도중-agv-일시정지)
- H-018 송신 불명확 복구는 배차 [재개]에서 같은 차량 명령 번호의 `SWAP_RECEIPT_QUERY`를 보냅니다. v4와 모의 AGV는 해당 명령의 미수신과 재실행 차단을 함께 확인한 경우에만 해제 근거를 반환합니다. 보관된 v4 가상 하드웨어에서 수신부를 시험했으며 실제 Pi와 라인 시험이 남아 있습니다. [v4 실행과 확인 절차](v4/README.md)
- `dispatcher.json`: `DockPermitRequired`(R1 도크 허가, 기본 켬. 끄는 건 `TestMode`일 때만 통함) · `DockRetryS`(거절·무응답 뒤 같은 jobId·새 요청 ID로 다시 묻기, 5초 — R1 회신) · `TestMode`(MES 직접 교환 받기, 기본 끔) · `Compat.SwapOnMesTopic`(`mes/line/reply`로 답, R1이 쓰는 토픽이라 켜 둠)
- `agv/dispatch/*` 토픽 이름과 AGV `PAUSE`/`RESUME` 명령은 R6 제안 — 미정 / 담당 R1·R7 확인
- 시험: `mes/tests/WaferMes.Tests/AgvDispatcherTests.cs` (`mes/run_tests.bat`)

## 하드웨어

Raspberry Pi 4 + Adeept Robot HAT (PCA9685 I2C 0x5f, 50 Hz) · 뒷바퀴 모터 M1 · 앞바퀴 조향 서보 MG90S 0번 채널 · 포크 서보 1번 채널 · 라인 센서 5눈 GPIO 5, 6, 13, 19, 26

## 안전

- 손 조종은 신호가 1초, 라인 모드는 1.5초 끊기면 정지합니다.
- 프로그램이 끝나거나 창이 닫히면 모터를 멈춘 뒤 종료합니다.
