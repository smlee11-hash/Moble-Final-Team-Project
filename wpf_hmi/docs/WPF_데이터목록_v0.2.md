# WPF 운전 화면에 필요한 데이터 목록 — v0.2

> 상태: 기준 · 담당: R7 이성민 · 최종 수정: 2026-11-26

> 2026-11-12 · R7 이성민(WPF) → **R1 우지훈(`Contracts`·MQTT 토픽)**, **R6 조민경(MES REST)**, R3·R4·R5(카메라·검사 위치)
> v0.1 초안(11-11)을 WPF 화면 6개를 가짜 라인으로 실제 만들어 보면서 고친 것. **이름·형식은 여전히 제안**이며 R1 `Contracts`가 나오면 그쪽이 기준이다.
> 명령 규칙은 신호표 v0.3과 같다: 번호 → `ACK` → `DONE`/`ERR`, 같은 번호는 다시 실행하지 않고 이전 결과만 보냄.
> WPF 코드의 임시 모델: `src/WpfHmi.Core/Models/LineModels.cs` (이 문서와 같은 내용).

## 0. v0.1에서 바뀐 것 (요약)

| # | 바뀐 것 | 이유 |
|---|---|---|
| 1 | `line/state.run` 값을 **상태기계 v0.1의 7개**로: BOOTING·RUNNING·PAUSED·DRAINING·IDLE·ALARM·ESTOP | v0.1의 STOPPED·HOLD와 상태기계가 달랐음 |
| 2 | `mode`(AUTO/MANUAL)는 운전 상태와 **별개 축** | 상태기계에 수동 모드가 없음 |
| 3 | `line/equip.state`에 **WARN** 추가 (RUN·IDLE·WARN·DOWN) | 흐름 띠 칸을 경고 노랑으로 칠하려면 필요 |
| 4 | `line/discs.pos`는 **구간 안 진행률 0~1** | mm 대신 비율이면 화면 좌표로 바로 바꿀 수 있음 |
| 5 | `line/event`에 **alarmId·user·level** 추가 | 알람 이력의 확인·해제 시각과 처리자를 맞추려면 필요 |
| 6 | `line/link` 필드 확정 제안 | ⑥ 설비 연결 표 |
| 7 | MANUAL 동작 목록·SET_MODE 조건·RECIPE_SELECT 적용 시점 정리 | ④·⑥ 화면을 만들며 정함 |
| 8 | MES REST에 **레시피 항목 정의**와 **KPI 필드** 추가 | ⑤·⑥ 화면 |

---

## 1. 받을 것 — MQTT (라인 컨트롤러가 발행)

| 토픽(제안) | 유지 | 쓰는 화면 | 필드 |
|---|---|---|---|
| `line/state` | O | 위쪽 띠, ①④⑥ | `run`(7개, 위 0절), `mode`(AUTO/MANUAL), `recipe`, `recipeVersion`, `lot`, `uptimeSec` |
| `line/equip/{설비}` | O | 공정 흐름 띠, ①④⑤ | `state`(RUN/IDLE/WARN/DOWN), `sub`(화면에 그대로 쓰는 **한국어 한 줄**, 예: "적재 #08→A-3", "■ 가득 16/16") |
| `line/discs` | O | ① 원판 위치 | `[{disc, location, pos, result?}]` — location: MAIN_BELT·GATE·IN_FLIGHT·STATION·ROBOT·AUX_BELT, pos: 0~1 |
| `line/event` | X | ①②③⑤ | 공통 `{id, ts, type, disc?, level?, alarmId?, user?, to?, detail?}` + 검사 이벤트면 `inspection` (아래 1-2) |
| `line/alarm` | O | 알람 요약·탭 배지·③ | 활성 목록 `[{alarmId, code, level(ALARM/WARN), ts, title, detail, disc?, fix?}]` — 해제되면 빠짐 |
| `line/counters` | O | ① 지표 8 | `input, ok, ng, unknown, yieldPct, throughputPerMin, oeePct, availPct, perfPct, qualPct` |
| `line/pallets` | O | ① 상태도, ④ | `[{dock, slots:[disc?], state(LOADING/FULL/SWAPPING)}]`, `spare`, `bin`, `binMax` |
| `line/link` | O | ⑥ 설비 연결 | `[{device, owner(R1~R6), address, connected, latencyMs?, lastSeen?}]` |
| `line/cmd/ack` | X | 모든 버튼 | `{cmdId, status(ACK/DONE/ERR), reason?}` — reason은 **작업자에게 그대로 보여 줄 한국어** |

### 1-1. 설비 이름 (`line/equip/{설비}`)
- 공정 흐름 띠 9칸: `feeder` 공급 · `cam1` CAM1 검사 · `gate` 게이트 · `station` 받침 · `robot` 로봇 · `pallets` OK·팔레트 · `marking` NG·마킹 · `bin` 수거함 · `agv` AGV
- ④ 수동 점검이 더 보는 것: `mainbelt` · `auxbelt` · `plotter` · `cam2` · `cam3`
- `sub`는 칸 폭이 좁아(약 9글자) **짧게** 부탁. 경고·알람이면 앞에 ▲/■ (색만으로 구분하지 않기)

