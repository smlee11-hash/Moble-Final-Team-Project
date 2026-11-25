# MES 통신 계약 v0.1 (MQTT)

> 2팀 최종 프로젝트 · 2026-11-12 (최종 수정 2026-11-22) · 작성: R6 조민경 · 상태: **[제안]** — R1(라인 컨트롤러)·R3·R4·R5·R7과 맞춘 뒤 확정 · 구현: C# (`src/WaferMes/Contracts.cs`)
> 기준: 시스템구조 제안 v0.2 3-1절(토픽 초안), 신호표 v0.3(이벤트 이름), 상태기계 v0.1(도크·설비 상태)
> 모든 메시지는 **JSON 한 줄, UTF-8**. `ts`(ISO 8601, 밀리초)는 되도록 넣어 주세요 → 재전송 중복을 MES가 걸러 냅니다.

## 1. 토픽 한눈에

| 토픽 | 보내는 쪽 → 받는 쪽 | 유지(retain) | 내용 |
|---|---|---|---|
| `line/{설비}/event` | 라인 컨트롤러 → MES·WPF | | 신호표 이벤트 (`name` = 신호 이름) |
| `line/{설비}/state` | 라인 컨트롤러 → MES·WPF | ✓ | 설비 상태 `RUN/IDLE/ALARM/PM/ESTOP/OFF` |
| `line/state` | 라인 컨트롤러 → MES·WPF | ✓ | `run`은 현재 운전 상태. MES는 전환 시각과 OEE 집계에 사용 |
| `line/link` | 라인 컨트롤러 → MES·WPF | ✓ | 연결 상태 배열. MES는 `owner:"R1"`의 `connected:false`(R1 종료 Last Will)를 받으면 가동 구간을 닫고 `COMM_LOST`로 기록 (R6-13) |
| `line/alarm` | 라인 컨트롤러 → MES·WPF | ✓ | R1 활성 알람 목록. 알람이 없으면 `[]` |
| `line/cmd` | MES·WPF → 라인 컨트롤러 | | 큰 명령 (공급 보류·재개, 알람 확인 요청) |
| `line/cmd/ack` | 라인 컨트롤러 → MES | | 위 명령의 응답 |
| `agv/cmd` | 배차 프로그램 → AGV | | 팔레트 교환 `SWAP` (2026-11-18부터 MES 대신 배차 프로그램이 보냄) |
| `agv/event` | AGV → 배차 프로그램 | | 단계 보고 `ACK → … → DONE / ERR` |
| `agv/state` | AGV → 배차 프로그램·MES·WPF | ✓ | 위치·배터리 |
| `agv/dispatch/cmd` | MES 웹·WPF → 배차 프로그램 | | `DISPATCH`·`RETURN_PALLET`·`PAUSE`·`RESUME`·`STATUS?` (미정 / 담당 R6·R7 확인) |
| `agv/dispatch/reply` | 배차 프로그램 → 요청한 쪽 | | `{"cmdId","ok","msg"}` (미정 / 담당 R6·R7 확인) |
| `agv/dispatch/event` | 배차 프로그램 → MES | | 작업 진행·반출·알람 알림 → MES가 화면·원판 상태 갱신 |
| `agv/dispatch/state` | 배차 프로그램 → 모두 | ✓ | `online`·`agv_state`·`paused`·`pause_reason`·대기 수, 5초마다 · Last Will `online:false` |
| `line/mes/cmd` | R1 → 배차 프로그램·MES | | 배차 프로그램은 `SWAP_REQUEST`·`SWAP_STATUS?` 및 [수동 교환 `SWAP_TEST`](../../docs/협의/2026-11-24_수동점검/회신_R6.md), MES는 `STATE?` 처리 |
| `mes/line/reply` | 배차 프로그램 → R1 | | `SWAP_ACK`·`SWAP_PROGRESS`·`SWAP_DONE`·`SWAP_ERR` (`agv/line/reply`에도 같이) |
| `mes/line/reply` | MES → R1 | | `STATE`에 같은 `cmdId`, `mesOnline`, `dbWritable`, `agvState`, 가용 예비 팔레트 수 `spare` |
| `agv/line/dock/request` | 배차 프로그램 → R1 | | `DOCK_ACCESS_REQUEST` 도크 사용 허가 요청 |
| `line/agv/dock/reply` | R1 → 배차 프로그램 | | `DOCK_ACCESS_RESULT` (`granted`, 거절 시 `reason`) |
| `line/mes/lot/activate` | R1 → MES | | `ACTIVATE_LOT` 로트 활성화 요청 (R1 회신안 2026-11-18. 옮기는 동안 `line/mes/cmd`의 `LOT_ACTIVATE`도 받음) |
| `mes/line/lot/activate/result` | MES → R1 | | `status` `DONE` / `ERR` |
| `mes/disc/{번호}` | MES → WPF | ✓ | 원판 하나의 최신 이력 |
| `mes/kpi` | MES → WPF | ✓ | 수율·UPH·OEE·파레토 등 |
| `mes/lot` | MES → WPF·라인 | ✓ | 현재 로트 + **고정된 레시피** + 대기 로트 `next_lot` (없으면 `null`. 예전 이름 `next`도 당분간 같이) |
| `mes/alarms/active` | MES → WPF | ✓ | 진행 중 알람 목록 |
| `mes/pallets` | MES → WPF·라인 | ✓ | 도크·팔레트·칸 맵, AGV 배차 |
| `mes/status` | MES → 모두 | ✓ | `online/offline` (Last Will) |

