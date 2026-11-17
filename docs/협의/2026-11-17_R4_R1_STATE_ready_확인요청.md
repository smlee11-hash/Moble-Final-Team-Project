# R1 확인 요청: R4 정상 이송 중 STATE.ready의 의미

> 상태: 보관 · 담당: R4 김상원 · 최종 수정: 2026-11-17

작성: R4 김상원 / 2026-11-17

> 상태: **회신 수신, 설계 확인 완료**. 아래 내용은 최초 요청 당시의 기록이다.
> 현재 기준은 받은 [R1 STATE 회신](2026-11-17_R1_R4_STATE_준비상태_회신.md)이다.
> R4 시뮬레이터 반영 내역은 [STATE 반영 결과](../../robot_teach/docs/STATE_반영결과_20261117.md)를 참고한다.
> 이 문서를 새 수정 요청으로 다시 전달하지 않는다. R1 코드 적용·통합 검증은 후속 작업이다.

R4 통신 시뮬레이터를 작성하며 확인한 내용입니다. 실제 R1과 연결하기 전에
상태 응답의 의미를 맞추기 위한 요청이며, R1 코드 수정이나 PR 발행은 아직 하지 않았습니다.

## 확인이 필요한 문제

R4가 정상적으로 원판을 옮기는 중에는 대기 자세가 아닙니다. 이때 정상 작업 중임을 뜻하는
`busy`와 새 이송을 받을 준비인 `ready`를 어떻게 구분할지 확인이 필요합니다.

받은 운전설계는 STATE에서 로봇 통신, 실제 대기 자세, 그리퍼 상태, CAM3 영상 수신을
확인하도록 정하고 있습니다. R4 시뮬레이터에서는 현재 이를 보수적으로 해석해 새 작업을
받을 수 있는 대기 상태일 때만 `ready=true`로 보고합니다.

그러나 현재 R1 코드는 운전 중에도 R4의 `ready`를 계속 요구합니다. 따라서 이송 중
`ready=false`를 보고하면 정상 이송인데도 준비 불가 알람으로 이어질 가능성이 있습니다.
반대로 R4가 이를 피하려고 무조건 `ready=true`를 보내면 준비 상태의 의미가 불명확해집니다.

## 확인한 코드 근거

2026-11-17 `R1-woojihun` 브랜치 조회 기준입니다. 실물에서 재현한 결과가 아니라 코드 검토 결과입니다.

- [IntegratedLine.cs Poll](https://github.com/smlee11-hash/Moble-Final-Team-Project/blob/R1-woojihun/line_controller/Application/IntegratedLine.cs#L317): 약 2초마다 R4를 포함한 장비에 STATE? 전송.
- [IntegratedDevices.cs ReportReady](https://github.com/smlee11-hash/Moble-Final-Team-Project/blob/R1-woojihun/line_controller/Application/IntegratedDevices.cs): `body.ready`가 false면 준비 유효 기록 제거. R4의 busy/atStandby에 따른 구분은 없음.
- [IntegratedLine.cs Advance](https://github.com/smlee11-hash/Moble-Final-Team-Project/blob/R1-woojihun/line_controller/Application/IntegratedLine.cs#L206): RUNNING/DRAINING 중 R4 Ready가 없으면 알람 경로로 진입.

## 재현할 조건

1. R4가 대기 자세이고 영상이 최신인 상태에서 STATE.ready=true 보고.
2. R1이 PICK_OK 또는 PICK_NG 요청.
3. R4가 ACK 후 정상 이송 중에 다음 STATE? 수신.
4. R4가 `ready=false, busy=true, atStandby=false`로 답함.
5. R1이 정상 이송을 준비 불가/통신 오류로 취급하는지 확인.

모든 R4 관측을 가상으로 만든 현재 프로그램에서는 실제 R1 연결을 수행하지 않았습니다.

## 제안하는 의미 구분 — 합의 전 미확정

| 필드 | 제안하는 의미 |
|---|---|
| healthy | 통신·오류 상태·필요한 영상 수신 등 현재 작업을 유지할 수 있는 상태 |
| ready | 새로운 이송 요청을 받을 수 있는 상태. 대기 자세와 미해결 작업 여부 포함 |
| busy | 기존 명령을 처리 중 |
| atStandby | 실제 피드백이 대기 자세 범위에 있음 |

정상 이송 중에는 예를 들어 `healthy=true, ready=false, busy=true, atStandby=false`가 됩니다.
R1은 진행 중인 작업의 상태 유지와 새 작업 허가를 나누어 판단하는 안을 제안합니다.
실제 오류·통신 단절·미해결 위치는 정상 busy로 취급해서는 안 됩니다.

다른 안으로, R1이 기존 ready를 지속 운전 가능한 상태로 쓰고 별도의 신규 이송 가능 필드를
추가할 수도 있습니다. **R1이 의도한 ready 의미와 선호 형식을 알려주시면 R4가 맞추겠습니다.**
동작 중 미리 준비 완료를 보고하거나 상태 검사를 없애는 변경을 요청하는 것은 아닙니다.

## 합의 후 필요한 변경 범위

- R1: STATE 수신·준비 유효 기록·운전 중 감시·새 이송 요청 조건에서 합의한 의미 적용.
- R4: STATE 응답 필드와 준비 판단을 합의대로 적용. 실제 어댑터에서 모든 값은 피드백으로 산출.
- 기존 cmdId, STATE?/ACK/DONE/ERR, 도착 및 적재 확인, RELEASED/CLEAR_AUX 의미는 유지.

## 검증 기준

1. 정상 이송이 2초 이상 걸려 STATE 조회가 들어와도 불필요한 준비 불가 알람이 발생하지 않음.
2. busy 중 새 픽업은 실행하지 않음.
3. 실제 오류·영상 만료·통신 단절이면 정상 busy와 구별해 보류됨.
4. 복귀·미해결 작업 대조가 끝나기 전에는 새 작업 준비 완료로 바뀌지 않음.
5. 요청 ID가 다른 상태 응답이나 이전 세션의 오래된 응답으로 준비가 갱신되지 않음.

## 현재 처리

R1과 상의할 내용이 있습니다. 위 의미가 합의되기 전까지 실제 R1에 연결하는 실물 자동운전은
진행하지 않습니다. R4 가상 상태 머신·오류 처리·별도 sim 토픽의 MQTT 왕복 시험은 계속합니다.
현재 실행기는 운영 토픽 line/r4/*로 발행하지 않습니다.
