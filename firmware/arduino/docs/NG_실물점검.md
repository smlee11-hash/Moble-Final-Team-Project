# R2 NG 원판 시험 전 점검

> 상태: 참고 · 담당: R2 김승환 · 최종 수정: 2026-12-01

## 현재 확인한 범위

- 사용자 실물 확인: 보조 벨트 시작 IR은 D10, NG 출구 IR은 D12에 연결됨. 이후 사용자가 **D12는 원판을 치우면 HIGH**라고 정정했다. 두 센서 모두 감지 HIGH로 기록했던 D12 부분은 잘못된 해석이었다. D10은 감지 HIGH를 유지하고 D12 자동 코드와 출구 단독 시험본은 감지 LOW로 수정했다. 후속 실물 시험에서 D12 비움·한 번 감지와 해제에 따른 횟수 1 증가, D10 점유 상태의 true→false를 확인했다.
- 코드: `R2_Feed_Serial_Test`에 `AUX_RUN`과 NG 상태 필드를 추가했다. 기준 필드와 타입은 [R1 R2Reply](../../../line_controller/Application/Ports/R2Reply.cs)를 따른다.
- 이전 실물 결과: NG 모터 소리만 나고 벨트가 움직이지 않았다(R2-04). 12/1 자동 코드의 `AUX_RUN`·`AUX_STOP` 시험에서 사용자가 실제 가동·정지를 확인했다. 이번 시험에서는 현상이 재현되지 않았으며, 과거 원인은 미확인이다. ACK/DONE 원문과 STATE의 auxPulseOutput true→false는 후속 사용자 로그로 확인했다. 원판 이송·배출은 후속 확인이다.
- 터미널의 GitHub HTTPS 연결은 실패했으나 GitHub Desktop Fetch로 최신 원격 상태를 확인했다. 변경 전 R2 HEAD는 origin/main과 같았다. 커밋·Push와 PR 검사 결과는 원격 이력에서 별도로 확인한다.

## 1. 센서 극성부터 확인

1. 모터 외부 전원을 끄고 [R2_NG_Sensors_Only_Test](../R2_NG_Sensors_Only_Test/R2_NG_Sensors_Only_Test.ino)를 UNO에 올린다. 이 코드는 주 벨트·보조 벨트·밀대 출력을 정지로 두고 센서 원시값만 출력한다.
2. 시리얼 모니터를 **115200 baud**로 연다. 두 센서를 비운 상태의 `D10=... D12=...`를 기록한다.
3. D10 감지 위치에 원판 한 장을 놓고 값을 기록한 뒤 제거한다. D12도 같은 순서로 확인한다. 각 센서에서 비움→감지→비움의 값이 반대로 바뀌는지 본다.
4. 자동 스케치 위쪽 `AUX_LOAD_DETECTED_LEVEL`과 `NG_EXIT_DETECTED_LEVEL`을 **각각 원판이 있을 때의 값**으로 맞춘다. 현재 D10은 HIGH, D12는 원판 제거 HIGH라는 사용자 정정에 따라 LOW다. D12 원판 감지 LOW를 재대조한다. 센서를 교체하거나 배선을 바꾸면 이 절차를 다시 수행한다.
5. 자동 실행본을 다시 업로드하고 모터 전원을 끈 상태에서 `STATE?`를 대조한다. 센서 점검 스케치는 USB JSON 명령을 받지 않는다.

12/1 실물 확인 기록(센서 점검본, 사용자 확인):

```text
D10 시작 IR: 비움=LOW / 원판 있음=HIGH / 제거 후=LOW
D12 출구 IR: 제거 후=HIGH (사용자 정정) / 원판 있음=LOW 예상, 재대조 필요
```

## 2. 자동 코드의 응답 확인

R1과 시리얼 모니터가 같은 COM 포트를 동시에 열지 않게 한다. 시리얼 모니터를 사용하면 **115200 baud / New Line**에서 JSON을 한 줄씩 전송한다. 다시 COM 포트를 열면 UNO가 재시작될 수 있다.

```json
{"cmdId":"ng-state-1","cmd":"STATE?"}
```

| 필드 | 타입·의미 | 실물 대조 |
|---|---|---|
| `auxPulseOutput` | bool, D5·D6 중 구동 입력이 HIGH이면 true | 드라이버 입력 출력 상태이며 회전 검출 센서가 아님 |
| `auxLoadOccupied` | bool, D10이 설정된 감지 레벨이면 true | 시작 위치 비움 false → 원판 있음 true → 제거 false |
| `ngExitBlocked` | bool, D12가 설정된 감지 레벨이면 true | 출구 비움 false → 원판 있음 true → 제거 false |
| `ngExitCount` | 정수, D12 감지→해제의 누적 횟수 | 가리고 있는 동안 유지, 해제 뒤 1 증가. 같은 STATE 반복 조회로 증가하지 않음 |

센서 안정화 시간은 5 ms다. 횟수는 부팅 시 0이며 AUX 시작·정지와 레시피 적용으로 초기화하지 않는다. 부팅 때 이미 출구를 가린 물체는 그 물체를 치우는 것만으로 횟수를 올리지 않는다. 이후 새 감지→해제를 한 번 통과로 센다. 출구 센서의 수동 점검을 끝낸 후 R1에서 해당 원판의 배출 직전 기준 횟수를 새로 읽어야 한다.

