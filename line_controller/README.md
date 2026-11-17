# 라인 컨트롤러

R1 우지훈이 담당하는 .NET 8 콘솔 프로그램입니다. WPF와 별도로 실행하며, 공정 순서와 원판 추적, 장비 명령, 적재 칸 예약, 이력 전달을 관리합니다.

장비 연결과 동작 허가는 컨트롤러가 관리합니다. 구현 기준은 [신호표](../docs/7단계_신호표_v0.3.md)와 [상태기계](../docs/7단계_상태기계_v0.1.md)의 상태 표시를 구분해 확인합니다.

## 코드 구조

| 위치 | 책임 |
|---|---|
| [Program.cs](Program.cs), [Bootstrap](Bootstrap/) | 실행 모드 선택, 환경 설정, 실물·모의 R2 구성 |
| [Application](Application/) | 운전 명령, 공정 순서, 장비 응답 처리와 다음 명령 결정 |
| [Application/Ports](Application/Ports/) | R1에서 사용하는 R2 연결 인터페이스와 응답 타입 |
| [Domain](Domain/) | 공급 조건, 원판 추적, 적재 칸 예약, 마킹·수거 판정 |
| [Infrastructure](Infrastructure/) | MQTT, USB 시리얼, 날짜별 로그, 모의 장비 |
| [Demos](Demos/), [통합 시험](../tests/line_integration/) | 장비별 콘솔 모의 실행과 로컬 브로커 왕복 시험 |
| [contracts/dotnet](../contracts/dotnet/) | R1과 WPF가 공유하는 MQTT 토픽, JSON 메시지 타입 |

## 실행과 시험

저장소 루트에서 다음 두 명령을 실행합니다. 통합 시험 도구는 로컬 21884 포트에 시험용 브로커를 열고 장비와 WPF의 메시지를 모의합니다.

```powershell
dotnet build .\line_controller\LineController.sln
dotnet run --project .\tests\line_integration\LineIntegrationTest.csproj -- .\line_controller\bin\Debug\net8.0\LineController.dll
```

같은 브로커에서 기본 실행과 통합 실행은 둘 중 하나만 켭니다. `--line`은 모의 R2를 쓰고 R3~R6는 MQTT로 연결합니다. `--line COM6`은 WPF 운전 요청을 받는 통합 모드에서 R2를 실물 USB에 연결합니다. 팀 브로커 주소와 포트는 `R1_MQTT_HOST`, `R1_MQTT_PORT`에 설정합니다.

```powershell
dotnet run --project .\line_controller\LineController.csproj -- --line
dotnet run --project .\line_controller\LineController.csproj -- --line COM6
```

## R2 실물 전환 위치

R2 JSON 명령용 펌웨어가 올라간 Arduino를 연결하고 시리얼 모니터를 닫습니다. 아래 `COM6`을 실제 포트로 바꿉니다. 먼저 상태를 조회한 뒤 공급기가 준비되고 두 벨트가 정지했으면 한 장 공급을 시험합니다.

```powershell
dotnet run --project .\line_controller\LineController.csproj -- --r2-status COM6
dotnet run --project .\line_controller\LineController.csproj -- --r2-feed COM6
```

- `Program.cs` 8행과 12행은 USB 직접 시험, 18행은 MQTT 통합 실행 분기입니다. [실행 분기](Program.cs#L8)
- `Bootstrap/IntegratedLineEntry.cs` 18행에서 COM 포트를 열고 22~24행에서 모의 또는 실물 R2를 선택합니다. [R2 연결 선택](Bootstrap/IntegratedLineEntry.cs#L18)
- `Infrastructure/Serial/R2SerialLink.cs` 28행에서 실제 포트를 엽니다. 속도와 대기 시간은 `R1_R2_BAUD`(기본 115200), `R1_R2_TIMEOUT_MS`(기본 15000)로 변경합니다. [COM 포트 열기](Infrastructure/Serial/R2SerialLink.cs#L28)

## 2026-11-16 개발 기록

모의 장비로 운전 시작, 정상 적재, 팔레트 교체, 불량 마킹·수거, MES 응답, 일시정지·비우기·알람을 검증했습니다. R1의 날짜별 진단 로그는 실행 파일 폴더의 `logs/r1-YYYY-MM-DD.log`에 기록하며, `R1_LOG_DIR`로 위치를 바꿀 수 있습니다.

팀 장비와 WPF를 연결한 실물 시험, 앱 재시작 뒤 미저장 이벤트 복구, 물리 비상정지 피드백과 수동 점검은 통합 검증이 남아 있습니다.

## 2026-11-17 WPF v0.2 연동

`--line`의 WPF 메시지를 데이터 목록 v0.2에 맞췄습니다. 정상 적재와 보조 벨트 도착은 `line/event`의 `PLACED`, 수거 확인은 `BINNED`를 사용합니다. `line/equip/{설비}`는 `{state, sub}`를, `line/alarm`은 문자열 `alarmId`가 포함된 활성 알람 배열을 유지 발행합니다. `ALARM_ACK`로 원인이 남은 알람을 확인해도 해당 알람은 목록에 남습니다.

로컬 브로커에서 WPF 형식의 이벤트 본문과 재구독 시 유지 메시지를 시험했습니다. 실제 WPF 화면과 알람 해제·복귀는 통합 때 확인합니다. [WPF 데이터 목록 v0.2](../wpf_hmi/docs/WPF_데이터목록_v0.2.md)
