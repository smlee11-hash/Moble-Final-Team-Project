# R2 버튼 정지·LCD 통합 구현과 검증

> 상태: 참고 · 담당: R2 김승환 · 최종 수정: 2026-12-09

`R2_Feed_Serial_Test`의 구현·검증 기록이다. #153 제출 뒤 12월 8일 UNO 업로드와 버튼·LCD 실물 단독 시험을 진행했다. LCD 네 가지 표시를 사용자가 확인했다. 이후 버튼 입력 안정화 수정본 업로드와 실물 3회 반복 시험에서 눌림당 토큰 1회 증가·해제 시 유지·잠금 및 출력 OFF를 확인했다. 결과는 [진행기록](진행기록.md#2026-12-08)을 따른다. 실제 구동 중 정지·전체 라인 검증은 남았다. 기준은 R1 PR #147의 `2cc299c` H-018 및 H-012 후속 회신이다. 다른 담당 코드를 병합하거나 수정하지 않았다.

## 동작과 연결

- 측정한 NC 접점 한 쌍: **UNO A2–GND**, `INPUT_PULLUP`. 해제 LOW·눌림/회로 열림 HIGH. A4/A5는 LCD 전용으로 유지한다.
- **부팅은 버튼 해제 여부와 관계없이 정지 잠금**이다. 센서·USB 조회는 가능하지만 승인된 `SOFTWARE_STOP_RESET` 전에는 이동을 받지 않는다. RESET은 출력을 켜지 않는다.
- 눌림/IRQ는 즉시 정지하며 같은 눌림의 반복 IRQ는 토큰을 다시 발급하지 않는다. 해제 LOW가 50 ms 유지된 뒤 다음 눌림을 새 정지 건으로 받는다. 이 안정화 중에는 눌림으로 보고 RESET을 거부한다. 해제 직전 입력/IRQ도 다시 확인한다.
- A2 상승의 ATmega328P pin-change ISR은 주 벨트 펄스·보조 벨트 PWM·밀대 출력만 먼저 끄고 플래그를 남긴다. ISR 안에서 USB·I²C·EEPROM은 처리하지 않는다. 일반 루프/USB 송신 대기에서 공급·밀대 복귀·고정부 이동을 취소하고 잠금·알림을 처리한다. 고정부는 마지막 서보 지령을 유지하며 중단된 위치는 UNKNOWN이다.
- 이동을 시작하는 출력 경로와 서보 목표 갱신에도 잠금·입력 검사를 넣었다. 입력 변화와 명령 처리가 교차해도 눌린 상태에서 새 출력을 켜지 않게 한다.
- R1의 `STOP_BUTTON`, 일반 STATE의 `stop:0/1/2`, `SOFTWARE_STOP_STATE?`, `SOFTWARE_STOP`, `SOFTWARE_STOP_RESET`을 반영했다. 일반 명령명 한도는 16→20자로 늘렸다. 잠금 중 조회·출력 정지·검증된 RESET·LCD CLEAR를 허용하며 가동·공급·복귀·고정부 이동은 STOP_LOCKED로 거부한다.
- `stopToken`은 검증한 EEPROM 부팅 세대와 부팅 내 정지 순번으로 만든다. 새 눌림·해제 후 새 정지에서 토큰이 바뀐다. 저장 검증 실패나 순번 소진은 잠금 유지·RESET 거부이며, 이전 토큰으로 현재 잠금을 풀 수 없다. 부팅 세대가 미확인이면 세대 0을 사용하고 RESET을 허용하지 않는다.

## LCD

