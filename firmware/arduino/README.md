# 공급·이송 아두이노 펌웨어

> 상태: 참고 · 담당: R2 김승환 · 최종 수정: 2026-12-01

Arduino UNO로 주 컨베이어와 밀대를 수동 점검하고, R1에서 USB를 통해 상태 조회·주/보조 벨트 가동 및 정지·한 장 공급과 NG 센서를 시험합니다.

## 실행할 코드

| 스케치 | 용도 |
|---|---|
| [R2_Main_Speed_MmS_Test](R2_Main_Speed_MmS_Test/R2_Main_Speed_MmS_Test.ino) | 수동 통합 시험. 목표 속도 10~60 mm/s 입력과 밀대 자동 왕복 |
| [R2_Feed_Serial_Test](R2_Feed_Serial_Test/R2_Feed_Serial_Test.ino) | R1 한 장 자동 실행본. `STATE?`, `APPLY_RECIPE`, `FEED`, 주 벨트 가동과 양쪽 벨트 정지 |
| [R2_NG_Exit_IR_Test](R2_NG_Exit_IR_Test/R2_NG_Exit_IR_Test.ino) | NG 수거함 입구 D12 감지·해제와 통과 횟수 점검 |
| [R2_NG_Sensors_Only_Test](R2_NG_Sensors_Only_Test/R2_NG_Sensors_Only_Test.ino) | 모터 출력을 끄고 NG 시작 D10·출구 D12의 원시 HIGH/LOW 동시 확인 |
| [R2_D7_Sensor_Only_Test](R2_D7_Sensor_Only_Test/R2_D7_Sensor_Only_Test.ino) | CAM1 암실 입구 D7 단독 점검 |
| [R2_Actuator_Time_Test](R2_Actuator_Time_Test/R2_Actuator_Time_Test.ino) | 밀대 자리 보정. `t100` 설정 후 `r`을 보내면 0.1초 당김 |

스케치는 각 폴더에서 따로 엽니다. D8을 연결했던 시기의 센서 점검·계측 코드와 이전 주 벨트·밀대 단독 스케치는 [진행기록](docs/진행기록.md)의 시험 이력을 재현하는 데 사용합니다.

R1의 USB JSON 명령을 받으려면 `R2_Feed_Serial_Test`를 업로드해야 합니다. 수동 시험 스케치는 JSON `STATE?`에 `Input too long`·`ALL STOP` 등으로 응답할 수 있어 R1 연결 확인에 사용할 수 없습니다.

## 배선

전원과 USB를 분리한 상태에서 연결합니다. UNO는 USB로 전원을 공급합니다.

| 장치 | 단자 | 연결 |
|---|---|---|
| 주 컨베이어 스텝 드라이버 | PUL− / DIR− | UNO D2 / D3 |
| 주 컨베이어 스텝 드라이버 | PUL+ / DIR+ | UNO 5V |
| 주 컨베이어 스텝 드라이버 | VCC / GND | 주 벨트 외부 12V 전원의 + / −. ENA+·ENA−는 비워 둠 |
| 액추에이터 L298N | IN1 / IN2 | UNO D9 / D11 |
| 액추에이터 L298N | OUT1 / OUT2 | 액추에이터 두 선 |
| 액추에이터 L298N | 12V(VIN) / GND | 밀대 외부 12V 전원의 + / −. UNO GND와 공통 연결, ENA 점퍼 유지 |
| 공급 출구 IR (HW-201) | OUT / VCC / GND | UNO D4 / 5V / GND. 감지 시 LOW |
| CAM1 암실 입구 IR (HW-201) | OUT / VCC / GND | UNO D7 / 5V / GND. 감지 시 LOW |
| NG 모터 드라이버 | A-1A / A-1B | UNO D5 / D6 |
| NG 모터 드라이버 | VCC / GND | NG 외부 5V 전원의 + / −. UNO GND와 공통 연결 |
| NG 로봇 투하 위치 IR | OUT 또는 DO / VCC / GND | UNO D10 / 5V / GND |
| NG 수거함 입구 IR | OUT 또는 DO / VCC / GND | UNO D12 / 5V / GND |

**픽업 받침의 센서 3(D8)은 하드웨어에서 완전히 제거했습니다.** 픽업 받침의 원판 도착·점유 정보는 CAM3에서 확인하고 저장합니다. 주 벨트 구간의 IR 센서는 D4와 D7입니다.

L298N의 5V-EN 점퍼를 꽂은 기존 12V 구성에서는 모듈의 5V 단자를 비워 둡니다. ENA와 5V-EN은 서로 다른 점퍼입니다.

## 수동 운전

모터용 외부 전원을 끈 상태에서 Arduino IDE로 UNO에 업로드합니다. 시리얼 모니터를 **115200 baud / New Line**으로 열고, 밀대가 뒤쪽 시작 위치에 있는 것을 확인한 뒤 외부 전원을 켭니다.

