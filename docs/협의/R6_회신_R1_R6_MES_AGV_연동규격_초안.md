# R6 회신 — R1 ↔ R6 MES·AGV 연동규격 초안

> 상태: 참고 · 담당: R6 조민경(R1·R6) · 최종 수정: 2026-11-14

기준: 현재 R6 MES 코드 (`Contracts.cs`, `MesService.cs`, `Api.cs`) · 2026-11-14

## 1. 확정 항목 확인

| 항목 | 확인 결과 | 조치 |
|---|---|---|
| 연결 | 일치. 단 REST 경로는 `/api/` 접두어(`GET /api/discs`), 응답 필드는 snake_case(`run_id`, `disc_no`) | 없음 (R7 참고) |
| 교체 완료 | **시점 일치** — AGV가 빈 적재함 배치까지 끝낸 뒤 보냄. **본문 다름** — 현재 `{"type":"SWAP_DONE","swapId","dock","newPallet"}`로 `jobId`·`fullRemoved`·`emptyPlaced` 없음 | R6가 규격대로 수정 |

## 2. 초기 제안 중 다르거나 변경이 필요한 부분

### 토픽

| 용도 | 현재 MES | 제안 | 조치 |
|---|---|---|---|
| 공정 기록 | `line/event` | `line/mes/event` | R6 변경 |
| 저장 응답 | `mes/reply` (교체·상태 응답과 같이 씀) | `mes/line/event/result` | R6 변경 |
| 요청 (교체·상태) | `line/req` | `line/mes/cmd` | R6 변경 |
| 응답 (교체·상태) | `mes/reply` | `mes/line/reply` | R6 변경 |
| 원판 보류 `HOLD_DISC` | `line/cmd` | **표에 없음** | 협의 필요 — `mes/line/cmd` 제안 |
| 보류 응답 | `line/cmd/ack` | **표에 없음** | 협의 필요 — `line/mes/cmd/result` 제안 |

### 저장 완료

- 충돌·실패 응답 이름이 규격에 없음. 현재 사용 중:
  - `EVENT_CONFLICT` — 같은 `eventId`, 다른 본문 → 처음 저장한 내용 유지
  - `EVENT_FAILED` — DB 저장 실패, `reason` 포함
  - → 이 이름으로 규격에 넣는 것 제안
- **R1 확인 필요**: "동일 본문" 비교 시 `ts`, `sentAt`, `retry`는 제외하고 비교함. 재전송 때 이 세 필드만 달라져도 되는지 확인 부탁
- 참고: `EVENT_SAVED`에 `runId`, `duplicate`(재전송 여부)를 추가로 보냄

### 적재 이력

현재 받는 필드: `palletId`, `slot`(`"A1"` 또는 숫자 + `dock`), `angleOk`(true/false), `angleErrDeg`

| 규격 항목 | 현재 | 제안 |
|---|---|---|
| 적재함 ID, 도크·칸 | `palletId`, `dock`, `slot` | 일치 |
| 실제 점유 확인 | **안 읽음** — 적재 확인이 오면 무조건 적재 완료 처리 | `occupied` (bool) 추가 |
| 각도 판정 OK/NG/UNKNOWN | `angleOk` true/false (UNKNOWN 표현 불가) | `angleResult: "OK" \| "NG" \| "UNKNOWN"` |
| 측정 각도 숫자/null | `angleErrDeg` = 기준 대비 **오차**로 저장 | 의미 확정 필요 |

- **R1 확인 필요**
  - `occupied: false`일 때 처리 (경보만 / 유실 처리)
  - 측정 각도가 **기준 대비 오차(°)**인지 **절대 각도**인지

### 교체

| 항목 | 현재 | 변경 |
|---|---|---|
| ID 필드 | `swapId` (`reqId`, `id`도 받음) | `jobId` |
| 진행 단계 필드 | `step` | `stage` |
| `SWAP_ERR` 마지막 확인 단계 | `lastStep`에 AGV 내부 단계 이름 | `lastStage`에 진행 단계 값 (예: `FULL_REMOVED`) |

- 진행 단계 값 (규격에 넣는 것 제안): `WAITING_AGV`, `DISPATCHED`, `FULL_REMOVED`, `WAITING_OUT_SPACE`, `WAITING_EMPTY_PALLET`, `DELAYED`
- `SWAP_ERR`의 `reason` 값 (규격에 넣는 것 제안): `AGV_NO_RESPONSE`, `FULL_REMOVAL_FAILED`, `EMPTY_PLACEMENT_FAILED`, `INVALID_DOCK`, `AGV_NOT_CONFIGURED`, `MISSING_JOB_ID`

### 상태 조회

- ID 필드: 현재 `reqId` → `cmdId`로 받고 답하도록 변경
- `agvState`: 현재 AGV가 보낸 값(예: `ERROR`)이 그대로 나갈 수 있음 → 4개 값(IDLE/BUSY/NOT_CONFIGURED/UNKNOWN)만 나가도록, 나머지는 `UNKNOWN`으로 변경
- 모르는 요청에는 `REQ_ERR` (`reason: "UNKNOWN_REQUEST ..."`)로 응답 중 → 규격에 넣는 것 제안

### 조회·보류

| 항목 | 현재 | 변경 |
|---|---|---|
| 목록 번호 검색 | `GET /api/discs`에 번호 검색 없음 (로트·판정·개수로만 거름) | `?no=5` 추가 |
| 목록의 `runId` | 이미 포함 (`run_id`) | 없음 |
| 상세 조회 키 | `GET /api/discs/{no}?pass_id=` (DB 내부 번호) | `?runId=`로도 조회 — **R7과 키 이름 협의** |
| `HOLD_DISC` | ID 필드 `id` (+ `by`, `ts` 추가로 보냄) | `cmdId` |
| `HOLD_DISC` 응답 | `HOLD_APPLIED` / `IN_MOTION` / `ALREADY_FINISHED` 구현됨 | 없음 |
| 연속 불량 | 같은 다이 위치 N장 연속 불량이면 **MES가 자동으로 `HOLD_FEED`(전체 공급 보류)를 보냄** (기본값 켜짐) | 정책 확정 전까지 **기본값 끔, 경고만** |

## 3. 일치 — 변경 없음

- 공정 이력 필드: `event`, `eventId`, `runId` 문자열, `discNo` 정수/null
- 재투입은 새 `runId`, 재전송은 같은 `eventId`
- 같은 ID는 한 번만 저장·배차
- `EVENT_SAVED`는 DB 커밋 후 같은 `eventId`로 전송
- 만재 적재함만 반출되고 빈 적재함 배치에 실패하면 A 사용 보류 유지, 중복 배차 방지

## 4. R6 반영 완료 (2026-11-14, MES v0.3)

위 "R6 변경" 항목을 MES에 반영했습니다. 이제 **초안 표의 토픽·필드 이름 그대로** 보내면 됩니다.

- 새 토픽 `line/mes/event` · `line/mes/cmd`로 받고, `mes/line/event/result` · `mes/line/reply`로 답함
- `jobId` · `cmdId` · `stage` · `lastStage` · `fullRemoved` · `emptyPlaced` · `angleResult` · `occupied` 적용
- 원판 보류 `HOLD_DISC`는 `mes/line/cmd`로 보내고 `line/mes/cmd/result`로 결과를 받음 (토픽 이름은 협의 중)
- 예전 이름(`line/req`, `line/event`, `mes/reply`, `line/cmd`, `swapId`, `reqId`)도 당분간 같이 받고 보냄
- 연속 불량 자동 공급 보류는 꺼 둠 (경고만)
