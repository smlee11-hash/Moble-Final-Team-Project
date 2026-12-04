# R2 고정부 통합 시험본
> 상태: 참고 · 담당: R2 김승환 · 최종 수정: 2026-12-03

기존 공급·이송 펌웨어에 실물 확인한 Timer2 서보 구동을 합친 **로컬 시험본**이다. 원본 `../R2_Feed_Serial_Test/R2_Feed_Serial_Test.ino`는 수정하지 않았다. 기준은 개인 브랜치 `R2-kimseunghwan`의 `6124bd440365f51eda4c3f989def8c96c9195764`이다.

## 실행 환경과 기존 동작

- 보드: Arduino UNO, ATmega328P, 16 MHz.
- ArduinoJson: **6.21.5 고정**. Servo 라이브러리는 사용하지 않는다.
- 이 폴더의 `R2_Gate_Integrated_Test.ino`를 열어 업로드한다. 시리얼 모니터는 **115200 baud / New Line**이다.
- 주 벨트는 Timer1, 서보는 Timer2를 사용한다. NG 벨트 D5의 Timer0 PWM 108과 `millis()` 설정은 유지했다.
- 기존 센서 극성·5 ms 필터·NG 배출 카운트, 밀대 2250 / 대기 300 / 복귀 2450 ms와 기존 `STATE?` 형식은 유지했다.
- 기존 명령의 cmdId 최대 64바이트는 그대로다. 새 시험 명령의 cmdId는 UNO RAM을 고려해 **16바이트 이하**로 제한한다.

| 서보 | 신호 핀 | 닫힘 각도 | 열림 각도 |
|---|---|---|---|
| 왼쪽 | A0 | 170° | 68° |
| 오른쪽 | A1 | 160° | 58° |

각도는 기존과 같이 25 ms마다 1°씩 바뀐다. 전체 이동은 약 2.55초이며, 시험용 안정 대기 300 ms 후 완료를 회신한다. 안정 대기 값과 `TEST_GATE_*` 명령·응답은 **R1과 합의하지 않은 임시 시험 규격**이다.

## 첫 실물 시험

R1 프로그램을 종료하고 시리얼 모니터로만 시험한다. 기동 시 기존처럼 닫힘 각도를 바로 출력하므로 먼저 원판 없이 확인한다. 기존 시험에서 확인한 서보 전원·공통 GND 배선을 유지한다.

아래 명령은 한 줄씩 보낸다. 다음 이동 명령은 이전 명령의 `DONE`을 받은 뒤 보낸다.

1. 기동 상태를 확인한다.

   ```json
   {"cmdId":"gate-state-1","cmd":"TEST_GATE_STATE"}
   ```

   `state: "UNKNOWN"`, `left: 170`, `right: 160`, `positionConfirmed: false`가 기준이다. 기동 각도를 출력했다는 이유만으로 닫힘을 확인했다고 처리하지 않는다.

2. 고정부를 연다.

   ```json
   {"cmdId":"gate-open-1","cmd":"TEST_GATE_OPEN"}
   ```

   `ACK` 후 약 2.85초 뒤 `DONE`, `state: "OPEN_ESTIMATED"`가 나온다. 두 팔이 실제로 열렸는지 확인한다.

3. NG 벨트를 잠시 돌린 뒤 정지한다.

   ```json
   {"cmdId":"ng-run-1","cmd":"AUX_RUN"}
   ```

   ```json
   {"cmdId":"ng-stop-1","cmd":"AUX_STOP"}
   ```

4. NG 벨트 정지를 확인한 후 닫힘·열림을 확인한다.

   ```json
   {"cmdId":"gate-close-1","cmd":"TEST_GATE_CLOSE"}
   ```

   ```json
   {"cmdId":"gate-open-2","cmd":"TEST_GATE_OPEN"}
   ```

