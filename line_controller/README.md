# 라인 컨트롤러

> 상태: 기준 · 담당: R1 우지훈 · 최종 수정: 2026-11-17

최근 진행: 2026-11-17 → [docs/진행기록.md](docs/진행기록.md)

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

기본 실행은 뒤에 인자를 붙이지 않습니다. MQTTX에서 시작 버튼을 모의할 때 이 경로를 사용합니다. 모의 R2는 기본 준비 상태이며, 실패를 재현하려면 재실행 전에 `R1_SIM_R2_READY`를 `false`로 설정합니다.

```powershell
dotnet run --project .\line_controller\LineController.csproj
dotnet run --project .\line_controller\LineController.csproj -- --line
dotnet run --project .\line_controller\LineController.csproj -- --line COM6
```

## R2 실물 전환 위치

R2 JSON 명령용 펌웨어가 올라간 Arduino를 연결하고 시리얼 모니터를 닫습니다. 아래 `COM6`을 실제 포트로 바꿉니다. 먼저 상태를 조회합니다. 빈 벨트에서 메인 벨트가 실제로 움직였다가 멈췄는지 확인한 뒤, 공급기가 준비되면 한 장 공급을 시험합니다.

```powershell
dotnet run --project .\line_controller\LineController.csproj -- --r2-status COM6
dotnet run --project .\line_controller\LineController.csproj -- --r2-main-belt COM6
dotnet run --project .\line_controller\LineController.csproj -- --r2-feed COM6
```

- `Program.cs` 8~15행은 USB 직접 시험, 20행은 MQTT 통합 실행 분기입니다. [실행 분기](Program.cs#L8)
- `Bootstrap/IntegratedLineEntry.cs` 21행에서 COM 포트를 열고 25~27행에서 모의 또는 실물 R2를 선택합니다. [R2 연결 선택](Bootstrap/IntegratedLineEntry.cs#L21)
- `Infrastructure/Serial/R2SerialLink.cs` 28행에서 실제 포트를 엽니다. 속도와 대기 시간은 `R1_R2_BAUD`(기본 115200), `R1_R2_TIMEOUT_MS`(기본 15000)로 변경합니다. [COM 포트 열기](Infrastructure/Serial/R2SerialLink.cs#L28)

## 지금 되는 것과 남은 일

- 모의 R2 기본 실행에서 WPF 운전 요청의 접수·완료·거부와 같은 명령 번호의 중복 실행 방지를 처리합니다. 통합 모드에서는 공정 순서와 상태·알람·이벤트를 다룹니다.
- R1 온라인·오프라인과 장치 연결 정보를 `line/link`에 발행합니다. 형식은 [공통 메시지 규격](../contracts/messages/README.md)을 확인합니다. WPF 상단 연결 표시 적용은 R7 후속입니다.
- MES 저장 미확인 이벤트를 로컬에 보관하고, 재시작 후 같은 ID·본문으로 재전송합니다. 저장 확인 후 삭제하며 내용 충돌은 별도 보존합니다.
- 실물 전체 운전·물리 비상정지 피드백·수동 점검, 알람 뒤 복귀는 검증 또는 구현이 남아 있습니다.
- R1 후속 코드: R4 `healthy/ready/activeCmdId` 판단, `ready:false` 시 빈칸 목록 삭제 조건, R3·R5 준비 기준 확인, MES 전용 명령 수신·응답입니다. 문서 정리만으로 적용 완료가 되지 않습니다.
- 실물 R2의 RUN·PAUSE 응답 시간과 실제 R6 DB 중복 방지는 담당 간 연동 시험에서 확인합니다.

협의 원문은 [팀 공용 협의 문서](../docs/협의/), 팀 확정 기준은 [결정사항](../docs/결정사항.md)을 확인합니다.
