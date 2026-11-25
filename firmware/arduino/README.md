# 공급·이송 아두이노 펌웨어

> 상태: 참고 · 담당: R2 김승환 · 최종 수정: 2026-11-25

Arduino UNO로 주 컨베이어와 밀대를 수동 점검하고, R1에서 USB를 통해 상태 조회·주 벨트 가동 및 정지·한 장 공급을 시험합니다.

## 실행할 코드

| 스케치 | 용도 |
|---|---|
| [R2_Main_Speed_MmS_Test](R2_Main_Speed_MmS_Test/R2_Main_Speed_MmS_Test.ino) | 수동 통합 시험. 목표 속도 10~60 mm/s 입력과 밀대 자동 왕복 |
| [R2_Feed_Serial_Test](R2_Feed_Serial_Test/R2_Feed_Serial_Test.ino) | R1 USB JSON 시험. `STATE?`, `MAIN_RUN`, `MAIN_STOP`, `FEED` |
| [R2_NG_Exit_IR_Test](R2_NG_Exit_IR_Test/R2_NG_Exit_IR_Test.ino) | NG 수거함 입구 D12 감지·해제와 통과 횟수 점검 |
| [R2_D7_Sensor_Only_Test](R2_D7_Sensor_Only_Test/R2_D7_Sensor_Only_Test.ino) | CAM1 암실 입구 D7 단독 점검 |
| [R2_Actuator_Time_Test](R2_Actuator_Time_Test/R2_Actuator_Time_Test.ino) | 밀대 자리 보정. `t100` 설정 후 `r`을 보내면 0.1초 당김 |

스케치는 각 폴더에서 따로 엽니다. D8을 연결했던 시기의 센서 점검·계측 코드와 이전 주 벨트·밀대 단독 스케치는 [진행기록](docs/진행기록.md)의 시험 이력을 재현하는 데 사용합니다.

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
| `f` | 벨트 가동 중 밀대 자동 왕복 1회. 2초 밀기 → 0.3초 대기 → 2.2초 당기기 |
| `e` / `r` | 수동으로 2초 밀기 / 2.2초 당기기 |
| `k` / `s` | 벨트 정지 및 자동 왕복 취소 / 벨트와 밀대 모두 정지 |
| `?` | 주 벨트 상태와 목표 속도 확인 |

기본 목표 25 mm/s는 펄스 반주기 248 µs에 대응합니다. 10~60 mm/s는 시험 입력 범위입니다. 주 카메라 판별을 확인한 최고 설정값은 60 mm/s이며, 설정별 실제 선속도와 원판 이송 안정성은 별도 확인합니다.

## R1 USB 시험

`R2_Feed_Serial_Test`를 빌드하려면 Arduino IDE 라이브러리 관리자에서 **ArduinoJson 6.21.5**를 설치합니다. 시리얼은 115200 baud이며 메시지는 LF로 끝나는 JSON 한 줄입니다. R1 시험기는 .NET 8을 사용합니다. Arduino IDE 시리얼 모니터를 닫고 실제 UNO 포트 이름을 사용합니다.

```powershell
dotnet run --project line_controller -- --r2-status COMx
dotnet run --project line_controller -- --r2-main-belt COMx
.\firmware\arduino\R2_Feed_Serial_Test\Invoke-R2FeedBench.ps1 -Port COMx
```

주 벨트 시험은 빈 벨트를 약 1초 가동한 뒤 정지합니다. 한 장 공급 시험은 밀대가 뒤쪽 시작 위치에 있고 D4와 벨트가 빈 것을 확인한 뒤, 투입기에 원판을 한 장만 넣고 주 벨트와 밀대 외부 전원을 켠 상태에서 실행합니다. 시험 실행기는 R1 시험기의 임시 사본에서 같은 USB 연결로 `BENCH_ARM`을 한 번 보내고 기존 R1의 `FEED` 흐름을 실행합니다. 준비 명령은 실물 시험에만 사용합니다.

공급 시험에서 사용한 밀대 시간은 전진 2초, 대기 0.3초, 복귀 2초입니다. D4 감지 후 해제, 밀대 출력 꺼짐, 시간 기반 복귀 `ESTIMATED`를 충족하면 `DONE`을 보냅니다. D4 통과를 확인하지 못하면 `EXIT_TIMEOUT`을 보냅니다. R1이 공급 완료 확인 후 벨트를 정지합니다.

## 지금 되는 것

- R1 시험기가 D4에서 원판 없음 → 있음 → 제거를 읽었습니다. 빈 주 벨트의 가동·정지와 원판 한 장 `FEED`, D4 통과, 밀대 복귀, 이어진 벨트 정지를 실물에서 확인했습니다.
- 수동 스케치의 10~60 mm/s 입력, 가동 중 속도 변경과 2.2초 복귀 설정은 UNO 빌드와 모의 시험을 통과했습니다. 수동 복귀 시간 변경 뒤 반복 공급 결과는 실물에서 추가 확인합니다.

## 아직 안 되는 것·남은 일

- 밀대 복귀 위치 반복성과 원점 감지 방식, D7에서 CAM1 검사 시작으로 이어지는 실물 연동, CAM3 픽업 상태 연동을 확인합니다.
- NG 투하부 D10과 수거함 D12의 감지 및 NG 벨트 구동을 실물로 확인합니다. 수거 시험 스케치는 D12를 감지 시 HIGH로 설정합니다.
- R1·WPF 자동 운전용 펌웨어 통합과 레시피 속도 적용을 이어갑니다. 수동 속도와 레시피 복원 논의는 [R2 회신안](../../docs/협의/2026-11-24_수동점검/회신_R2.md)을 참고합니다.

날짜별 결과는 [진행기록](docs/진행기록.md)에 남깁니다.