`{설비}` 이름 약속: `line`(전체 운전 모드) · `feeder` · `inspect` · `gate` · `robot` · `marking` · `operator`(WPF 버튼)

`STATE?` 응답의 `spare`는 지정 예비 위치에 있으며 빈 상태이고 배정·예약·이송 중이 아닌 팔레트 수입니다. 가용 팔레트가 없으면 `0`, 재고 조회 실패 시 `null`입니다. MES 상태 응답과 배차 대상 선택에 같은 기준을 씁니다.

## 2. 라인 → MES 이벤트 (`line/{설비}/event`)

MES가 **원판 추적**에 쓰는 것만 적었습니다. 그 밖의 이름도 보내면 이벤트 표에 그대로 저장됩니다.

| name | 설비 | 꼭 필요한 값 | MES가 하는 일 |
|---|---|---|---|
| `EXIT_IR` | feeder | `value:1` | 로트 투입 수 +1 (번호는 아직 모름) |
| `INSPECTED` | inspect | `disc`, `result`(OK/NG), `angle_deg`, `dies[]` | 원판 기록 생성, 다이 판정 저장, **SPC 규칙 검사** |
| `INSPECT_FAIL` | inspect | `disc`(읽었으면), `reason` | UNKNOWN으로 기록 |
| `GATE_OPENED` | gate | `disc` | 상태: 이동 중 |
| `STATION_ARRIVED` | robot | `disc`, `angle_deg` | 상태: 받침 |
| `ID_MISMATCH` | robot | `disc`(=대기열 맨 앞), `read` | 그 원판 UNKNOWN |
| `PICK_OK` | robot | `disc`, `dock`, `pallet`, `slot` | 상태: 로봇 이송, 칸 예약 |
| `PICK_NG` | robot | `disc` | 상태: 로봇 이송 |
| `GRIPPED` `LIFTED` `CLEAR_STATION` `RELEASED` `CLEAR_AUX` | robot | `disc` | 시간순 기록 |
| `SLOT_VERIFIED` | robot | `disc`, `dock`/`pallet`, `slot`, `notch_err_deg` | **적재 확정**, 팔레트 칸 기록, 노치 ±10° 넘으면 경고 |
| `AUX_AT_MARK` `MARK_MEASURED` | marking | `disc` | 상태: 마킹 중 |
| `MARK_DOT` *(신규 제안)* | marking | `disc`, `die`, `x_mm`, `y_mm` | 점 좌표 저장 |
| `MARK_VERIFIED` | marking | `disc`, `dies:[{die, inside, err_mm}]` | 점이 다이 안인지 저장 |
| `MARK_SKIPPED` | marking | `disc`, `reason` | 마킹 생략 기록 |
| `MARK_RESULT` | marking | `cycleId`, `die`, `result` | `OK`·`MISSING`(점 누락)·`OUTSIDE`(다이 밖)·`UNKNOWN`(확인 불가)을 따로 저장·표시. `UNKNOWN`은 다이 안 비율·연속 불량 수에서 뺌 (R1 2026-11-20) |
| `AUX_DISCHARGED` | marking | `cycleId` | **원판별 수거 확정**, 수거함 개수 +1 (한 원판은 한 번만. 같은 `eventId`는 저장 응답만) (R1 2026-11-20) |
| `AUX_EMPTY` | marking | (원판 없음) | 보조 벨트 전체 비움 기록만. **수거 수 안 올림**. 예전처럼 `disc`가 오면 그 원판 수거로 처리하되 이미 센 원판은 다시 안 셈 |
| `DISC_REMOVED` / `DISC_LOST` | operator / robot | `disc` | 작업자 제거 / 유실로 마감 |
| `PALLET_FULL` | robot | `dock`, `pallet` | 팔레트 만재 → **AGV 자동 배차** |
| `PALLET_PRESENT` | robot | `dock`, `pallet` | 새 팔레트 도크 도착 확인 |
| `PALLET_RETURNED` | operator | `pallet` | 반출된 팔레트를 비워 예비로 반납 → 기다리던 배차 재시도 |
| `BIN_EMPTIED` | operator | – | 수거함 개수 0 |
| `DRAIN_DONE` | line | – | 현재 로트 종료 |