## 3. 보조 벨트 R2-04 확인

센서 감지와 별개로 실제 벨트가 움직이는지 확인해야 한다. 원판 없이 구동부에서 손을 뗀 상태에서 짧게 시험한다. 소리만 나거나 멈춘 상태라면 즉시 `AUX_STOP`을 보내고 외부 전원을 끈다.

```json
{"cmdId":"aux-run-1","cmd":"AUX_RUN"}
{"cmdId":"aux-state-1","cmd":"STATE?"}
{"cmdId":"aux-stop-1","cmd":"AUX_STOP"}
```

- 가동: `ACK` → `DONE`의 `belt:"AUX"`, `pulseOutput:true`. D5 HIGH·D6 LOW이고 STATE의 `auxPulseOutput:true`인지 확인한다.
- 정지: `ACK` → `DONE`의 `belt:"AUX"`, `pulseOutput:false`. D5·D6 LOW와 실제 벨트 정지를 확인한다.
- 보조 벨트 가동 중 레시피 적용은 `BELT_RUNNING`으로 거절된다. 주 벨트와 보조 벨트의 시작·정지는 독립적이다.
- 출력은 정상인데 벨트가 안 움직이면 전원을 끈 뒤 D5→A-1A, D6→A-1B, UNO·드라이버 공통 GND와 모터 두 선의 연결을 확인한다. 현재 배선 기준은 [README](../README.md#배선)를 따른다.
- 모터·드라이버 모델과 정격, 전원 정격·전류 한계, 벨트·롤러 걸림을 확인한다. 계측이 가능하면 짧은 가동 중 드라이버 전원과 모터 양단의 DC 전압을 측정한다. 전원이 크게 떨어지는지, 모터 양단에 전압이 나오는지에 따라 전원·배선·드라이버와 모터·기구 문제를 좁힌다. 원인이 확인되기 전 전압을 임의로 높이지 않는다.

## 4. R1·R4와 한 장 NG 흐름 대조

1. R4의 NG 놓는 위치가 D10 감지 위치와 맞고, 놓기 전 `auxLoadOccupied:false`, 놓은 뒤 true인지 확인한다.
2. R4 받침 비움 확인·로봇 이탈 후 R1이 `AUX_RUN`을 보낸다. 이동에 따른 D10 해제를 확인한다.
3. 마킹 위치 도착 후 R1이 보조 벨트를 정지하고 R5가 마킹한다.
4. 펜 이탈 후 R1이 다시 배출을 시작한다. R1이 읽은 기준값 대비 `ngExitCount`가 정확히 1 증가하고 `ngExitBlocked:false`인지 대조한다.

R4의 NG 받침 비움 처리, R5의 CAM2 실물 마킹, R1 전체 NG 모의 흐름은 각 담당의 확인 범위다. 이 R2 코드 시험으로 완료 처리하지 않는다.

## 코드 검증

- 자동 실행본과 센서 점검본: 설치된 AVR GCC 7.3.0 및 Arduino AVR 1.8.8 코어로 ATmega328P/16 MHz UNO 컴파일·링크 통과. 기존 코어 아카이브를 사용했다. 기본 Arduino CLI는 데이터 폴더 접근 오류로 실행하지 못했다.
- 자동 실행본 프로그램 14,644 bytes, 전역 RAM 1,492 bytes. STATE의 최대 19개 필드를 수용하고, 요청 문서가 반환된 뒤 응답 문서를 생성하여 두 JSON 풀이 스택에 동시에 남지 않도록 했다.
- [NG USB 모의 시험](../tests/r2_ng_serial_test.cpp): AUX ACK/DONE·주/보조 출력 독립·실제 핀 읽기·D10 감지·D12 5 ms 필터·초기 점유·반복 통과·최대 길이 ID 포함 19필드 STATE·연속 조회 중 공급 완료를 확인했다.
- 기존 공급 오류 해제 시험: 최근 4건 재응답·오래된 요청 교체·7회 복구 시험 통과.
- D12 원판 제거 HIGH를 사용자 정정으로 반영했다. 감지 LOW 수정본 업로드 안내 후 사용자 실물 `ng-check-3` 응답에서 `auxLoadOccupied:false`, `ngExitBlocked:false`, `ngExitCount:0`, 모든 모터 출력 OFF, `fault:null`을 확인했다. 이후 `ng-check-4`에서 수동 한 번 감지·해제 뒤 횟수 1 증가와 출구 비움을 확인했다([진행기록](진행기록.md)). 보조 벨트 실제 가동·정지는 사용자 보고로 확인했다. 후속 로그에서 AUX ACK/DONE, STATE의 auxPulseOutput true→false, D10 원판 점유 true→false까지 확인했다. D12 원판 감지 시 원시값·원판 이송·R1→R4→R5 전체 NG 흐름은 실물 확인이 남아 있다. 이전 자동 코드 응답에서 `ngExitCount` 0→28과 `ngExitBlocked:true`를 관찰했으나 실제 통과 횟수와 대조하지 않았으므로 센서 고장이나 신호 흔들림으로 확정하지 않는다.