| 입력 | 동작 |
|---|---|
| `j` | 주 벨트 가동 |
| `27.5` | 목표 속도를 27.5 mm/s로 변경. 가동 중에도 10~60 입력 가능 |
| `f` | 벨트 가동 중 밀대 자동 왕복 1회. 2.35초 밀기 → 0.3초 대기 → 2.55초 당기기 |
| `e` / `r` | 수동으로 2.35초 밀기 / 2.55초 당기기 |
| `k` / `s` | 벨트 정지 및 자동 왕복 취소 / 벨트와 밀대 모두 정지 |
| `?` | 주 벨트 상태와 목표 속도 확인 |

기본 목표 25 mm/s는 펄스 반주기 248 µs에 대응합니다. 10~60 mm/s는 시험 입력 범위입니다. 주 카메라 판별을 확인한 최고 설정값은 60 mm/s이며, 설정별 실제 선속도와 원판 이송 안정성은 별도 확인합니다.

## R1 한 장 자동 운전

`R2_Feed_Serial_Test`를 빌드하려면 Arduino IDE 라이브러리 관리자에서 **ArduinoJson 6.21.5**를 설치합니다. R1 실행기는 .NET 8을 사용합니다. UNO의 시리얼은 115200 baud, LF로 끝나는 USB JSON 한 줄입니다.

1. 모터 외부 전원을 끄고, 밀대를 뒤쪽 시작 위치에 두고 D4 감지부·벨트·픽업 받침이 비었는지 확인합니다. 원점 센서가 없으므로 전원을 켜거나 UNO를 재시작하기 전에 밀대 위치를 작업자가 확인합니다.
2. Arduino UNO에 스케치를 올리고, Arduino IDE 시리얼 모니터를 닫습니다. 투입기에 원판 한 장을 넣고 구동부에서 손을 뗀 뒤 주 벨트와 밀대 외부 전원을 켭니다.
3. 저장소 루트에서 실제 UNO 포트로 R1을 실행합니다. 현장 브로커 설정은 [R1 실행 안내](../../line_controller/README.md)를 따릅니다.

```powershell
dotnet run --project line_controller -- --line COMx
```

R1이 정지 상태에서 `APPLY_RECIPE`를 보내면 UNO가 로트 번호·레시피 ID·버전과 정수 10~60 mm/s를 반영합니다. 같은 값은 `DONE`과 이후 `STATE?`에서 읽을 수 있습니다. 실물 시험에는 R1과 대조한 레시피 속도를 사용합니다.

| USB JSON 명령 | 동작 |
|---|---|
| `AUX_RUN` | NG 보조 벨트 D5 HIGH·D6 LOW. `ACK` 뒤 `DONE`의 `belt:AUX`, `pulseOutput:true`로 출력 상태를 반환합니다. |
| `AUX_STOP` | NG 보조 벨트 D5·D6 LOW. `DONE`의 `belt:AUX`, `pulseOutput:false`로 출력 정지를 반환합니다. |
| `CLEAR_FEED_FAULT` | 공급·벨트·밀대가 정지하고 D4가 비어 있으며 밀대 복귀가 추정될 때 공급 오류를 해제합니다. 보관 중인 `cmdId`로 재요청하면 기존 `DONE` 또는 `ERR`를 반환합니다. |

`STATE?`에는 `auxPulseOutput`(D5·D6 출력 활성), `auxLoadOccupied`(D10 원판 감지), `ngExitBlocked`(D12 원판 감지), `ngExitCount`(D12 감지 후 해제된 누적 횟수)를 반환합니다. 출력 활성은 실제 모터 회전 확인이 아닙니다. 12/1 사용자가 **D12는 원판을 치우면 HIGH**라고 정정했습니다. D12 감지 레벨은 LOW로 수정했고 D10은 기존 HIGH를 유지합니다. 앞서 두 센서 모두 감지 HIGH로 적었던 D12 기록은 잘못된 해석이었습니다. 후속 실물 시험에서 D10 점유 변화, D12 비움·한 번 통과와 누적 횟수 1 증가를 확인했습니다. 남은 원판 이송·배출은 [NG 실물 점검](docs/NG_실물점검.md)에 따라 확인합니다.

성공 후 `STATE?`에서 `fault:null`, `activeCmdId:null`, `returnState:ESTIMATED`를 확인합니다. 마지막 공급 결과와 적용 레시피는 유지됩니다. UNO는 최근 해제 요청 4건의 결과를 보관하고, 다섯 번째 새 ID부터 가장 오래된 결과를 덮어씁니다. 보관에서 밀려난 ID가 다시 들어오면 새 요청으로 검사합니다.

### 콘솔 단독 점검과 레시피 선행 조건

통합 R1과 Arduino 시리얼 모니터를 종료한 뒤 저장소 루트에서 실행합니다. `COMx`는 해당 PC의 실제 UNO 포트로 바꿉니다.

```powershell
dotnet run --project line_controller -- --r2-status COMx
dotnet run --project line_controller -- --r2-main-belt COMx
```

첫 명령은 상태 조회입니다. 두 번째는 빈 주 벨트를 1초 구동한 뒤 정지하고, 펄스 출력 켜짐·꺼짐 응답을 확인합니다. 실제 벨트 이동과 정지는 현장에서 함께 확인합니다.