### 1-2. `line/event` 종류 (화면이 쓰는 것)
| type | 필드 | 화면 |
|---|---|---|
| `READY` | – | "시작 준비 완료" |
| `RUN_STATE` | detail(새 상태) | 이벤트 기록 |
| `DISC_FED` | disc | 공급 |
| `INSPECTED` / `INSPECT_FAIL` | disc, inspection = `{result(OK/NG/UNKNOWN), dies[{name D1~D4, state, xMm?, yMm?}], angleDeg, procMs, failReason?}` | 최근 검사, 웨이퍼 맵(불량 위치 점), ② 이력, ⑤ 통계 |
| `PLACED` | disc, to("팔레트 A-3" / "보조 벨트"), detail(손목 각도) | 이벤트 기록, ② 이력 |
| `MARK_START` / `MARK_DONE` | disc, detail | ② 이력 |
| `BINNED` | disc, detail("8/16") | ② 이력 |
| `PALLET_FULL` / `AGV_SWAP` | to(도크 이름), detail | ② "반출", 이벤트 기록 |
| `ALARM` / `ALARM_CLEARED` | **alarmId**, level, disc?, detail, **user**(해제한 사람, 자동이면 "자동 …") | ③ 알람 이력의 확인·해제·처리자 |
| `DISC_REMOVED` | disc, **user** | ② 이력 "제거" |
| `OPERATOR` | detail, user? | 작업자 신호·수동 동작 기록 |
| `DRAIN_DONE` | – | "비우기 완료" |

- 불량 위치 `xMm·yMm` 기준(지금 화면의 가정): **스티커 25 mm 중심, x 오른쪽 +, y 위쪽 +, 단위 mm**. 다이는 스티커 v0.2 실물 치수(한 변 8.5 mm, 간격 2 mm, 중심 ±5.25 mm)로 그림 → **R3 확인 필요**

### 1-3. 알람·경고 코드 (화면 문구는 WPF `AlarmCatalog`가 가짐)
- ■ 알람: `FEED_JAM` `EXIT_STUCK` `CAM1_STALE` `GATE_PASS` `STATION_ARRIVE_FAIL` `PICK_FAIL` `PLOTTER_FAULT` `MARK_CAL` `BIN_FULL` `COMM_LOST` + **카메라2가 원판 못 찾음(이름 없음)**
- ▲ 경고: `ID_MISMATCH` `DISC_LOST` `CAM3_STALE` `SPC_ALARM` `MAG_EMPTY` `NO_SPARE` + **이름 없는 것**: 받침 도착 지연, 집기 1회 실패, 마킹 기준 마크 실패, 점 한 장 다이 밖, 노치 ±10° 초과
- WPF 임시 이름: `STATION_DELAY` `PICK_RETRY` `MARK_MEASURE_RETRY` `MARK_OUTSIDE` `NOTCH_ERROR` `CAM2_NOT_FOUND` → **R1이 정해 주면 바꿈**
- 원판을 손으로 빼야 하는 알람(`GATE_PASS`·`STATION_ARRIVE_FAIL`·`PICK_FAIL`)은 `disc` 필수 (③ 카드의 [원판 뺌] 버튼)
- **같은 경고 반복**: WPF는 ▲ 경고를 같은 `code`끼리 카드 하나로 묶어 "×횟수"로 보여 주고, [확인]하면 묶인 `alarmId`마다 `ALARM_ACK`를 보냄 (■ 알람은 묶지 않음). 30분 오래 돌리기에서 경고 96건이 쌓인 것을 보고 정함. R1이 활성 목록에서 미리 묶어 `count`를 보내 줘도 됨 → 5절 9번

## 2. 보낼 것 — MQTT `line/cmd`

공통 `{cmdId, ts, user, cmd, args?}` — cmdId는 WPF가 `W{시작시각}-{순번}`으로 붙임 (껐다 켜도 겹치지 않게)

| cmd | args | 화면 | WPF가 미리 막는 조건 (최종 허가는 R1) |
|---|---|---|---|
| `RUN` | – | ① | 일시정지·비우기·정지 가능일 때, 수동 모드 아님 |
| `PAUSE` | – | ① | 운전 중 |
| `DRAIN` | – | ① (확인 창) | 운전 중 |
| `ALARM_ACK` | alarmId | ③ [확인] | – (원인이 남았으면 R1이 ERR + 이유) |
| `DISC_REMOVED` | disc | ② ③ (확인 창) | 라인에 있는 원판 |
| `MAG_REFILLED` / `BIN_EMPTIED` / `PALLET_RETURNED` | – | ① 작업자 신호, ③ 조치 버튼 | 비상정지 아님 |
| `SET_MODE` | mode(AUTO/MANUAL) | ④ (수동은 확인 창) | 수동은 일시정지·정지 가능일 때만 |
| `MANUAL` | device, action, value? | ④ | 수동 모드일 때만 |
| `RECIPE_SELECT` | name, version | ⑥ (확인 창) | 지금 쓰는 레시피가 아님 |

