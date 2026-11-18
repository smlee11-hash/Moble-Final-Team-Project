# inspection — 다이 검사 프로그램

> 상태: 기준 · 담당: R3 양승희 · 최종 수정: 2026-11-18

날짜별 작업과 시험은 [진행기록](docs/진행기록.md)을 참고합니다.

CAM1 영상에서 원판 번호와 D1~D4의 불량을 판정합니다. 가상 진입 신호와 로컬 MQTT에서 다중 프레임 검사 및 결과 발행을 확인했습니다. 실제 D7과 R1을 연결한 뒤 촬영 시점과 벨트 속도를 실측합니다.

## 설치 (한 번만, 팀 저장소 루트에서)
담당: **R3 양승희**. Python 3.11을 설치한 뒤 아래 명령을 실행합니다.
```powershell
py -3.11 -m venv inspection\.venv
inspection\.venv\Scripts\python.exe -m pip install -r inspection/requirements.txt
```
Python 실행기가 없으면 설치된 Python 3.11 실행 파일의 전체 경로로 첫 명령을 실행합니다.

배치 파일은 이 inspection 폴더 안에 있습니다. 더블클릭하면 자동으로 저장소 루트로 이동합니다.
**아래 직접 실행 명령의 기준 위치는 모두 팀 저장소 루트**이며 검사 전용 가상환경을 사용합니다.
주고받는 공통 메시지는 미정이며 [contracts](../contracts/README.md)에서 R1이 확정합니다.

## 실행
| 하고 싶은 것 | 방법 |
|---|---|
| 실물 없이 (합성 영상) | `run_inspection_sim.bat` 더블클릭 |
| **실물 스티커 시험 (권장)** | `run_camera_test.bat` 더블클릭 — 아래 '실물 카메라로 직접 시험하기' |
| 실제 카메라 | `run_inspection_camera.bat` 더블클릭 (설정의 `camera.index`). 다른 번호: 명령창에서 `run_inspection_camera.bat 1` |
| 촬영 사진 폴더 | `inspection\.venv\Scripts\python -m inspection --folder 사진폴더` (사진 한 장 = 판정 한 번) |
| 화면 없이 결과만 | 위 명령 뒤에 `--headless` (합성 영상은 `--fast --max-discs 28` 하면 빨리 끝남) |

그 밖의 옵션: `--config 파일`, `--speed 2`(합성 영상 빨리 감기), `--no-save`(저장 안 함).

## 실물 카메라로 직접 시험하기 — `run_camera_test.bat` (카메라 시험 프로그램)
한 창에서: 실시간 판정 · 정답표와 자동 비교·기록 · 화소 크기 재기 · 판정 기준 조정.
(라인처럼 '원판이 지나갈 때 한 번' 판정하는 것은 `run_inspection_camera.bat`, 시험 프로그램은 **멈춰 놓은 원판을 계속** 판정)

1. `run_camera_test.bat` 더블클릭 → 위 **입력**에서 `카메라 0번` 고르고 **[시작]**
   - 실물 없이 연습: 입력에서 `합성 원판 NN번 (연습)`, 찍어 둔 사진: `사진 파일…`
2. **처음 한 번 / 카메라 높이·줌을 바꿨을 때**: 오른쪽 **[화소 크기]** 탭 → 스티커를 화면 안에 놓고 **[지금 재기]** → **[설정에 저장]**
3. 원판을 카메라 아래에 놓으면 바로 판정
   - 영상 위: 스티커 테두리(노랑), 다이 칸(초록 정상 / 빨강 불량), 칸마다 `맞음` 또는 `틀림(정답 …)`
   - 오른쪽 위 큰 글: `04번 불량 · 정답과 같음`(초록) / `정답과 다름`(빨강). 틀린 다이 칸은 주황 + 검은 테두리
   - 같은 결과가 3장 이어지면 '안정' → **[정답 비교·기록]** 탭에 원판마다 한 번 자동 기록 (끄려면 '자동 기록' 해제, 손으로는 **Enter**)