현재 R1의 `--r2-feed`는 레시피 적용 없이 공급을 요청하므로, 최신 자동 스케치에서는 레시피가 미적용된 경우 `NOT_READY`로 거절됩니다. 한 장 공급은 같은 USB 연결에서 `APPLY_RECIPE`→`STATE?` 적용값 대조→`MAIN_RUN`→`FEED`→`MAIN_STOP` 순서로 시험해야 합니다. 로트 번호·레시피 ID·버전은 [R1·R6 확인 요청](../../docs/협의/2026-11-26_실물1장_레시피/요청.md)에 따라 실제 값을 받습니다. COM 포트를 다시 열 때 UNO가 재시작될 수 있으며, 이 경우 RAM의 적용 레시피가 초기화되므로 다시 적용해야 합니다.

WPF 수동 점검은 브로커 연결만으로 시작되지 않습니다. R1의 수동 모드 전환 조건인 R2 공급 준비·벨트 정지, R3·R5 준비, 로봇·펜 대기 상태 등을 충족해야 합니다. 현재 자동 스케치는 수동 속도 변경용 `MAIN_SET_SPEED`와 밀대 개별 전진·복귀 명령을 지원하지 않습니다.

레시피 적용과 `MAIN_RUN` 후 R1의 일반 `FEED`로 한 장을 공급합니다. 실제 R1의 `GUID-1-feed`처럼 긴 명령 ID를 포함해 최대 64바이트를 받습니다. D4 감지→해제, 밀대 출력 꺼짐, 시간 기반 복귀 `ESTIMATED`를 확인해 `DONE`을 보냅니다. 공급 중에는 `activeCmdId`가 표시되며, 최근 공급 결과는 같은 ID의 `FEED` 재요청이나 `STATE?`의 `targetCmdId`로 확인할 수 있습니다.

밀대 왕복은 전진 2.35초, 대기 0.3초, 복귀 2.55초입니다. D4 통과를 확인하지 못하면 벨트를 정지하고 `EXIT_TIMEOUT`을 표시합니다. 정상 공급 후 벨트는 픽업 받침까지 계속 원판을 이송하고 R1의 `MAIN_STOP`에서 정지합니다. `AUX_STOP`으로 보조 벨트 정지 응답을 확인할 수 있습니다.

## 지금 되는 것

- 최신 자동 실행본의 UNO 업로드, R1의 USB 상태 조회와 연결 표시, 빈 주 벨트 시험의 가동·정지 출력 응답을 확인했습니다. 실제 벨트 선속도는 별도로 측정합니다.
- 이전 시험본에서는 D4의 원판 없음 → 있음 → 제거, 원판 한 장 `FEED`, D4 통과, 밀대 복귀와 이어진 벨트 정지를 실물에서 확인했습니다. 최신 자동 실행본의 공급 성공은 아직 확인 전입니다.
- 수동 스케치는 10~60 mm/s 입력과 가동 중 속도 변경을 지원합니다. 밀기 2.35초와 당기기 2.55초를 적용한 수동 스케치는 UNO 빌드를 통과했습니다.
- NG 보조 벨트 명령·센서 상태 확장은 AVR UNO 컴파일·링크와 USB JSON 모의 시험을 통과했습니다. D12 감지 LOW 수정본의 실물 STATE에서 두 NG 위치 비움과 모터 출력 OFF를 확인하고, 출구에 원판을 수동으로 한 번 댔다가 제거했을 때 횟수가 0→1 증가하는 것을 확인했습니다. 사용자가 `AUX_RUN`·`AUX_STOP` 시험에서 실제 벨트 가동·정지를 확인했습니다. AUX 명령 ACK/DONE과 STATE의 auxPulseOutput true→false, D10 원판 감지·제거에 따른 auxLoadOccupied true→false도 사용자 실물 로그로 확인했습니다. 실제 원판 이송·배출과 전체 NG 연동 확인은 남아 있습니다.

## 아직 안 되는 것·남은 일

- 밀대 복귀 위치 반복성과 원점 감지 방식, D7에서 CAM1 검사 시작으로 이어지는 실물 연동, CAM3 픽업 상태 연동을 확인합니다.
- 이전 NG 단독 시험에서는 소리만 나고 벨트가 움직이지 않았으나, 12/1 자동 코드 시험에서 실제 가동·정지를 사용자 확인했습니다. 과거 미동작 원인과 해결 조치는 미확인입니다. 출력 상태 보고는 실물 확인했으며 원판 이송·배출은 [NG 실물 점검](docs/NG_실물점검.md)에 따라 확인합니다.
- TEST32의 실제 로트·레시피 정보를 확인하고, 같은 USB 연결에서 레시피 적용·조회와 한 장 공급·정지를 검증합니다. 현 R1 단독 공급 시험기의 레시피 미적용 문제는 R1 담당 확인이 필요합니다. 레시피 정수 범위는 [수동점검 R1 최종 회신](../../docs/협의/2026-11-24_수동점검/회신_R1_2026-11-25.md)을 따릅니다.

날짜별 결과는 [진행기록](docs/진행기록.md)에 남깁니다.
