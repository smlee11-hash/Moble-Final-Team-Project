# MES 통신 계약 v0.1 (MQTT)

> 2팀 최종 프로젝트 · 2026-11-12 · 작성: R6 조민경 · 상태: **[제안]** — R1(라인 컨트롤러)·R3·R4·R5·R7과 맞춘 뒤 확정 · 구현: C# (`src/WaferMes/Contracts.cs`)
> 기준: 시스템구조 제안 v0.2 3-1절(토픽 초안), 신호표 v0.3(이벤트 이름), 상태기계 v0.1(도크·설비 상태)
> 모든 메시지는 **JSON 한 줄, UTF-8**. `ts`(ISO 8601, 밀리초)는 되도록 넣어 주세요 → 재전송 중복을 MES가 걸러 냅니다.

## 1. 토픽 한눈에

| 토픽 | 보내는 쪽 → 받는 쪽 | 유지(retain) | 내용 |
|---|---|---|---|
| `line/{설비}/event` | 라인 컨트롤러 → MES·WPF | | 신호표 이벤트 (`name` = 신호 이름) |
| `line/{설비}/state` | 라인 컨트롤러 → MES·WPF | ✓ | 설비 상태 `RUN/IDLE/ALARM/PM/ESTOP/OFF` |
| `line/alarm` | 라인 컨트롤러 → MES·WPF | | 알람 발생·확인·해제 |
| `line/cmd` | MES·WPF → 라인 컨트롤러 | | 큰 명령 (공급 보류·재개, 알람 확인 요청) |
| `line/cmd/ack` | 라인 컨트롤러 → MES | | 위 명령의 응답 |
| `agv/cmd` | 배차 프로그램 → AGV | | 팔레트 교환 `SWAP` (2026-11-18부터 MES 대신 배차 프로그램이 보냄) |
| `agv/event` | AGV → 배차 프로그램 | | 단계 보고 `ACK → … → DONE / ERR` |
| `agv/state` | AGV → 배차 프로그램·MES·WPF | ✓ | 위치·배터리 |
| `agv/dispatch/cmd` | MES 웹·WPF → 배차 프로그램 | | `DISPATCH`·`RETURN_PALLET`·`PAUSE`·`RESUME`·`STATUS?` (미정 / 담당 R6·R7 확인) |
| `agv/dispatch/reply` | 배차 프로그램 → 요청한 쪽 | | `{"cmdId","ok","msg"}` (미정 / 담당 R6·R7 확인) |
| `agv/dispatch/event` | 배차 프로그램 → MES | | 작업 진행·반출·알람 알림 → MES가 화면·원판 상태 갱신 |
| `agv/dispatch/state` | 배차 프로그램 → 모두 | ✓ | `online`·`agv_state`·`paused`·대기 수, 5초마다 · Last Will `online:false` |
| `mes/disc/{번호}` | MES → WPF | ✓ | 원판 하나의 최신 이력 |
| `mes/kpi` | MES → WPF | ✓ | 수율·UPH·OEE·파레토 등 |
| `mes/lot` | MES → WPF·라인 | ✓ | 현재 로트 + **고정된 레시피** |
| `mes/alarms/active` | MES → WPF | ✓ | 진행 중 알람 목록 |
| `mes/pallets` | MES → WPF·라인 | ✓ | 도크·팔레트·칸 맵, AGV 배차 |
| `mes/status` | MES → 모두 | ✓ | `online/offline` (Last Will) |

`{설비}` 이름 약속: `line`(전체 운전 모드) · `feeder` · `inspect` · `gate` · `robot` · `marking` · `operator`(WPF 버튼)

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
| `AUX_EMPTY` | marking | `disc` | **수거함 확정**, 수거함 개수 +1 |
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

## 6. 확인이 필요한 것 (회의 안건)

| # | 누구와 | 내용 |
|---|---|---|
| 1 | R1 | 위 이벤트를 라인 컨트롤러가 이 토픽·이름으로 발행하는지 (특히 `PICK_OK`에 `pallet`·`slot`, 신규 `MARK_DOT`) |
| 2 | R1 | `HOLD_FEED`/`RELEASE_FEED`/`ALARM_ACK` 명령을 받아 줄지, 명령 번호 `M` 접두사 |
| 3 | R3 | `center_mm` 기준점·축 방향, 불량 종류 코드 이름 |
| 4 | R7 | WPF가 MQTT 유지 메시지(`mes/...`)와 REST(`docs/REST_API.md`) 중 무엇을 쓸지 |
| 5 | 팀장 | 도크 이름(A·B·S1·S2·OUT)과 팔레트 이름(P1~P4) |
