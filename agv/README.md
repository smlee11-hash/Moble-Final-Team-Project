# AGV

> 상태: 기준 · 담당: R6 조민경 · 최종 수정: 2026-12-10

- 하는 일: Raspberry Pi에 연결한 4륜 탱크식 AGV가 바닥의 검은 테이프(H자 경로)를 따라 달리며 포크로 팔레트를 교체합니다. 반출 판단(배차)은 이 폴더의 **배차 프로그램**(`dispatcher/`, PC에서 MES와 따로 실행)이 하고, 차량 주행 본체는 `v4/agv_v4.py`입니다.
- 현재 상태: v4 주행 본체로 A·B 교체 실물 주행을 현장에서 확인했습니다. MQTT 연동(`v4/agv_v4_mqtt.py`)의 실제 Pi·라인 시험은 남아 있습니다.

## 하드웨어 (v4)

| 항목 | 값 |
|---|---|
| 구동 | 4륜 탱크식, TT 모터 4개. 좌우 바퀴를 반대로 돌려 제자리 회전 (조향 서보 없음) |
| 모터 드라이버 | L298N 2개, `mirror` 방식: 보드 1 = 앞바퀴(HAT PWM 4·5·6·7 → IN1~IN4), 보드 2 = 뒷바퀴(PWM 12·13·14·15 → IN1~IN4). 각 보드 OUT1·2 왼쪽, OUT3·4 오른쪽 |
| 제어 보드 | Raspberry Pi + Adeept Robot HAT (PCA9685 I2C 0x5F, 50 Hz) · Pi 모델 확인 필요 |
| 포크 | 서보 1개, PCA9685 1번 채널 (`fork_channel` 1, 500~2600 µs) |
| 라인 센서 | 5개, 왼→오 L·s1·s2·s3·R = GPIO 6·13·19·26·5 (물리 31·33·35·37·29번). s1~s3은 3채널 기판(눈 간격 1.23 cm), L·R은 s2에서 양쪽 약 4.4 cm |
| 센서 ~ 회전 중심 | `D_CM` 11.5 cm (최근 실측 11.75 cm, 코드 반영 여부 확인 필요) |
| 출력 상한 | 최종 출력 50% 이하 (`pwm_max_pct`), 자동 회전 상한 55% (`turn_cap_limit`) |

HAT 12~15번 채널은 HAT M1·M2 모터 단자와 같은 채널이라 모터 단자에는 모터를 꽂지 않습니다. 값은 `v4/agv_v4.py`의 `V4`·`HW_DEFAULT` 기준이며, Pi의 `agv_v4_hw.json`에 저장된 값이 있으면 그 값이 우선합니다.

## 경로 (H자)

![작업 테이프 배치](docs/작업_테이프_배치.png)

- 세로선 2개(간격 20 cm): 오른쪽 위 끝 A, 아래 끝 OUT1 / 왼쪽 위 끝 B, 아래 끝 OUT2. A·B 정지선 ~ OUT 정지선 180 cm. (2026-12-10 A·B 좌우를 바꿨습니다. 바닥 테이프는 그대로이고 이름만 바뀌었습니다.)
- A·B 정지선에서 51 cm 아래에 두 선을 잇는 가로선. 가로선 십자가 대기 위치 XA·XB(북쪽을 봄)입니다.
- A·B 정지선에서 107 cm 높이에 S2~S1 가로 한 줄(세로선 바깥 각 45 cm, S1은 오른쪽·S2는 왼쪽). 두 세로선 사이 가운데만 약 5 cm 끊겨 있습니다.
- 모든 끝에 굵은 정지선. 포크가 앞이라 모든 도크에 앞으로 들어갑니다. 교차점 번호는 J1~J8입니다.
- A 교체: XA → A 들기 → OUT1 내리기 → S1 들기 → A 내리기 → XB 대기. B 교체는 대칭(XB → B → OUT2 → S2 → B → XA).
- 테이프는 센서 5개의 `11111`(표식)을 세고, 제자리 90°·180° 회전은 새 선을 센서로 확인합니다. 자이로는 쓰지 않습니다.

## 파일