5. 기존 상태 조회와 NG 원판 1개 통과 시험을 확인한다. 통과 전후 `ngExitCount`가 정확히 1 증가하고, 밀대·주 벨트 시험에서도 기존 동작이 유지되는지 확인한다.

   ```json
   {"cmdId":"r2-state-1","cmd":"STATE?"}
   ```

## 시험 명령의 동작

| 명령 | 동작 |
|---|---|
| `TEST_GATE_OPEN` | NG 벨트 정지 상태에서 열기. 완료 후 `OPEN_ESTIMATED` |
| `TEST_GATE_CLOSE` | NG 벨트 정지 상태에서 닫기. 완료 후 `CLOSED_ESTIMATED` |
| `TEST_GATE_HOLD` | NG 벨트를 정지하고 마지막 지시 각도 유지. 서보 전원·펄스는 유지하며 상태는 `HELD_UNKNOWN` |
| `TEST_GATE_STATE` | 고정부 시험 상태·지시 각도 조회. 기존 `STATE?`와 분리 |

이동 중 멈추려면 다음 명령을 보낸다. 진행 중인 이동에는 `ERR / TEST_CANCELLED`, HOLD에는 `ACK / DONE`을 회신한다.

```json
{"cmdId":"gate-hold-1","cmd":"TEST_GATE_HOLD"}
```

**이 시험본의 추가 조건:**

- `AUX_RUN`은 `OPEN_ESTIMATED`일 때만 가능하다. 기동 직후·닫힘·이동 중·HOLD 후에는 `TEST_GATE_NOT_OPEN`으로 거부한다. HOLD 후에는 새 cmdId로 다시 열어야 한다.
- NG 벨트가 돌 때 열기·닫기를 요청하면 `TEST_AUX_RUNNING`으로 거부한다. 먼저 `AUX_STOP`을 보낸다.
- 이동 중 다른 이동 요청은 `TEST_GATE_BUSY`로 거부한다. 주 벨트·센서·기존 밀대 상태 처리는 계속된다.
- 마지막 열기·닫기 명령 하나의 cmdId만 기억한다. 같은 cmdId 재요청은 재이동하지 않으며, 같은 ID로 반대 방향을 요청하면 `CMD_ID_CONFLICT`이다. 새 동작에는 새 ID를 쓴다. 전원 재시작 시 기록은 사라진다.
- `DONE`은 지시 각도와 시험 대기 시간이 끝났다는 의미다. 위치 센서가 없으므로 실제 위치를 확인한 값이 아니며 `positionConfirmed`는 항상 `false`다.

## 검증과 남은 일

- 설치된 AVR GCC와 Arduino 코어를 직접 사용한 UNO 컴파일·링크 통과. Timer1과 Timer2 인터럽트가 각각 연결됨을 확인했다. Arduino CLI 전체 빌드는 설치 경로 접근 제한으로 실행하지 못했으므로, Arduino IDE의 전처리·전체 빌드와 업로드는 아직 확인 전이다.
- ArduinoJson 6.21.5 기준 flash 18,180바이트, 정적 RAM 1,546바이트. 동적 스택 사용량과 실물 안정성은 통합 시험으로 확인해야 한다.
- 기존 공급·이송/NG 시리얼 시험 및 고장 해제 시험은 기준 코드와 통합 시험본 모두 모의 장치에서 통과했다. 고정부 이동 중 반복 상태 조회·센서 통과·기존 FEED 진행도 확인했다.
- 새 고정부 명령, NG 벨트 동작 조건, HOLD/취소, 중복 ID, 기존 STATE 형식 및 PWM 유지 시험이 모의 장치에서 통과했다.
- Timer2 단독 서보 동작은 사용자가 실물에서 기존과 동일하게 동작함을 확인했다. **이 통합 시험본의 동시 구동은 아직 실물 확인 전**이다.
- R1 연동 명령·상태·시간 제한과 마킹 순서는 담당자 협의 후 반영한다. 커밋·푸시·PR·병합은 수행하지 않았다.
