# R1 ↔ R6 연동 — MES 구현 기준 v0.2

> 상태: 참고 · 담당: R6 조민경(R1·R6) · 최종 수정: 2026-11-13

R1의 「R1 ↔ R6 운전 설계 초안」에 맞춰 MES를 고친 내용입니다. R1이 이 문서대로 보내면 MES가 바로 답합니다.
이름과 시간은 연동 시험용 초기안이고, R1과 맞추면서 바꿉니다. (2026-11-13, R6 조민경)

## 0. 토픽 한눈에

| 방향 | 토픽 | 내용 |
|---|---|---|
| R1 → MES | `line/{장비}/event` (또는 `line/event`) | 공정 이벤트. `eventId`·`runId`·`discNo` 포함 |
| R1 → MES | `line/req` | 요청: `STATE?`, `SWAP_REQUEST` |
| R1 → MES | `line/cmd/ack` | MES 명령에 대한 답 (`HOLD_APPLIED` 등) |
| MES → R1 | `mes/reply` | 응답: `STATE`, `EVENT_SAVED`·`EVENT_FAILED`·`EVENT_CONFLICT`, `SWAP_ACK`·`SWAP_PROGRESS`·`SWAP_DONE`·`SWAP_ERR` |
| MES → R1 | `line/cmd` | 명령: `HOLD_FEED`·`RELEASE_FEED`, `HOLD_DISC`·`RELEASE_DISC`, `ALARM_ACK` |

`mes/reply`의 이름은 R1 문서처럼 camelCase(`eventId`, `swapId`)입니다. 요청은 JSON과 글자 형식 둘 다 받습니다.

## 1. 상태 확인 — `STATE?`

```
line/req   {"type":"STATE?","reqId":"req-1"}        또는 글자  STATE? req-1
mes/reply  {"type":"STATE","reqId":"req-1","mesOnline":true,"dbWritable":true,"agvState":"IDLE"}
```

- `dbWritable`: MES가 실제로 DB 쓰기 잠금을 잡아 보고 판단합니다.
- `agvState` 값:

| 값 | 뜻 |
|---|---|
| `IDLE` | 작업을 받을 수 있음 |
| `BUSY` | 교체 작업 중 |
| `UNKNOWN` | `agv/state`가 30초 넘게 안 옴 |
| `NOT_CONFIGURED` | 설정에서 AGV를 끔 (`Mes:Agv:Enabled=false`) |

- 답이 없으면 MES가 꺼졌거나 브로커가 끊긴 것입니다.

## 2. 공정 이벤트와 저장 확인

```json
line/marking/event
{"event":"MARK_RESULT","eventId":"evt-line1-1113093000-1042","runId":"run-1113093000-018",
 "discNo":5,"markRequestId":"req-5","die":"D2","result":"OK","source":"CAM2"}
```

MES는 **DB 커밋이 끝난 뒤** 같은 ID로 답합니다.

| MES 답 (`mes/reply`) | 뜻 | R1이 할 일 |
|---|---|---|
| `EVENT_SAVED {eventId, runId, duplicate}` | 저장 완료 (`duplicate:true`는 이미 저장된 것을 다시 받음) | 보관 목록에서 지움 |
| `EVENT_FAILED {eventId, reason}` | 저장 실패 | 보관해 두고 간격을 두고 같은 ID로 재전송 |
| `EVENT_CONFLICT {eventId, reason}` | 같은 ID인데 내용이 다름 → 처음 내용을 유지하고 경고 알람 | ID를 만드는 쪽을 점검 |

- 재전송할 때 `ts`·`retry`처럼 보낼 때마다 바뀌는 칸은 비교에서 뺍니다. 내용이 같으면 몇 번을 보내도 한 번만 기록합니다.
- ⚠ **`eventId`·`runId`·`swapId`는 프로그램을 다시 켜도 겹치면 안 됩니다.** 시험에서 재시작 후 `evt-line1-1`부터 다시 세었더니 지난 기록과 겹쳐서 새 이벤트가 전부 충돌 처리됐습니다. 그래서 가짜 라인은 `evt-line1-{시작시각}-{번호}`를 씁니다. (권장)
- `runId`가 오면 MES는 원판을 번호가 아니라 `runId`로 찾습니다. 같은 번호가 다시 투입돼도 섞이지 않습니다.

### MES가 이해하는 이름 (R1 이름 → MES 이름, 원래 이름도 그대로 저장)

| R1 | MES |
|---|---|
| `event` | `name` |
| `discNo` | `disc` |
| `palletId` | `pallet` |
| `slot:"A1"` | `dock:"A"` + `slot:1` |
| `angleErrDeg` | `notch_err_deg` |
| `angleDeg` | `angle_deg` |
| `errMm` | `err_mm` |

### 새로 받는 이벤트·칸

| 이벤트 | 칸 | MES 처리 |
|---|---|---|
| `MARK_RESULT` | `die`, `result` (OK / 그 외는 다이 밖), `err_mm` | 다이별 마킹 확인 기록 |
| `SLOT_VERIFIED` | `slot:"A1"`, `palletId`, `angleErrDeg`, `angleOk` | 적재 완료로 기록. 방향이 범위 밖이어도 적재는 완료로 남기고 경고만 함. `angleOk`가 없으면 ±10°로 계산 |
| `AUX_EMPTY` | `estimated:true` | 수거함 배출을 "추정"으로 기록 (화면에 표시) |