### `INSPECTED` 예시 (R3 검사 서비스 jsonl 형식 기준)

```json
{"name":"INSPECTED","ts":"2026-11-12T11:02:37.120","disc":7,"result":"NG","angle_deg":22.4,
 "dies":[{"die":"D1","status":"OK"},
         {"die":"D2","status":"NG","type":"BRIDGE","center_mm":[7.01,5.84],"area_mm2":1.02},
         {"die":"D3","status":"NG","type":"PAD_MISSING","center_mm":[3.18,-6.70],"area_mm2":0.69},
         {"die":"D4","status":"OK"}]}
```

- 불량 종류: `OPEN`(끊김) · `BRIDGE`(브리지) · `PAD_MISSING`(패드누락) · `OTHER`(기타). 한글(`끊김` 등)로 와도 MES가 바꿔 저장.
- `center_mm`: **스티커 중심 = (0,0), 오른쪽 +x, 노치 쪽(위) +y** 로 가정. → R3 코드의 기준점과 같은지 **확인 필요**.

## 3. 알람 (`line/alarm`)

R1은 [공용 메시지 규격](../../contracts/messages/README.md)에 따라 활성 알람 전체를 배열로 보낸다. MES는 `alarmId`로 중복을 확인하고, 새 목록에서 빠진 R1 알람의 해제 시각을 기록한다. MES 자체 알람은 해당 알람의 해제 절차를 따른다.

가짜 라인과 이전 연동에서 쓰는 단일 객체도 처리한다.

```json
{"code":"FEED_JAM","level":"ALARM","state":"RAISED","equip":"feeder","disc":null,"msg":"출구 IR 없음","ts":"..."}
{"code":"FEED_JAM","state":"CLEARED","equip":"feeder","by":"조민경","ts":"..."}
```

- `level`: `ALARM`(■ 새 작업 멈춤) / `WARN`(▲ 기록하고 계속)
- `state`: `RAISED` → (`ACKED`) → `CLEARED`. 해제는 **원인을 확인한 라인 컨트롤러가** 보냄
- 코드는 신호표 8절 그대로: `FEED_JAM, EXIT_STUCK, CAM1_STALE, CAM3_STALE, GATE_PASS, STATION_ARRIVE_FAIL, PICK_FAIL, PLOTTER_FAULT, MARK_CAL, BIN_FULL, COMM_LOST, ID_MISMATCH, DISC_LOST, SPC_ALARM, ESTOP`

## 4. MES → 라인 명령 (`line/cmd`)

명령 번호는 MES 것이 라인 번호와 섞이지 않게 **`M` + 숫자** 문자열입니다. 같은 번호가 다시 오면 다시 실행하지 않고 이전 결과만 답해 주세요 (신호표 2절 규칙).

| cmd | 언제 | 라인이 할 일 |
|---|---|---|
| `HOLD_FEED` | SPC 규칙(같은 다이 위치 3장 연속 불량) | **공급만 멈춤**, 벨트 위 원판은 끝까지 처리 |
| `RELEASE_FEED` | 작업자가 웹·WPF에서 보류 해제 | 공급 재개 |
| `ALARM_ACK` | 작업자가 웹에서 라인 알람 확인 | 원인이 남았는지 확인 → 처리됐으면 `CLEARED` 발행, 남았으면 거부 |

```json
{"id":"M12","cmd":"HOLD_FEED","reason":"D2 위치 3장 연속 불량 (원판 4, 5, 6 / 브리지, 브리지, 브리지)","ts":"..."}
```
응답: `line/cmd/ack` → `{"id":"M12","result":"ACK"}` 다음 `{"id":"M12","result":"DONE"}` (또는 `ERR`)