- 화면과 통신 모두 기존 문구 OK·NG·UNKNOWN을 유지한다. 중앙 두 줄에 크게 표시하고 위아래 행은 비운다. UNKNOWN은 같은 폭·획의 5×7 대문자를 세로 두 배(14도트)로 중앙 13칸에 표시한다. N의 대각선은 두 줄에 걸쳐 이어지고 K·W도 기본 대문자 골격을 사용한다. flash 글꼴·CGRAM 8개를 사용하며 글꼴 등록 8회·커서 이동 4회·문자 쓰기 80회를 일반 루프에 나눠 처리한다. CLEAR는 기존처럼 비운다. 최종 OK·NG·UNKNOWN 모양은 사용자가 실물 확인했다.
- 사용자 설치·단독 확인한 **hd44780 1.3.2**, 주소 **0x3F**, **20×4**를 사용한다. ArduinoJson은 **6.21.5**를 유지한다. CI에 hd44780의 같은 버전 설치와 새 호스트 시험을 추가했다.
- R1 #156의 LCD_SESSION?로 식별값을 받고 cmdId·cmd·lcdSessionId·displaySeq·state의 5필드 LCD_DISPLAY를 보낸다. 발급은 화면을 바꾸지 않으며 최신 미사용 세션의 0·CLEAR 완료 뒤 활성화한다. 이후 활성 세션의 증가 순번만 적용하고 이전 세션 요청은 거부한다. ACK는 접수, DONE은 I²C 갱신 완료이며 실제 액정 영상 확인을 뜻하지 않는다.
- I²C는 2 ms timeout을 사용하며 일반 갱신은 루프 한 번에 한 문자로 나눈다. 초기 주소/배선 자동 감지는 라이브러리를 사용한다. 이 호출의 foreground 대기 중에도 A2 ISR은 모터 출력을 끌 수 있다. Wire·ISR을 포함한 지연은 실물에서 다시 측정해야 한다.
- 같은 초기화 ID와 최신 표시 ID를 각각 보관한다. 같은 ID·같은 내용은 보관 결과만 반환하고 다시 쓰지 않는다. 같은 ID의 다른 내용은 CMD_ID_CONFLICT, 낮거나 같은 순번의 다른 요청은 INVALID_REQUEST다. 새 높은 순번이 진행 중 표시를 대체하면 이전 요청은 LCD_SUPERSEDED다. 초기화와 최신 1건을 제외한 무제한 이력 보관은 지원하지 않는다.
- 유효한 STATE?가 7초 끊기면 표시 비움을 시도한다. 통신이 만료된 새 판정은 LCD_QUERY_EXPIRED다. 정지 중 새 판정은 STOP_LOCKED, I²C 오류는 LCD_IO_ERROR다. 물리 버스가 고장 나면 화면 비움도 보장할 수 없다. 이 오류들은 R1의 기존 LCD 미확인 로그로 처리할 진단용 reason이다.
- **USB 재연결을 R1 #156 세션 규격으로 구현했다.** 이전 세션·부팅의 요청은 LCD_SESSION_UNCONFIRMED이며 기존 4필드 명령은 INVALID_REQUEST다. 새 발급이 진행 중 초기화를 대체하면 LCD_SUPERSEDED로 종료한다. 초기화 실패는 활성 세션을 바꾸지 않는다. 발급 번호는 재사용하지 않고 65,535 소진 또는 부팅 기록 미확인은 새 발급을 거부한다. 수정본 업로드 뒤 UNO 전원을 유지한 포트 닫기/재열기 시험에서 새 세션 NG·이전 요청 거부·초기화 재전송 뒤 화면 유지를 확인했다. 36개 요청은 모두 1.5초 이내, 최대 243 ms였다. 케이블 탈착·UNO 재부팅·R1 실행본 연동은 별도 시험이다.

## 메모리와 EEPROM

초기 통합본의 정적 RAM 1,747바이트에서는 AVR 실행 모형의 스택이 정적 영역을 침범해 JSON 오류가 났다. 이 상태로는 제출하지 않는다. 기존 CLEAR_FEED_FAULT의 4개 ID와 LCD 초기화 ID를 EEPROM으로 옮기고, 서로 다른 명령의 문자열·숫자 파싱 임시값을 각각 한 필드로 공유하며, 토큰 숫자 변환에 printf를 사용하지 않도록 줄였다.

| EEPROM 위치 | 용도 | 기록 시점 |
|---|---|---|
| 0 | 기존 밀대 복귀 중단 표식 | 기존 동작 유지 |
| 8~25 | 두 개의 검증된 부팅 세대 슬롯 | 부팅당 1회 |
| 32~96 | 활성 LCD 세션의 초기화 ID | 새 세션 CLEAR 성공 시 기록·검증 |
| 256~515 | CLEAR_FEED_FAULT 최근 4개 ID | 새 오류 해제 요청 |

오류 해제 결과 포인터와 ID 유효 비트는 RAM에 있어 재부팅 뒤 오래된 결과를 재사용하지 않는다. 주기 STATE?나 매 표시 요청마다 EEPROM을 쓰지 않는다. 쓰기 뒤 읽어 확인하며 실패하면 정상 완료로 처리하지 않는다. 한 바이트를 쓸 때마다 센서·공급·복귀·고정부·정지를 처리해 긴 ID 저장이 기존 동작 시간을 통째로 막지 않게 했다. 호스트에서 3.4 ms/바이트 지연을 주입해도 밀기 종료가 기존 2.25초+10 ms 이내임을 검사했다. 보관 건수·같은 ID 재요청·오래된 결과 퇴출 규칙도 기존 시험으로 확인했다.

## 확인 결과 · 소프트웨어 시험

| 항목 | 결과 |
|---|---|
| AVR 네이티브 UNO 빌드 | flash 30,458 B / 정적 RAM 1,410 B (UNKNOWN 대문자 골격 수정본) |
| 기존·새 호스트 시험 | 버튼/LCD, 고정부, NG, 응답 경계, 공급 오류 해제, 밀대 복귀, 수동 밀대 7개 실행본 통과 |
| STATE 최대 길이 | 1,275개 경계 조합에서 최대 LF 포함 1,018 B, 보수적 상한 1,019 B ≤ R1 1,024 B |
| AVR 명령 실행 모형 | 약 16.30초·155,021,043개 명령·UART 90개 응답 |
| 최저 스택/정적 영역 여유 | SP와 SRAM 카나리 모두 268 B |
| I²C 무응답 중 A2 입력 → 모터 출력 차단 | 모형에서 약 6.56 μs. 물리 모터 정지 시간이나 전체 라인 정지 시간 아님 |
| 부팅 서보 자동 출력 | 없음 |
| 첫 OPEN 펄스 | 왼쪽 약 2,291~2,295 μs, 오른쪽 약 2,193 μs |

