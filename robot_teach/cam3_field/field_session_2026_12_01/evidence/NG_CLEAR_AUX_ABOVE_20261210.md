# NG ABOVE 도착 후 CLEAR_AUX 발행

> 상태: 참고 · 담당: R4 김상원 · 최종 수정: 2026-12-10

## 적용 동작

기존 NG PLACE/ABOVE 티칭을 그대로 사용한다. 순서는 `NG PLACE → 집게 개방 확인 → RELEASED → NG ABOVE 도착 확인 → CLEAR_AUX → CENTER 복귀·정지 확인 → DONE`이다.

2026-12-10 작업자가 저장된 NG ABOVE 및 해당 자세에서 CENTER로 복귀하는 두 구간 모두 움직이는 NG 벨트·고정부·웨이퍼와 간섭하지 않음을 확인하고 해당 자세 기준 적용을 지시했다. 별도의 좌표·속도·고정 대기시간은 추가하지 않았다. R1/R2와 실제 벨트를 움직이며 신호 시각을 대조하는 후속 시험은 별도로 남긴다.

## 코드와 상태

- `runtime/r4_auto_cycle_pallet.py`: `place_ng()`가 PLACE에서 집게 개방 확인 후 기존 내려놓음 콜백을 실행한다. NG ABOVE 복귀는 기존 `move()`의 관절 허용 오차·정지 피드백·연속 도착 확인을 그대로 거친다. 도착 후 정지/연결 감시를 확인하고 이탈 콜백을 실행한 다음 CENTER로 계속 이동한다.
- Pi 작업 루프는 원래 NG 픽업 ID를 보존한다. NG 놓기 요청 ID도 일치해야 하며, `NG_RELEASED`, `NG_ABOVE_REACHED`, 최종 `AT_CENTER`를 같은 ID로 PC에 전달한다. `NG_ABOVE_REACHED`는 Pi→PC 내부 이벤트이며 새 MQTT 메시지가 아니다.
- `runtime/r1_session.py`: RELEASED를 처리한 같은 NG 요청의 `NG_ABOVE_REACHED`에서만 기존 `CLEAR_AUX`를 발행한다. 작업은 `RETURNING`으로 유지하며 `busy:true`와 원래 `activeCmdId`를 유지한다. CENTER 도착·정지 이벤트가 확인되어야 작업을 종료하고 `DONE`을 보낸다.
- 결과 조회는 이탈 후에도 `targetStatus:RUNNING`, `released:true`, `clearAux:true`를 보존한다. 복귀 중 실패하면 `ERR`로 남기며 이탈 사실을 지우거나 DONE으로 바꾸지 않는다.
- 다른 ID·ID 누락·이전 작업·수동 복귀·정지 잠금·오류·브로커 단절/세대 변경은 이탈 허가로 사용하지 않는다. 중복 이벤트는 CLEAR_AUX와 이동을 반복하지 않는다. RELEASED나 이탈 확인 없이 CENTER만 받은 경우에도 CLEAR_AUX/DONE을 합성하지 않는다.

## 기존 규격과 시험 범위

R1의 `line/r4/event`에 보내는 `RELEASED`, `CLEAR_AUX`와 원래 `cmdId` 형식, 발행 정책을 유지한다. `DONE`은 기존 응답 형식이다. R1 코드·구동 조건·H-022 PICK ABOVE 신호·12-01-12 티칭과 경로 확인 파일은 변경하지 않는다.

모의 시험에서는 실제 NG 경로 함수의 콜백 순서, 이탈 전 도착 실패/정지, 같은 ID와 중복, 복귀 중 busy와 결과 조회, 복귀 실패 후 늦은 CENTER, 기존 OK 적재·정지·수동 명령을 확인했다. 관련 시험 83개, 전체 248개 및 2880개 하위 시험이 통과했다. PC 실행본에 반영 후 재시작하며, Pi는 다음 G 초기화 때 같은 변경 소스를 전달받는다.

실물 완료 기준은 R4의 NG ABOVE 도착과 CLEAR_AUX 발행, R1 수신/AUX_RUN, R2 벨트 시작, CENTER/DONE을 실제 로그와 영상으로 대조하는 것이다. 작업자의 비간섭 확인과 모의 시험만으로 이 R1/R2 연동 시간 검증까지 통과했다고 기록하지 않는다.

후속 R4 실물 로그에는 21:53:22, 21:55:12, 21:56:17, 21:57:23, 21:58:20(KST)에 `basis:NG_ABOVE`, 원래 cmdId, `busy:true`로 CLEAR_AUX를 발행한 기록이 5건 있다. R1 수신 및 R2 벨트 시작 시각을 별도로 확보한 것은 아니므로 완전한 교차 장비 시간 검증과 구분한다. 마지막 21:59 정지는 이후 원판의 PICK 닫기 전 집게 응답 101 범위 거절이며 NG 이탈 신호 실패가 아니다.
