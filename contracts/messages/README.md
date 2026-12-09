# 메시지 명세·예제

> 상태: 기준 · 담당: R1 우지훈 · 최종 수정: 2026-12-06

## R1 ↔ R7 MQTT

JSON 키는 camelCase, 명령과 상태 값은 대문자 문자열입니다. 시각은 ISO 8601 형식으로 보내며, 명령에 필요한 `args`의 값은 문자열입니다. 요청과 응답을 `cmdId`로 대조합니다.

| 토픽 | 방향 | 유지 | 본문 |
|---|---|---|---|
| `line/cmd` | WPF → R1 | 끔 | `cmdId`, `ts`, `user`, `cmd`, 선택 `args` |
| `line/cmd/ack` | R1 → WPF | 끔 | 같은 `cmdId`, `status`(ACK·DONE·ERR), 선택 `reason`·`result` |
| `line/state` | R1 → WPF | 켬 | `run`, `mode`, `recipe`, 정수 `recipeVersion`, 현재 로트 `lot`, 대기 로트 `nextLot`, 숫자 `uptimeSec`, 불리언 `startLotAllowed`, 선택 `startLotBlockReason` |
| `line/link` | R1 → WPF·MES | 켬 | 배열. `device`, `owner`, `address`, 불리언 `connected`, 선택 정수 `latencyMs`·시각 `lastSeen`. 통합 R1이 온라인이면 R1 행에 문자열 `r1ConnectionId` |
| `line/cmd/result/get` | WPF → R1 | 끔 | 조회할 `cmdId` |
| `line/cmd/result` | R1 → WPF | 끔 | `cmdId`, 불리언 `found`, 기록이 있으면 `status`와 선택 `reason`·`result` |
| `line/equip/{설비}` | R1 → WPF | 켬 | `state`(RUN·IDLE·WARN·DOWN), 설명 `sub` |
| `line/alarm` | R1 → WPF | 켬 | 활성 알람 배열. 알람별 재개 조건은 선택 배열 `clearBlockReasons`의 `code`·`reason`. 알람 없으면 `[]` |
| `line/event` | R1 → WPF | 끔 | 숫자 `id`, `ts`, `type`과 이벤트별 필드 |

**운전 시작.** `ACK`는 접수, `DONE`은 메인 벨트 펄스 출력 확인 후 운전 전환 완료, `ERR`는 실행 불가 또는 실패입니다. WPF는 실제 운전 상태를 `line/state`에서 읽습니다. 같은 ID를 다시 보내면 해당 실행 세션의 기존 상태나 결과를 받고, 구동은 중복되지 않습니다. 재접속 후 놓친 응답은 `line/cmd/result/get`으로 조회합니다. `found:false`는 현재 R1 실행 세션에 그 ID의 기록이 없다는 뜻입니다.

**알람 해제 대기.** R1은 해제에 필요한 조건이 바뀌면 같은 `alarmId`로 최신 활성 알람 배열을 다시 발행합니다. `clearBlockReasons`가 있으면 WPF는 기존 알람 카드의 「운전 재개 전 확인」에 각 요소의 한국어 `reason`을 표시합니다. `code`는 문자열 식별자이며 `UNFINISHED_WAFER`, `R2_FEED_FAULT`, `R2_USB_UNAVAILABLE` 등이 들어갑니다. 필드가 생략되면 기존 안내를 표시합니다. `ALARM_ACK`의 `DONE`은 작업자 확인 기록입니다. 해제된 알람은 배열에서 빠지며 실제 운전 상태는 `line/state`에서 확인합니다. R1 연결이 끊긴 동안에는 마지막 목록을 최신 상태로 표시하지 않습니다.

**운전 복구 · H-009 R1 구현, 담당자 연동 대기.** CAM1 검사 결과 미수신은 `CAM1_RESULT_TIMEOUT`, CAM3 픽업 받침 도착 미확인은 `STATION_ARRIVE_FAIL`입니다. 이미 정지한 원판을 찾고 직접 제거했다면 `DISC_REMOVED.args.cycleId`에 그 처리 건을 담습니다. 수거함에서 동일한 NG 원판을 찾았다면 `AUX_DISCHARGE_UNCONFIRMED` 알람을 대상으로 `CONFIRM_AUX_DISCHARGE.args`에 문자열 `cycleId`·`alarmId`를 보냅니다. 작업자 수거 확인의 `DONE`은 R1 확인 기록과 해당 처리 건의 정리가 끝났다는 뜻입니다. 알람이 해제되면 라인은 정지한 채 `IDLE`로 돌아갑니다. [담당자 적용 요청](../../docs/협의/2026-12-01_재시작_없는_운전복구/회신_R1_2026-12-03.md) · [JSON 예제](r1-r7-mqtt-examples.json)