### 2-1. MANUAL 동작 (WPF `ManualActions`) — **신호표 장치 명령과 1:1인지 R1 확인 필요**
| device | action (value) |
|---|---|
| feeder | push · retract · feed |
| mainbelt | run · stop · speed(mm/s) — 허용 범위 10~60 mm/s 정수 ([결정사항](../../docs/결정사항.md) 11-25) |
| gate | open · close |
| auxbelt | toMark · toBin |
| robot | home · gripper(열기/닫기 토글) · movePose(자세 이름) — 자세 목록 **R4** (지금은 dev/robot_teach poses.yaml 이름) |
| plotter | home · park · pen(올림/내림 토글) · testDot |
| agv | swapA · swapB |
| cam1 | snapTest |

- `RECIPE_SELECT`: 레시피는 로트 시작 때 고정 → 운전 중이면 **다음 로트부터** 적용(가짜 라인은 정지 가능이 될 때 적용)

## 3. MES REST (R6, 지난 기록)

| 요청(제안) | 화면 | 돌려줄 것 |
|---|---|---|
| `GET /discs?lot=&onlyNg=&no=` | ② 목록 | `[{no, fedAt, result?, defectText, location, onLine, lot, recipe}]` 최근이 위 |
| `GET /discs/{no}` | ② 상세 | 위 + `inspection` + `steps[{ts?, stage(투입/검사/로봇/마킹/수거/반출/제거), text}]` (안 일어난 단계는 ts 없음) |
| `GET /alarms?from=` | ③ 이력 | `[{alarmId, code, level, raisedAt, title, detail, ackAt?, clearedAt?, handler, memo}]` |
| `GET /recipes/fields` | ⑥ 칸 구성 | `[{key, group, owner, label, unit, kind(number/choice), choices?}]` |
| `GET /recipes` | ⑥ 목록 | `[{name, version, createdAt, author, note, values{key:값}}]` |
| `POST /recipes` | ⑥ 새 버전 저장 | 받은 값으로 **다음 버전** 만들어 돌려줌 (기존 버전은 안 고침) |
| `GET /kpi?range=lot|today|all` | ⑤ 통계 | 아래 3-1 |
| `GET /export.xlsx?...` | ②③ 엑셀 | (버튼만 있음, 꺼 둠) |

### 3-1. `GET /kpi` 돌려줄 것
`{inspected, ok, ng, unknown, oeePct, availPct, perfPct, qualPct, defects[{kind, count}] (많은 순), defectsByDie{D1..D4}, yield5min[{start, inspected, ok, yieldPct}], equipTimes[{key, name, runSec, idleSec, downSec}] (최근 15분), spc[{at, text, durationSec?}]}`

- WPF 레시피 칸·값은 지금 `fake_recipes.json`(화면설계 예시 값)으로 그림 — 실제 항목·값은 각 담당과 R6이 정함

## 4. 카메라 영상 (R3·R4·R5)
- 제안 그대로: 각 서비스가 MJPEG 주소 `http://<PC>:<포트>/stream/cam1`, 판정 순간 사진은 `/snapshot/{disc}` 또는 파일 경로
- 화면 자리는 16:9로 잡아 둠 → **실제 비율 알려 주기**

## 5. 물어볼 것 (R1·R6)
1. 토픽·필드 이름, 유지(retained) 여부 — 위 표 그대로 써도 되는지
2. `run` 7개 값·`mode` 별도 축·`equip.state`에 WARN 넣는 것 괜찮은지
3. 이름 없는 경고·알람 코드 6개 이름 (1-3절)
4. MANUAL 목록이 신호표 장치 명령과 1:1인지, 벨트 속도 범위(R2)·자세 목록(R4) 주는 방법
5. **KPI(OEE·수율) 계산을 라인 컨트롤러가 할지 MES가 할지** (지금 화면은 `line/counters` 값과 `GET /kpi` 둘 다 받을 수 있게 함)
6. SPC(같은 위치 불량 3연속): 신호표는 ▲ 경고·운전 계속, MES 설명은 "공급 자동 보류" — **어느 쪽인지**
7. `RESUME`(비상정지 해제)을 WPF 버튼으로 둘지, "다시 연결" 명령을 둘지
8. 사진 저장 위치(현장 PC / MES 서버)와 불량 위치 좌표 기준(R3)
9. 경고(▲)도 `ALARM_ACK`가 필요한지 (신호표는 "기록하고 계속 운전"). 필요하면 같은 경고를 묶어 보낼지(`count`, `firstTs`), WPF가 묶을지