4. 원판을 바꿔 가며 반복 → 탭 위에 `기록 N장 · 원판 전부 맞음 a/N · 다이 b/4N (%)`
5. 틀리면 **[판정 기준]** 탭에서 슬라이더를 움직여 보고 바로 결과 확인 → 좋으면 **[설정에 저장]** (검사 프로그램에도 적용)

| 증상 | 해볼 것 |
|---|---|
| `기준 마크를 못 찾음` | 스티커 전체가 보이는지, 초점, 반사(조명 각도), [화소 크기] 다시 재기 |
| 정상 다이가 '기타' 불량 | 차이 이미지(오른쪽 위)에 패드 가장자리만 얇게 파랑 = 인쇄 번짐 → **잡음 제거** 1~2 올리기 |
| 진짜 불량을 '정상' | **잡음 제거** 내리기 또는 **최소 불량 넓이** 내리기 |
| 흐리거나 반사로 여기저기 차이 | **잉크 차이 기준** 올리기 |

남는 것: `results/카메라시험_날짜.csv`(엑셀로 열림, 원판마다 판정·정답·설정값), `captures/카메라시험/날짜/`(원본·차이 사진), **S** 스크린샷 → `screenshots/`.
설정을 바꾼 뒤에는 `inspection\.venv\Scripts\python -m pytest inspection/tests`이 그대로 통과하는지 확인 (합성·인쇄 정답을 망가뜨리지 않았는지).

### R3 센서 신호·다중 프레임 시험

카메라 시험 화면의 **[원판 들어옴 (T)]** 는 IR 센서/PLC의 원판 진입 신호를 흉내 낸다.

1. 카메라를 시작하고 원판을 CAM1 아래에 둔다.
2. **T를 한 번만** 누른다. 새 `inspectionId`와 `passSeq`가 만들어진다.
3. 프로그램은 7프레임을 받되, 기준 마크 정렬·다이 패턴·번호 코드 품질이 낮은 프레임은 빼고 좋은 최대 5장만 최종 투표에 쓴다.
4. 3장 이상 합의하면 `INSPECTED` 또는 `INSPECT_FAIL` JSON 한 건을 만든다. 같은 번호를 재투입해도 검사 ID와 통과 순번은 새 값이다.

결과 폴더에는 두 파일이 생긴다.

- `results/r3_pass_events_YYYYMMDD.jsonl`: R1 MQTT로 보낼 최종 이벤트 한 건씩
- `results/r3_pass_audit_YYYYMMDD.jsonl`: 받은 프레임 수, 선별한 프레임, 프레임별 품질 점수와 최종 근거

### 실제 라인의 D7 연동

암실 입구 IR(D7) → UNO → R1의 USB 시리얼 수신 → MQTT `DISC_ENTERED` → R3 검사.
R1은 D7의 실제 미감지→감지 전환만 MQTT로 전달한다. UNO 시험용 문구는 부팅 상태와 실제 진입을 같은 문자열로 출력하므로, R2·R1 사이에서 상태 보고와 진입 이벤트를 구분할 형식을 정한다. 공급기 출구 IR과 `FEED`의 `DONE`은 공급 확인에 사용한다.

R1에서 보낼 JSON 예시. 통과마다 고유한 `triggerId`를 만들고, 같은 신호를 재전송할 때는 같은 ID를 사용한다. MQTT QoS 1, retain=false를 사용한다. R3는 구독 시 전달된 retain 메시지를 무시하고 최근 처리한 100개 ID의 중복을 제거한다.

```json
{"type":"DISC_ENTERED","triggerId":"r1-run01-057","source":"r2"}
```

카메라 시험 화면을 닫고 팀 프로젝트 루트의 PowerShell에서 실행한다. 브로커 주소는 팀 설정값을 사용한다. D7 진입 토픽은 미정이며 R1 확인 후 입력한다.