**재검 요청 연결 구분 · H-009.** R1 연결마다 새로운 `r1ConnectionId`를 받습니다. MES는 `mes/line/cmd`의 새 `HOLD_DISC`에 최신 문자열 `r1ConnectionId`를 담습니다. 값이 없거나 이전 연결 값이면 R1은 기존 `line/mes/cmd/result`로 `ERR`를 돌려줍니다. 이미 R1이 처리한 같은 `cmdId`에는 기존 응답을 돌려줍니다. R6가 연결 ID를 첨부하는 실행본을 먼저 적용하거나 함께 배포합니다.

**공급 중단 뒤 밀대 복귀 · R1 제안, R2·R4·R7 검토 대기.** 최초 알람이 R4여도 공급 중단 건에 R2 복구 조건이 함께 표시될 수 있습니다. `R2_PUSHER_RETRACT_REQUIRED`는 현장에서 원판과 밀대 주변을 확인한 다음 후퇴 승인으로 이어집니다. 작업자가 승인하면 WPF는 `DISC_REMOVED.args`에 해당 `cycleId`, 지금 알람의 `alarmId`, 문자열 `allowPusherRetract:"true"`를 보냅니다(12-06 PR #141: `alarmId`가 없거나 지금 알람과 다르면 R1은 후퇴하지 않고 거부). `R2_PUSHER_RECOVERY_PENDING`은 기존 요청 처리 중이며 WPF는 중복 조치를 막습니다. 같은 WPF 명령 ID의 재수신은 남아 있는 `ACK` 또는 최종 결과를 돌려줍니다. `DONE` 이후 운전은 별도의 `RUN`으로 재개합니다. [H-007 R1 제안과 검토 사항](../../docs/협의/2026-11-29_실물시험_후속/회신_R1.md) · [요청과 알람 JSON 예제](r1-r7-mqtt-examples.json)

## 로트 표시와 착수

`line/state.lot`과 `nextLot`은 각각 현재 로트와 대기 로트 번호이며 자료형은 문자열 또는 null입니다. WPF는 null이나 미포함을 로트 없음으로 표시합니다. 현재 R1이 활성 로트가 없을 때 보내는 빈 문자열도 같은 상태로 해석합니다. `recipe`와 `recipeVersion`은 현재 로트 기준입니다.

R1은 최신 상태의 `startLotAllowed`로 [착수] 버튼을 열 수 있는지 알립니다. `false`면 `startLotBlockReason`을 표시합니다. 이전 R1에서 필드를 보내지 않거나 R1 연결·최신 상태를 확인하기 어려우면 화면에서 착수 가능 여부를 미확인으로 표시합니다. WPF는 R1 연결, 유효한 `nextLot`, 이전 착수 응답 대기 여부도 확인합니다. 이 값은 [운전 시작]의 `runHold`와 별개입니다. R1은 요청 시 대기 로트와 장비 상태를 다시 대조합니다. [상태 예제](r1-r7-mqtt-examples.json)의 `lotPending`과 `startLotBlockedState`를 확인합니다.

WPF는 라인이 비고 정지한 `IDLE`에서 대상 번호를 `args.lotNo` 문자열로 넣어 `START_LOT`를 요청합니다. R1은 같은 `cmdId`로 접수 `ACK`, 착수 완료 `DONE` 또는 사유가 있는 `ERR`를 답합니다. WPF는 같은 요청의 `DONE`과 `line/state.lot`의 대상 로트가 모두 일치하면 운전 시작 버튼을 활성화합니다. 두 메시지의 도착 순서는 무관합니다. 최초 착수의 응답 유실을 [복구 확인]으로 처리한 경우에는 `line/state`의 활성 로트와 `runHold:false`로 복구 완료를 확인합니다. 착수 완료 후 작업자는 별도로 `RUN`을 요청합니다.

WPF는 접수 3초와 `ACK` 수신 뒤 완료 30초를 대기합니다. 응답을 놓치면 같은 `cmdId`로 `line/cmd/result/get`을 조회하고 `line/state`를 다시 확인합니다. 기록이 없으면 착수 결과 미확인으로 표시하고 자동 재전송하지 않습니다.

[JSON 예제](r1-r7-mqtt-examples.json)의 `startLotRequest`, `startLotAck`, `startLotDone`, `startLotErr`를 사용해 요청과 응답을 대조할 수 있습니다. `lotPending`과 `lotActivated`는 착수 전후의 상태이며, `startLotErr`는 성공 응답을 대신하는 실패 예시입니다.

**연결 상태.** WPF는 `line/link`의 `owner:"R1"` 항목으로 R1 연결을 표시합니다. R1 종료 시 오프라인 배열에는 R1 행만 들어갑니다. WPF와 브로커 연결이 끊기면 R1 상태를 확인 불가로 표시합니다. 장비의 연결 여부는 운전 준비 상태와 별개입니다.

**통합 실행.** `--line`에서 `line/equip/{설비}`, `line/alarm`, `line/event`도 발행합니다. 예를 들어 `DRAIN`의 `DONE`은 DRAINING 진입 응답이고, 남은 원판 처리와 벨트 정지는 `DRAIN_DONE` 이벤트로 확인합니다. 비우기 완료 후 같은 R1에 다시 접속한 화면은 최신 `line/state`의 `run:"IDLE"`과 `drainCompleted:true`로도 완료를 확인합니다. R1 자체가 다시 시작되면 완료 표시는 초기화됩니다. `uptimeSec`은 현재 R1 프로세스가 실행된 시간으로, 일시정지와 회차 전환 중에도 1초마다 갱신합니다.

### 복구·공정 상태

- `line/state`의 `runHold:true`와 `runHoldReason`은 운전 보류와 화면 표시 이유입니다. `mesStorage`에는 저장 대기·충돌 건수, 지연, 로컬 한도 경고와 투입 보류 사유가 들어갑니다. [예제 JSON](r1-r7-mqtt-examples.json)의 `mesStorageState`를 확인합니다.
- `restartRecovery`가 있으면 WPF는 작업자의 현장 확인을 안내합니다. [복구 확인]의 `CONFIRM_RESTART_RECOVERY` 요청에는 화면이 받은 `restartRecovery.id`를 `args.recoveryId`로 보냅니다. 복구 완료 뒤 운전 시작은 별도 `RUN`입니다.
- **복구 승인 선택 인자 (12-06 PR #141).** 문자열 `"true"`는 승인 인자 `allowPusherRetract`·`openClamp`에만 쓰며(다른 값·불리언은 승인 아님), `recoveryId`·`alarmId`·`cycleId`는 ID 문자열입니다. R1은 매번 지금 ID와 대조합니다. 승인 인자가 없으면 R1은 해당 동작을 하지 않고 필요한 승인을 거부 사유 한 줄로 알려 줍니다.
  - `CONFIRM_RESTART_RECOVERY.args.allowPusherRetract`: R2 밀대 복귀가 `UNKNOWN`일 때만 쓰입니다(공급 고장 유무와 무관). 지금 `recoveryId`와 함께 오면 R2에 `RECOVER_PUSHER`를 한 번 보내고, 후퇴·새 상태 확인 뒤 같은 재시작 복구를 이어서 판단합니다. `DONE`이면 복구 완료, `ERR`이면 남은 조건 한 줄입니다.
  - `CONFIRM_RESTART_RECOVERY.args.openClamp`: CAM2에 원판이 있고 NG 고정부가 열림 미확인일 때 고정부 열기만 승인합니다(ALARM 중에도). **이 요청의 `DONE`은 열기 완료**이며 미완료 원판 목록은 그대로입니다. 원판을 뺀 뒤 같은 `recoveryId`의 [복구 확인]으로 라인 복구를 끝냅니다.
  - `DISC_REMOVED.args.alarmId`: WPF가 승인한 알람 번호입니다. 있으면 지금 알람과 같아야 하며, 후퇴를 수반하는 승인(`allowPusherRetract`)에는 반드시 있어야 합니다.
- **R5 STATE의 현재 CAM2 점유 (12-06 PR #141).** R5의 `STATE?` 응답에 `auxOccupied`와 `auxArrivalId`(점유 중인 도착 ID, 없으면 `null`)를 담습니다.
  - `true`: CAM2가 원판을 보고 있거나, 본 원판의 제거가 아직 확인되지 않았습니다.
  - `false`: 원판 없음을 연속으로 확인했고 그 확인이 최근(1 s 이내)입니다. 이때만 비움 근거입니다.
  - `null`: 모름 — 첫 검출 전, 검출 오류, 관측 만료, CAM2 이상. R1은 비움으로 보지 않고 복구·제거 확정을 보류합니다.
  - 필드가 없으면(이전 R5) R1은 `AUX_AT_MARK`·`AUX_EMPTY` 이벤트 기준을 씁니다. `AUX_EMPTY`는 지금 점유로 본 것과 같은 `arrivalId`일 때만 점유를 풉니다. 1장 운전에서는 최신 점유가 `true`이면 도착 ID가 바뀌어도(R5 재시작 등) 고정부 제거·재시작 복구를 확정하지 않습니다.
- **고정부 열기 승인 · H-016-R7-1 R1 구현, R7 연동 대기.** `line/alarm`의 `AUX_CLAMP_UNCONFIRMED` 알람에 `AUX_CLAMP_OPEN_REQUIRED`가 있을 때 기존 [복구 확인]을 사용합니다. 확인창의 [예]로 `line/cmd`에 `CONFIRM_AUX_CLAMP_OPEN`과 현재 알람의 문자열 `args.alarmId`를 보냅니다. 응답은 같은 `cmdId`의 `ACK` 뒤 `DONE` 또는 사유가 있는 `ERR`입니다. `DONE`은 R2 열기 완료와 최신 `OPEN` 보고를 대조했다는 뜻입니다. 응답 유실 시 원래 ID를 기존 토픽으로 조회합니다. [토픽·대기 시간·완료 조건](../../docs/협의/2026-12-03_고정부_열기승인/요청.md#통신-규격--r1-확정) · [요청·응답·조회 예제](r1-r7-mqtt-examples.json)
- `line/discs`는 현재 원판의 위치 배열입니다. 재검으로 보조 벨트 입구 정지가 확인되면 `location:"AUX_BELT"`, `pos:0`으로 표시합니다. [예제 JSON](r1-r7-mqtt-examples.json)의 `lineDiscs`를 확인합니다.
- `line/counters`는 현재 회차의 `input`·`ok`·`ng`·`unknown`, `line/pallets`는 A/B 도크 상태 배열과 선택 `spare`를 보냅니다. `line/discs`·`line/counters`·`line/pallets`는 유지 메시지입니다. `spare:0`은 교체용 빈 팔레트가 없음을 확인한 값이며 필드 생략은 재고 미확인입니다.
- **팔레트 칸 점유 · H-020-R7-1.** `line/pallets.pallets[].slotStates`는 선택 문자열 배열입니다. `slots`의 칸 순서와 길이를 따르며 각 값은 `EMPTY`·`OCCUPIED`·`UNKNOWN`입니다. `slots`는 R1이 기록한 원판 번호(정수) 또는 `null`입니다. 화면 적재 수는 최신 `slotStates`의 `OCCUPIED`를 셉니다. 필드가 생략되거나 `null`이면 기존 번호 기반 표시를 씁니다. [수신·표시 규격](../../docs/협의/2026-12-08_팔레트_칸점유_표시/요청.md) · [예제 JSON](r1-r7-mqtt-examples.json)의 `linePalletsWithSlotStates`.

## WPF CAM1 수동 촬영

라인을 비우고 정지한 수동 모드에서 WPF가 `MANUAL`을 보냅니다. `args.device:"cam1"`, `args.action:"snapTest"`를 사용합니다. R1은 CAM1에 `SNAP_TEST`를 전달합니다. `ACK`는 WPF 요청 접수입니다. CAM1 촬영이 완료되면 `line/cmd/ack`의 같은 WPF `cmdId`, `status:"DONE"`에 `result.discNo`, `result.verdict`, `result.dies`를 담습니다. 판정이 NG여도 촬영과 판정에 성공하면 `DONE`입니다. 촬영 실패나 응답 시간 초과는 `ERR`로 답합니다. 놓친 결과는 `line/cmd/result/get`으로 조회할 수 있습니다. 시험 판정은 생산 수량과 MES 이력에 합산하지 않습니다. [요청·응답 예제](r1-r7-mqtt-examples.json)의 `snapTestRequest`와 `snapTestDone`을 확인합니다.

## MQTTX 첫 시험

1. [R1 실행 방법](../../line_controller/README.md#실행과-시험)에 따라 모의 R2로 기본 모드를 실행합니다.
2. MQTTX에서 `line/cmd/ack`, `line/state`, `line/link`, `line/cmd/result`를 구독합니다. 새로 구독하면 최신 상태와 연결 정보가 표시됩니다.
3. [JSON 예제](r1-r7-mqtt-examples.json)의 `runRequest`에서 `payload` 객체만 복사해 `line/cmd`로 QoS 1, Retain 끔을 지정해 발행합니다. `ACK → DONE`과 `RUNNING`을 확인합니다. 실패 예제는 모의 R2를 준비되지 않은 상태로 다시 실행해 확인합니다.
4. 같은 ID를 재전송해 `DONE`이 돌아오고 R1 콘솔의 `MAIN_RUN` 요청이 한 번인지 확인합니다. 이어서 `resultRequest`로 조회하고 R1을 종료해 `connected:false`가 들어오는지 확인합니다. 새 시험 건에는 새 ID를 사용합니다.

[7단계 신호표 v0.3](../../docs/7단계_신호표_v0.3.md) · [WPF 데이터 목록 v0.2](../../wpf_hmi/docs/WPF_데이터목록_v0.2.md)