## 5. AGV (`agv/cmd`, `agv/event`, `agv/state`)

> 2026-11-18 R1 「역할 분담 v2」: 아래 배차는 MES가 아니라 **배차 프로그램**(`agv/dispatcher`, MES와 따로 실행·같은 DB)이 합니다. 명령 번호는 `A7` 형식. 토픽·메시지 형식은 그대로입니다.

```json
{"id":"M7","cmd":"SWAP","dock":"A","pallet":"P1","out":"OUT","spare":"P3","spare_dock":"S1","ts":"..."}
```
- 뜻: 도크 A의 가득 찬 P1 → 반출 자리(OUT), 예비 자리 S1의 빈 P3 → 도크 A
- AGV 응답 (`agv/event`): `{"id":"M7","name":"ACK"}` → `AT_DOCK` → `LIFTED` → `AT_OUT` → `DROPPED` → `AT_SPARE` → `LIFTED` → `AT_DOCK` → `DROPPED` → `DONE`
- 실패: `ERR`(`reason`), 반출 자리 참: `DEST_OCCUPIED`, 예비 없음: `NO_SPARE`
- **ACK가 3초 안에 없으면 MES가 같은 번호로 1회 재전송** → 또 없으면 `AGV_COMM_LOST` 알람. AGV는 같은 번호를 두 번 실행하지 않아야 함
- 상태 (`agv/state`, 유지): `{"state":"IDLE|BUSY|ALARM|CHARGING","pos":"도크 A","battery":85}`
- 인터록 ⑧(그 도크로 가는 로봇 작업 없음)은 라인이 `PALLET_FULL`을 보낼 때 이미 **도크 예약**으로 보장 → MES는 `PALLET_FULL`을 받은 뒤에만 배차

### 5-1. R1 도크 사용 허가 (R1 협의안 2026-11-19)

배차 프로그램은 AGV를 A/B 도크로 보내기 **전에** R1의 허가를 받습니다. 예비 빈 팔레트가 없으면 허가를 묻지 않고 기다립니다.

```json
{"type":"DOCK_ACCESS_REQUEST","requestId":"dock-swap-009-1","jobId":"swap-009","dock":"A"}
{"type":"DOCK_ACCESS_RESULT","requestId":"dock-swap-009-1","jobId":"swap-009","dock":"A","granted":true}
```
- 기다리는 동안 R1에 `SWAP_PROGRESS` `stage:"WAITING_DOCK_ACCESS"` (거절이면 `reason`도)
- 거절·응답 없음 → 5초(`Agv.DockRetryS`, R1 회신) 뒤 같은 `jobId`·**새 요청 ID**(`-2`, `-3` …)로 다시 요청. 거절이면 `AGV_DOCK_WAIT` 경고
- 마지막 요청 ID·작업 ID·도크가 모두 맞는 응답만 반영 (지난 요청의 늦은 허가, 다른 도크는 무시)
- 같은 `jobId`에 다른 도크로 `SWAP_REQUEST`가 오면 `SWAP_ERR` `reason:"JOB_ID_DOCK_MISMATCH"`
- 허가는 **교체 작업 하나에 한 번**. 만재 반출 뒤 빈 팔레트를 놓으러 다시 들어갈 때도 같은 허가를 씀 (R1 회신 2026-11-19). 허가 반납 메시지는 없음
- R1은 같은 `jobId`의 `SWAP_DONE`과 만재 반출·빈 팔레트 배치·AGV 최종 이탈이 확인되면 도크 예약을 풂. 차량 `DONE` = 빈 팔레트를 놓고 후진해 이탈선(임시 250mm)에 도착 → 그때만 `SWAP_DONE`
- `agv/cmd` SWAP에 `jobId`. 차량 보고의 `jobId`·`dock`이 배차 기록과 다르거나 끝난 작업의 늦은 보고면 반영 안 함
- 빈 팔레트를 내려놓은 뒤 20초(`Agv.ExitTimeoutS`) 안에 `DONE`이 없으면 `SWAP_PROGRESS` `stage:"DELAYED"` `reason:"AGV_EXIT_TIMEOUT"` 한 번 (예약 유지). 작업 전체 제한 시간 초과는 `reason:"AGV_TASK_TIMEOUT"`

### 5-2. 일시정지·재시작·재연결 (R7 PR #24 검토 2026-11-19)