```powershell
inspection\.venv\Scripts\python.exe -m pip install paho-mqtt==2.1.0
inspection\.venv\Scripts\python.exe -m inspection.r3.mqtt_service --camera 0 --mqtt-host "브로커주소" --entry-topic "R1과합의한진입토픽"
```

D7 감지에서 원판 전체가 화면에 들어오는 위치까지의 이동 거리와 벨트 속도를 재고, `--sensor-distance-mm`과 `--belt-speed-mm-s`에 입력한다. 옵션을 생략하면 `r3.sensor_to_camera_mm`과 `r3.belt_speed_mm_s`를 사용한다. R3는 `거리 ÷ 속도` 뒤에 원판 한 장이 화면에 들어온 프레임을 모은다. 기본 촬영 제한 시간은 대기 시간 종료 후 2초이며 `r3.capture_timeout_s`로 조정할 수 있다. 영상 중단은 `CAM1_STALE`, 프레임 수집 시간 초과는 `CAPTURE_TIMEOUT`을 사유로 담은 `INSPECT_FAIL` 이벤트를 남긴다.

`line/r3/cmd`의 `STATE?`에는 `line/r3/reply`로 응답한다. `ready`는 CAM1 프레임 최신성, `zoneEmpty`는 진행 중인 검사 건이 없는 상태다. 최종 결과는 `line/r3/event`로 발행하고 JSONL에도 저장한다. R1은 QoS 1 재전달을 고려해 `inspectionId`로 중복을 제거한다.

명령창 도구(같은 일): `run_measure_scale.bat`(화소 크기만 재서 저장).

### 화면
- 왼쪽: 실시간 영상. **노란 띠** = 판정 위치(가운데 −3 ~ +10 mm). 회색 원 = 추적 중인 원판, 띠에 들어오면 한 번만 판정 → 원 색이 초록(정상)/빨강(불량)/주황(판정 불가), 다이 칸 색과 이름(D1 끊김 …), 하늘색 점 = 찾은 기준 마크
- 오른쪽: 최근 판정(원판 번호, D1~D4, 각도·처리 시간), 펴진 스티커와 차이 이미지(빨강 = 잉크 빠짐, 파랑 = 잉크 추가), 누적 통계(수율·종류별·위치별), 경보, 최근 결과 목록
- 아래: 입력, fps, 처리 시간, 카메라 상태, 저장 파일

| 단축키 | 동작 |
|---|---|
| Space | 일시정지 / 재개 |
| N 또는 → | 한 장 넘기기 (일시정지 상태에서 한 프레임씩) |
| S | 스크린샷 (`screenshots/`에 화면 + 원본 영상) |
| R | 다시 판정 (멈춰 있는 원판을 한 번 더 검사) |
| Ctrl+Q | 끝내기 |

### 저장되는 것
- `results/YYYY-MM-DD.jsonl`: 이벤트 한 줄씩 — `INSPECTED`, `INSPECT_FAIL`(UNKNOWN), `SPC_ALARM`(같은 다이 위치 불량 3장 연속, ▲ 경고), `CAM1_STALE`(카메라1 영상 0.5초 이상 없음, ■), `CAM1_RECOVERED`
- `captures/YYYY-MM-DD/시각_순번_번호_결과.png`: 판정 순간 원판 주변 원본 영상, NG·UNKNOWN은 `_debug.png`(펴진 스티커 + 차이)도
- 설정 `output.save_images`: all / ng / none