## 3. 적재함 교체 — `SWAP_REQUEST`

- **기본 동작:** 만재(`PALLET_FULL`)만으로는 배차하지 않습니다. R1이 로봇의 도크 구역 이탈을 확인한 뒤 요청할 때 배차합니다.
- 예전 방식(만재 즉시 자동 배차)은 `appsettings.json`의 `"AutoDispatch": true`로 켤 수 있습니다.

```
line/req   {"type":"SWAP_REQUEST","swapId":"swap-9","dock":"A"}     또는 글자  SWAP_REQUEST swap-9 A
```

| MES 답 | 언제 |
|---|---|
| `SWAP_ACK {swapId, dock, cmdId, fullPallet}` | 요청을 받음 |
| `SWAP_PROGRESS … step:"WAITING_AGV"` | AGV가 다른 도크를 교체하는 중 |
| `SWAP_PROGRESS … step:"WAITING_EMPTY_PALLET"` | 예비 빈 팔레트 없음 (반납되면 자동 진행) |
| `SWAP_PROGRESS … step:"DISPATCHED"` | AGV 출발 (`emptyPallet`, `emptyFrom` 포함) |
| `SWAP_PROGRESS … step:"FULL_REMOVED"` | 만재 팔레트를 반출 자리에 내려놓음 |
| `SWAP_PROGRESS … step:"WAITING_OUT_SPACE"` | 반출 자리가 막힘 |
| `SWAP_PROGRESS … step:"DELAYED"` | 제한 시간 초과. 차량이 움직였을 수 있어 실패로 끝내지 않음 → R1은 추가 배차 보류 |
| `SWAP_DONE {swapId, dock, newPallet}` | 만재 반출과 빈 팔레트 배치가 둘 다 끝남 → 도크 준비 |
| `SWAP_ERR {swapId, dock, reason, detail, lastStep}` | 실패 (아래 사유) |

`SWAP_ERR`의 `reason`:

| 사유 | 뜻 |
|---|---|
| `EMPTY_PLACEMENT_FAILED` | 만재 반출 뒤 빈 팔레트 배치에 실패 |
| `FULL_REMOVAL_FAILED` | 만재 반출 전에 실패 |
| `AGV_NO_RESPONSE` | AGV가 명령을 받지 않음 (재전송 뒤에도) |
| `INVALID_DOCK` | A/B 도크가 아님 |
| `AGV_NOT_CONFIGURED` | 설정에서 AGV를 끔 |
| `MISSING_SWAP_ID` | 요청에 `swapId`가 없음 |

- **같은 `swapId`로 다시 요청하면** 새로 배차하지 않고 지금 상태를 다시 답합니다. 완료됐으면 `SWAP_DONE`을 다시 보냅니다. R1의 "기존 작업 ID로 조회"가 이것입니다.
- 웹 버튼으로 시작한 교체도 같은 메시지로 알립니다. 이때 `swapId`는 MES 명령 번호(`M7`)입니다.

## 4. 보류 — `HOLD_FEED`, `HOLD_DISC`

```
line/cmd      {"id":"M8","cmd":"HOLD_DISC","discNo":5,"runId":"run-…-018","reason":"스티커 확인","by":"민경"}
line/cmd/ack  {"id":"M8","result":"HOLD_APPLIED","step":"AT_STATION"}
```

R1이 답할 `result`:

| result | 뜻 | MES 처리 |
|---|---|---|
| `HOLD_APPLIED` | 보류 적용 | 기록 |
| `IN_MOTION` + `step` | 이미 동작 중 → 다음 보류 가능 지점에서 적용 | 기록 |
| `ALREADY_FINISHED` | 이미 배출됨 | 보류를 자동으로 끝냄 |
| `ACK` | 받기만 함 | 기록 안 함 |

- 웹 「원판 추적」의 **[이 원판 보류]** 버튼, 또는 `POST /api/discs/{번호}/hold`로 보냅니다.
- 해제하면 `RELEASE_DISC {discNo}`를 보냅니다.
- SPC 공급 보류(`HOLD_FEED`)도 같은 방식으로 답을 기록합니다.
- 「알람 · 보류」 화면에 명령과 라인의 응답이 표시됩니다.

## 5. 아직 안 한 것 (R1·R7과 정할 것)

- 작업자가 공정 밖에서 방향을 보정해 등록하는 기능: 등록 방식을 R7과 맞춘 뒤 추가
- 수동 조회 전용 `SWAP_STATUS?` 요청은 따로 만들지 않았습니다. 같은 `swapId`로 `SWAP_REQUEST`를 다시 보내면 조회가 됩니다. 필요하면 추가합니다.
- 토픽 이름(`line/req`, `mes/reply`)은 MES 쪽 제안입니다. R1이 다른 이름을 쓰면 `Contracts.cs` 한 곳만 바꾸면 됩니다.