- 일시정지 중에는 AGV에 **아무 명령도 보내지 않음** (새 작업, ACK 재전송, 도크 허가 요청 모두)
- 배차 프로그램이 다시 켜졌는데 끝나지 않은 작업이 있으면 **일시정지로 시작** (`pause_reason:"RESTART"`), 브로커에 다시 연결됐는데 끝나지 않은 작업이 있으면 일시정지 (`"RECONNECT"`). 둘 다 `AGV_NEED_CHECK` 알람
- 브로커가 끊기기 직전 발행 대기열에 남아 있던 SWAP도 일시정지 중에는 보내지 않음 (재개 뒤 같은 번호로 다시 보냄)
- R1 도크 허가는 기본 켬(`Agv.DockPermitRequired: true`). 끄는 설정은 `TestMode: true`일 때만 통함
- 풀리는 것은 작업자 `RESUME`(WPF)뿐. 재개하면 도크 허가는 새로 받고, ACK를 못 받은 작업은 그때부터 다시 3초 기다린 뒤 1회 재전송
- 작업 중인 차량이 있으면 일시정지 때 R1에 `SWAP_PROGRESS` `stage:"PAUSED"` `dockPosition:"UNKNOWN"`
- **작업 중(ACK 뒤) 재개** (R1 2026-11-20): `RESUME`에 작업자가 고른 `dockPosition`(`INSIDE`/`OUTSIDE`) 필요. 차량 `agv/state`의 `jobId`가 같고, 30초 안에 받았고, `lastStep`이 배차 기록의 마지막 단계와 같아야 함
  - 위치 없음 → `PAUSED` + `dockPosition:"UNKNOWN"`, 맞지 않음 → `PAUSED` + 고른 위치 + `reason:"DOCK_STATE_UNCONFIRMED"`. 둘 다 일시정지 유지
  - 맞으면 같은 `jobId`·`dock`, 새 `requestId`로 `DOCK_ACCESS_REQUEST` + `resume:true`·`dockPosition` (거절·무응답은 5초 뒤 다시, 일시정지 중에도)
  - 허가가 오면 일시정지 풀고 `agv/cmd` `{"id":"A7","cmd":"RESUME","jobId":"swap-009","dock":"A"}`. 차량은 `lastStep` 다음 단계부터
  - `agv/state` 추가 칸: `id`, `jobId`, `lastStep` (차량 쪽 미구현 — 담당 R6 AGV)
- MES 웹 [교환]·자동 배차(`DISPATCH`)는 **시험 설정(`TestMode: true`)에서만**. 실제 교체는 R1 `SWAP_REQUEST`로

### 5-3. 로트 활성화 (R1 회신안 2026-11-18)

```json
{"cmdId":"W-LOT-002","cmd":"ACTIVATE_LOT","lotNo":"L-002","recipeId":1,"recipeVersion":3}
{"cmdId":"W-LOT-002","status":"DONE","lotNo":"L-002","recipeId":1,"recipeVersion":3}
```
- 로트·레시피 ID·버전이 대기 로트(`next_lot`)와 같아야 함. 기존 로트 종료 + 새 로트 활성화를 한 번에 저장한 뒤 `DONE`, 그다음 `mes/lot` 발행
- `ERR` `reason`: `MISSING_FIELD` · `NO_PENDING_LOT` · `LOT_MISMATCH` · `RECIPE_MISMATCH` · `RECIPE_VERSION_MISMATCH` · `CMD_ID_CONFLICT`(같은 ID에 다른 내용)
- 같은 ID·같은 내용 재전송 → 다시 활성화하지 않고 `DONE` + `again:true`

## 6. 확인이 필요한 것 (회의 안건)

| # | 누구와 | 내용 |
|---|---|---|
| 1 | R1 | 위 이벤트를 라인 컨트롤러가 이 토픽·이름으로 발행하는지 (특히 `PICK_OK`에 `pallet`·`slot`, 신규 `MARK_DOT`) |
| 2 | R1 | `HOLD_FEED`/`RELEASE_FEED`/`ALARM_ACK` 명령을 받아 줄지, 명령 번호 `M` 접두사 |
| 3 | R3 | `center_mm` 기준점·축 방향, 불량 종류 코드 이름 |
| 4 | R7 | WPF가 MQTT 유지 메시지(`mes/...`)와 REST(`docs/REST_API.md`) 중 무엇을 쓸지 |
| 5 | 팀장 | 도크 이름(A·B·S1·S2·OUT)과 팔레트 이름(P1~P4) |