Timer2의 짧은 마지막 구간에서 compare 시각이 이미 지난 경우 다음 한 바퀴(128 μs)를 기다리던 동작을 보완했다. 기존 온도·전원·기구 영향을 확인한 것은 아니며, 모형의 첫 OPEN 허용 범위는 목표±20 μs로 검사한다. 이 범위는 모형 회귀 기준이며 실물 위치 허용 오차·안전 등급이 아니다.

Arduino CLI는 로컬 sandbox에서 설치 경로 접근/도구 초기화가 거부돼 완료되지 않았다. 로컬 빌드는 설치된 Arduino AVR 1.8.8·AVR GCC 7.3.0-atmel3.6.1-arduino7, 동일 core.a와 Wire/hd44780 소스를 직접 컴파일·링크했다. ArduinoJson 6.21.5와 hd44780 1.3.2를 파일로 확인했다. GitHub의 Arduino CLI 빌드 결과는 제출 PR의 자동 검사에서 확인한다.

## 재현

기존 CI R2 호스트 시험과 같은 Arduino mock·ArduinoJson 헤더로 `r2_stop_lcd_test.cpp`를 컴파일한다. 기존 시험의 부팅 fixture는 생산 RESET 처리 함수를 통해 명시적으로 잠금을 해제한 뒤 모터 회귀 시험을 시작한다. 새 시험은 부팅 잠금을 해제하기 전부터 검사한다.

```sh
arduino-cli lib install ArduinoJson@6.21.5
arduino-cli lib install hd44780@1.3.2
arduino-cli compile --fqbn arduino:avr:uno firmware/arduino/R2_Feed_Serial_Test
g++ -std=c++17 -DR2_CLAMP_HOST_TEST -I tests/merge_readiness/arduino \
  -isystem "$ARDUINOJSON_SRC" firmware/arduino/tests/r2_stop_lcd_test.cpp -o "$TMPDIR/r2-stop-lcd"
"$TMPDIR/r2-stop-lcd"
# avr8js 0.21.1과 avr-nm을 사용. AVR8JS_MODULE/AVR_NM으로 외부 도구 경로 지정 가능.
node firmware/arduino/tests/r2_stop_avr_runtime_check.mjs /path/to/firmware.elf /path/to/firmware.bin
```

AVR 모형은 GPIO·Timer0/1/2·UART와 단순 EEPROM 읽기/쓰기 adapter를 사용하며 I²C 정상 표시를 재현하지 않는다. I²C 무응답/timeout 중 정지 경로를 검사했다. EEPROM 물리 쓰기 시간·수명·전원 강하와 중단 쓰기, 정상 LCD 자동 배선 감지의 실물 지연, 펜/원판 기구 안전은 검증 범위 밖이다.

## 실물 확인 순서 · 12월 8일 단독 시험 결과는 진행기록 참조

1. 모터 외부 전원을 끄고 통합 펌웨어를 업로드한다. Serial Monitor는 115200 baud·New Line으로 사용한다. 단독 버튼 시험 스케치를 자동 실행본으로 오인하지 않는다.
2. 부팅 STOP_BUTTON 알림 또는 `{"cmdId":"q1","cmd":"SOFTWARE_STOP_STATE?"}`로 stopPressed/stopLocked/stopToken과 출력 OFF를 확인한다. 버튼을 풀어도 stopLocked:true가 유지돼야 한다.
3. 현장 확인 뒤 방금 받은 토큰으로 `{"cmdId":"u1","cmd":"SOFTWARE_STOP_RESET","stopToken":"실제 토큰"}`을 보낸다. ACK→DONE, stopPressed:false·stopLocked:false와 출력 OFF를 확인한다. 예시 문자열을 실제 토큰 대신 보내지 않는다.
4. `{"cmdId":"lcd-session","cmd":"LCD_SESSION?"}`의 lcdSessionId를 받는다. STATE?를 보내고 `{"cmdId":"lcd-init","cmd":"LCD_DISPLAY","lcdSessionId":"발급받은 실제 값","displaySeq":0,"state":"CLEAR"}`의 DONE을 확인한다. 이후 같은 식별값·순번 1~4로 OK→NG→UNKNOWN→CLEAR를 대조한다. 수동 시험 중에도 7초마다 유효한 STATE?가 필요하다.
5. 출력 전원 OFF 상태에서 버튼 눌림/해제, 낡은 토큰 RESET 거부, 중복/역순 표시, 조회 중단, USB/UNO 재시작을 확인한다. LCD/버튼 단독 성공 뒤에만 모터 출력 시험으로 넘어간다.
6. R1 #147, R4·R5 실제 정지/잠금, R7 복구 표시·별도 운전 시작과 R6 인계 경계가 준비된 뒤 장치별 및 전체 라인 정지·복구를 확인한다. 사람 보호용 하드웨어 비상정지 검증을 뜻하지 않는다.