### 라인 동작 규칙 (신호표 v0.3 4-3절)
- 원판 중심이 판정 위치에 들어오면 판정. 기준 마크를 못 찾으면 다음 프레임에서 다시 (최대 5프레임) → 그래도 못 찾거나 위치를 지나가면 `INSPECT_FAIL`, 결과 UNKNOWN
- 한 번 판정한 원판은 화면을 떠날 때까지 다시 판정하지 않음 (멈춰 있어도 한 번). 다시 하려면 R
- 판정 위치를 이미 지난 곳에서 처음 보인 원판(손으로 올려놓음 등)은 판정하지 않음
- 원판 번호를 못 읽으면 `disc_no: null` + 경고 (대기열 순서 맞추기는 PC 상태 기계 몫)

## 확인하기
| 하고 싶은 것 | 명령 (팀 저장소 루트에서) | 시간 |
|---|---|---|
| 자동 시험 전체 | `inspection\.venv\Scripts\python -m pytest inspection/tests` | 약 1분 |
| 조건별 정확도 표 (35조건 × 28장) | `inspection\.venv\Scripts\python -m inspection.tools.accuracy_report` | 약 2분 |

정확도 표는 `results/accuracy/<날짜_시각>/report.md`, 틀린 경우 이미지 `fail_*.png`도 같은 폴더.

## 구조
| 폴더 | 내용 |
|---|---|
| `sources/` | 영상 입력 `FrameSource`: `sim.py`(합성 벨트 영상) / `camera.py`(USB 카메라, 최신 프레임만) / `folder.py`(사진) — **가상↔실물은 여기만 바뀜** |
| `core/` | 판정(모든 입력 공통): `fiducials` 기준 마크 → `align` 펴기 → `disc_id` 번호 → `judge` 다이 → `pipeline` 묶음, `tracker` 원판 추적·한 번만 판정 |
| `line.py` | 입력 → 추적 → 판정 → 저장·통계·경보 (화면과 `--headless`가 같이 씀) |
| `output/` | `events` JSON 이벤트, `writer` 저장, `stats` 통계·SPC |
| `ui/` | PySide6 화면 (`app.py`), 판정 스레드 (`worker.py`) |
| `sim/` | 정답표 읽기(wafer_v02.py를 실행하지 않고 분석), 스티커·화면 합성, 인쇄 PNG 잘라내기 |

판정 방법: 정상 기준 다이에 같은 흐림·번짐을 입혀 위치 맞춤 → 잉크 차이 덩어리 ≥ 0.12 mm² = 불량.
잉크 빠짐 + 패드 = 패드누락 / 잉크 빠짐 + 배선 = 끊김 / 잉크 추가 + 배선 2개에 닿음 = 브리지 / 그 밖 = 기타.

## 설정
`inspection/config/inspection.example.yaml` → 바꿀 때는 복사해서 `inspection/config/inspection.yaml`로 (git에 안 올라감).
**TODO(실물, A-4):** `camera.mm_per_px`(계획값 0.047), `camera.index`, `camera.exposure`·`gain`.

## 자주 나는 오류
| 메시지 | 원인 · 해결 |
|---|---|
| `카메라 N번을 열 수 없습니다` | USB 연결, 카메라 번호, 다른 프로그램(카메라 앱 등)이 쓰는 중인지 확인 |
| `카메라 N번이 열렸지만 영상이 들어오지 않습니다` | 설정의 width/height/fps를 낮추거나 `backend: msmf` |
| 화면 위 `■ 카메라1 영상 없음` | 영상이 0.5초 넘게 안 옴 — USB 선·허브 확인. 복구되면 자동으로 사라짐 |
| 판정 불가가 많음 (`기준 마크를 … 찾지 못함`) | 노출이 너무 김(번짐 1 mm 이상) / `mm_per_px`가 실제와 35 % 넘게 다름 / 스티커가 판정 위치에서 화면 밖 |
| `.venv not found` (bat 창) | 위 설치 순서를 먼저 실행. bat 파일 안 글자는 cmd가 한글을 깨뜨려서 영어로 둠 |
| `ModuleNotFoundError` | `inspection\.venv\Scripts\python`이 아닌 다른 파이썬으로 실행함 |
