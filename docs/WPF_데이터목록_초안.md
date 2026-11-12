# WPF 운전 화면에 필요한 데이터 목록 — 초안 v0.1

> 2026-11-11 · R7 이성민(WPF) → **R1 우지훈(`Contracts`·MQTT 토픽 확정)**, **R6 조민경(MES REST)**, R3·R4·R5(카메라 영상)
> 화면 설계 6개를 기준으로 "WPF가 받아야 할 것 / 보내야 할 것"을 뽑은 것. **이름·형식은 제안**이며 R1이 `Contracts`로 확정하면 그쪽을 따른다.
> 명령 규칙은 신호표 v0.3과 같음: 번호 → `ACK` → `DONE`/`ERR`, 같은 번호 재실행 안 함.

## 1. 받을 것 — MQTT 구독 (라인 컨트롤러가 발행)

| 토픽(제안) | 유지(retained) | 쓰는 화면 | 필드 |
|---|---|---|---|
| `line/state` | O | 공통 위쪽 띠 | `mode`(AUTO/MANUAL), `run`(RUNNING/PAUSED/DRAINING/STOPPED/HOLD), `recipe`, `recipeVersion`, `lot`, `uptimeSec`, `holdReason?` |
| `line/equip/{설비}` | O | ① 라인 상태도, ④, ⑤ | 설비 = feeder, mainbelt, gate, station, robot, auxbelt, plotter, agv, cam1, cam2, cam3. `state`(RUN/IDLE/DOWN/MAINT), `sub`(예: "적재 중", "마킹 중"), `disc?`, `detail?`(예: 벨트 속도, 매거진 잔량, 게이트 열림/닫힘) |
| `line/discs` | O | ① 상태도 원판 위치 | 지금 라인에 있는 원판 목록 `[{disc, location(magazine/mainbelt/gate/station/robot/auxbelt/plotter), posMm?, result?}]` |
| `line/event` | X | ①이벤트 기록, ②, 최근 검사 | 공통 `{id, ts, type, disc?}` + 종류별 필드 ↓ |
| `line/alarm` | O(활성 목록) | 공통 알람 띠, ③ | `[{alarmId, code, level(ALARM/WARN), ts, title, detail, disc?, fix?}]` — 해제되면 목록에서 빠짐 |
| `line/counters` | O | ① 지표 | `input, ok, ng, unknown, yieldPct, throughputPerMin, oeePct, availPct, perfPct, qualPct` (MES 계산이면 `mes/kpi`) |
| `line/pallets` | O | ① 상태도, ② | `[{dock(A/B), palletId, slots:[{slot, disc?}], state(LOADING/FULL/SWAPPING)}]`, `spare`, `bin`(수거함 개수/최대) |
| `line/link` | O | 공통 연결 표시, ⑥ | `[{device, owner(R1~R6), address, connected, latencyMs, lastSeen}]` |
| `line/cmd/ack` | X | 모든 버튼 | `{cmdId, status(ACK/DONE/ERR), reason?}` |

### `line/event` 종류 (화면이 쓰는 것만)
| type | 필드 | 화면 표시 |
|---|---|---|
| `DISC_FED` | disc? | "공급 · #10 투입" |
| `INSPECTED` | disc, result(OK/NG/UNKNOWN), `dies[{name(D1~D4), state(정상/끊김/브리지/패드누락/기타), xMm?, yMm?}]`, angleDeg, procMs, imagePath? | 최근 검사 카드, 웨이퍼 맵 |
| `INSPECT_FAIL` | disc?, reason | 판정 불가 |
| `PICKED` / `PLACED` | disc, to(pallet A-3 / auxbelt), wristDeg? | 이벤트 기록, 팔레트 맵 |
| `MARK_START` / `MARK_DONE` | disc, dies, offsetMm?, checkOk? | 마킹 상태 |
| `BINNED` | disc | 수거 |
| `HOLD` / `RESUME` | reason(예: D2 3연속) | 자동 보류 |
| `AGV_SWAP` | dock, state | 반출 |

## 2. 보낼 것 — MQTT `line/cmd` (라인 컨트롤러가 받음)

공통 `{cmdId, ts, user, cmd, args?}`

| cmd | args | 화면 |
|---|---|---|
| `RUN` / `PAUSE` / `DRAIN` | – | ① 운전 조작 |
| `ALARM_ACK` | alarmId | ③ [확인] (원인이 남아 있으면 ERR + 이유) |
| `DISC_REMOVED` | disc | ② "원판 뺌" |
| `MAG_REFILLED` / `BIN_EMPTIED` / `PALLET_RETURNED` | – | ① 작업자 신호 |
| `SET_MODE` | AUTO/MANUAL | ④ (자동 → 수동은 일시정지 상태에서만) |
| `MANUAL` | `device`, `action`, `value?` | ④ 수동 점검 — feeder(push/retract/feed), mainbelt(run/stop/speed), gate(open/close), auxbelt(toMark/toBin), robot(home/gripper/movePose), plotter(home/park/pen/testDot), agv(swapA/swapB), cam1(snapTest) |
| `RECIPE_SELECT` | name, version | ⑥ (다음 로트부터) |

## 3. MES REST (R6, 지난 기록 조회)

| 요청(제안) | 화면 |
|---|---|
| `GET /discs?lot=&result=&from=` | ② 원판 목록 |
| `GET /discs/{no}` → 이력 단계·사진 경로 | ② 원판 상세 |
| `GET /alarms?from=` | ③ 알람 이력 |
| `GET /kpi?range=lot|today|all` | ⑤ OEE·불량 종류·다이 위치별·5분 수율·설비 상태 시간·보류 이력 |
| `GET /recipes`, `GET /recipes/{name}/{ver}`, `POST /recipes` | ⑥ 레시피 |
| `GET /export.xlsx?...` | ②③ 엑셀 |

## 4. 카메라 영상 (R3·R4·R5와 합의 필요)
- 제안: 각 Python 서비스가 MJPEG 주소 제공 `http://<PC>:<포트>/stream/cam1` (+ 판정 순간 사진은 파일 경로 또는 `/snapshot/{disc}`)
- WPF는 보고 있는 카메라 하나만 받음(대역폭)

## 5. R1·R6에게 물어볼 것
1. 토픽 이름·필드 이름 확정, 유지(retained) 여부
2. KPI(OEE·수율)를 라인 컨트롤러가 낼지 MES가 낼지
3. 원판 위치(`line/discs`)를 라인 컨트롤러가 계속 발행할 수 있는지
4. 수동 명령 목록이 신호표의 장치 명령과 1:1로 맞는지
5. 사진 저장 위치(현장 PC 폴더 / MES 서버)