| 파일 | 내용 |
|---|---|
| `v4/agv_v4.py` | **v4 주행 본체** (Pi에서 실행, 파이썬 기본 기능만 사용). 라인 따라가기·표식 세기·제자리 회전·포크·A/B 교체·구간 시험 카드, 화면 서버(127.0.0.1:8004), 주행 기록 자동 저장 |
| `v4/agv_v4.html` | v4 조종·상태 화면 (주행 설정, 하드웨어 확인, 작업 카드, 주행 요약) |
| `v4/agv-v4.service` | Pi 사용자 서비스 파일 (`~/.config/systemd/user/`) |
| [`v4/agv_v4_mqtt.py`](v4/README.md) | v4 본체에 MQTT 명령 수신을 붙여 실행하는 실행본. 수신 여부 조회와 이전 명령 차단을 SQLite에 저장 |
| `v4/test_agv_v4_mqtt.py` · `v4/requirements.txt` | MQTT 수신부 시험(가상 하드웨어) · Paho MQTT 버전 |
| `docs/작업_테이프_배치.png` | H자 v4 경로 그림 |
| `docs/진행기록.md` | 날짜별 작업 기록 |
| `dispatcher/` | **AGV 배차 프로그램** (C#, PC에서 실행). R1 교체 요청(`SWAP_REQUEST`·`SWAP_TEST`) → 대기열·예비 팔레트 확인 → R1 도크 사용 허가 → `agv/cmd` SWAP, ACK 재전송·시간 초과, 일시정지·재개. MES와 같은 DB 사용 |
| `agv_remote.py` · `agv_remote.html` · `run_agv.sh` · `AGV_START.bat` · `agv_start.ps1` | **옛 조향식 차용, v4 전환 뒤 삭제 예정.** 지금 PR 자동 검사(`ci-agv.yml`)가 `agv_remote.py`를 실행하므로 검사 대상이 v4로 바뀔 때까지 남겨 둡니다 |

설정·상태 파일(`agv_v4_hw.json`·`agv_v4_settings.json`·`agv_v4_state.json`)과 `logs/`는 Pi마다 다른 현장 값이라 저장소에 넣지 않습니다.

## 실행 방법

- **Pi (보통):** `~/agv-v4/`에 `agv_v4.py`·`agv_v4.html`을 두고 사용자 서비스 `agv-v4`로 실행합니다. 등록 방법은 [v4 README](v4/README.md#v4-본체-실행)를 봅니다. 서버는 Pi 안의 `127.0.0.1:8004`에서만 열립니다.
- **화면 보기 (노트북):** ssh 터널로 연결한 뒤 브라우저에서 `http://127.0.0.1:8004`를 엽니다.

  ```sh
  ssh -L 8004:127.0.0.1:8004 pi@<Pi 주소>
  ```

- **하드웨어 없이 화면만 시험:** `python3 agv/v4/agv_v4.py --sim --port 8004` (가상 PCA9685·GPIO)
- **MQTT 연동 실행:** [v4 README](v4/README.md) 참고.

## 배차 프로그램 (`dispatcher/`)

R1 「역할 분담 v2 연동 협의안」(2026-11-18) 3절: MES 웹을 다시 켜도 AGV 작업이 끊기지 않도록 배차를 MES 밖으로 뺐습니다.

- 실행: `dispatcher/run_dispatcher.bat` (MES와 같은 PC, 창을 켜 둠). 설정은 `dispatcher/dispatcher.json` — DB·브로커가 MES `appsettings.json`과 같아야 함
- 받는 것: `line/mes/cmd`의 `SWAP_REQUEST`·`SWAP_TEST`·`SWAP_STATUS?`, `line/agv/dock/reply`의 `DOCK_ACCESS_RESULT` (R1. 자동 교체와 조회는 `line/agv/cmd`·`line/req`도 받음), `agv/dispatch/cmd` (MES 웹·WPF: `DISPATCH`[시험 설정에서만]·`RETURN_PALLET`·`PAUSE`·`RESUME`·`STATUS?`), `agv/event`·`agv/state` (AGV)
- 만재 전 수동 교환은 `line/mes/cmd`의 `SWAP_TEST`를 사용합니다. R1 도크 허가가 필요하며, 기존 팔레트의 실제 적재량을 보존합니다. WPF에서 실제 장비까지의 연동 조건은 [수동 점검 R6 회신](../docs/협의/2026-11-24_수동점검/회신_R6.md)을 확인합니다.
- 보내는 것: `mes/line/reply` (R1에 `SWAP_ACK/PROGRESS/DONE/ERR`, `agv/line/reply`에도 같이), `agv/line/dock/request` (R1에 `DOCK_ACCESS_REQUEST`), `agv/cmd` (AGV), `agv/dispatch/reply`·`agv/dispatch/event` (MES·WPF), `agv/dispatch/state` (유지, 5초마다 · 꺼지면 `online:false`)
- 안전 (R7 PR #24 검토 2026-11-19): 일시정지 중에는 AGV에 명령을 보내지 않음(새 작업·재전송·도크 허가 요청). 다시 켰을 때나 브로커에 다시 붙었을 때 끝나지 않은 작업이 있으면 **일시정지로 시작** → 차량·팔레트를 확인하고 WPF에서 [재개]. 끊기기 직전 발행 대기열에 남은 SWAP도 재개 전에는 버리고, 재개 뒤 같은 번호로 다시 보냄
- 작업 중 재개 (R1 2026-11-20): 작업자가 도크 안/밖을 고르고, 차량 `agv/state`(`jobId`·30초 이내·`lastStep`)가 기록과 맞으면 R1에 재개 허가(`resume:true`) → 허가 뒤 `agv/cmd` `RESUME`. 빈 팔레트를 놓은 뒤 20초(`ExitTimeoutS`) 안에 이탈선 `DONE`이 없으면 R1에 `DELAYED`(`AGV_EXIT_TIMEOUT`)
- v4 교체 도중 정지는 차량과 두 팔레트의 실제 위치를 확인하고 MES에서 [수동 교체 완료 확인]으로 같은 작업을 정리합니다. [v4 현장 절차](v4/README.md#교체-도중-agv-일시정지)
- H-018 송신 불명확 복구는 배차 [재개]에서 같은 차량 명령 번호의 `SWAP_RECEIPT_QUERY`를 보냅니다. v4와 모의 AGV는 해당 명령의 미수신과 재실행 차단을 함께 확인한 경우에만 해제 근거를 반환합니다. v4 가상 하드웨어에서 수신부를 시험했으며 실제 Pi와 라인 시험이 남아 있습니다. [v4 실행과 확인 절차](v4/README.md)
- `dispatcher.json`: `DockPermitRequired`(R1 도크 허가, 기본 켬. 끄는 건 `TestMode`일 때만 통함) · `DockRetryS`(거절·무응답 뒤 같은 jobId·새 요청 ID로 다시 묻기, 5초 — R1 회신) · `TestMode`(MES 직접 교환 받기, 기본 끔) · `Compat.SwapOnMesTopic`(`mes/line/reply`로 답, R1이 쓰는 토픽이라 켜 둠)
- `agv/dispatch/*` 토픽 이름과 AGV `PAUSE`/`RESUME` 명령은 R6 제안 — 미정 / 담당 R1·R7 확인
- 시험: `mes/tests/WaferMes.Tests/AgvDispatcherTests.cs` (`mes/run_tests.bat`)

## 안전

- 모든 구동은 한 곳(`Hardware.drive()`)을 지나며 최종 출력 상한 50%를 적용합니다.
- 좌·우 바퀴 방향 확인(`ports_confirmed`) 전에는 작업·손 조종 주행을 막고, 바퀴 하나씩·한쪽씩 시험만 허용합니다.
- 시작 때 모터 채널 중복, HAT 모터 단자 채널 겹침, 포크 채널 충돌을 검사해 문제가 있으면 구동하지 않습니다.
- 화면 신호가 끊기면 정지합니다(작업 1.5초, 손 조종 0.35초). 작업 하나는 600초를 넘기면 정지합니다.
- 회전 실패, 선 놓침, 표식 누락·초과, 구간 거리·시간 상한을 넘으면 4모터를 멈추고 포크·다음 단계를 막습니다. 현장에서 자세·팔레트를 확인하고 화면 '실패 확인'을 누르기 전에는 새 작업을 받지 않습니다.
- 정지는 한 채널 쓰기가 실패해도 8채널 모두 끄기를 시도합니다. 센서 읽기가 멈추면 센서 오류로 정지합니다.
- 실제 구동은 사람이 옆에서 확인한 뒤에만 합니다. 프로그램이 끝나면 모터를 멈춘 뒤 종료합니다.
