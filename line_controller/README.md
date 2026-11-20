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

같은 브로커에서는 R1을 한 번만 실행합니다. 한 장 순차 경로인 `--line`은 모의 R2를 쓰고 R3~R6는 MQTT로 연결합니다. `--line COM6`은 같은 순차 경로에서 R2를 실물 USB에 연결합니다. 팀 브로커 주소와 포트는 `R1_MQTT_HOST`, `R1_MQTT_PORT`에 설정합니다.

여러 원판 추적의 단독 시험은 `--multi-wafer-demo`로 실행합니다. `--line-multi`는 별도의 MQTT 모의 운전으로, 이 PC의 시험 브로커와 모의 장비를 사용합니다. R4가 NG 원판을 마킹 구간에 두고 복귀하면 CAM1과 공급 준비를 확인해 다음 장을 투입합니다. 마킹 구간 한 장과 주 벨트 구간 한 장을 추적하며, 비우기 요청 뒤 두 원판의 완료와 벨트 정지를 확인합니다.

기본 실행은 뒤에 인자를 붙이지 않습니다. MQTTX에서 시작 버튼을 모의할 때 이 경로를 사용합니다. 모의 R2는 기본 준비 상태이며, 실패를 재현하려면 재실행 전에 `R1_SIM_R2_READY`를 `false`로 설정합니다.

```powershell
dotnet run --project .\line_controller\LineController.csproj
dotnet run --project .\line_controller\LineController.csproj -- --line
dotnet run --project .\line_controller\LineController.csproj -- --line COM6
dotnet run --project .\line_controller\LineController.csproj -- --line-multi
```

## R2 실물 전환 위치

R2 JSON 명령용 펌웨어가 올라간 Arduino를 연결하고 시리얼 모니터를 닫습니다. 아래 `COM6`을 실제 포트로 바꿉니다. 먼저 상태를 조회합니다. 빈 벨트에서 메인 벨트가 실제로 움직였다가 멈췄는지 확인한 뒤, 공급기가 준비되면 한 장 공급을 시험합니다.

```powershell
dotnet run --project .\line_controller\LineController.csproj -- --r2-status COM6
dotnet run --project .\line_controller\LineController.csproj -- --r2-main-belt COM6
dotnet run --project .\line_controller\LineController.csproj -- --r2-feed COM6
```

- `Program.cs`에서 직접 시험, 순차 운전, 동시 운전의 인자를 해석합니다. [실행 분기](Program.cs)
- `Bootstrap/IntegratedLineEntry.cs`에서 COM 포트를 열고 모의 또는 실물 R2를 선택합니다. [R2 연결 선택](Bootstrap/IntegratedLineEntry.cs)
- `Infrastructure/Serial/R2SerialLink.cs` 28행에서 실제 포트를 엽니다. 속도와 대기 시간은 `R1_R2_BAUD`(기본 115200), `R1_R2_TIMEOUT_MS`(기본 15000)로 변경합니다. [COM 포트 열기](Infrastructure/Serial/R2SerialLink.cs#L28)

## 현재 구현 상태

한 장씩 처리하는 통합 초안으로 공급·검사·정상 적재·불량 마킹·수거·팔레트 교체와 MES 저장 확인을 모의 MQTT에서 검증했다. R4의 정상 여부와 신규 이송 준비를 구분하고, 진행 중 이송 ID를 대조한다. R1 생존 표시는 line/link의 owner R1 항목 하나로 발행한다.

통합 실행의 운전 시작에는 MES의 `mes/lot`으로 받은 유효한 로트가 필요하다. 운전 중 로트가 바뀌면 진행 중인 원판은 기존 로트로 끝까지 처리하고, 작업자가 비우기를 요청해 정지가 확인된 뒤 새 로트와 레시피를 적용한다. [로트 연동 코드](Application/IntegratedMesLot.cs)

착수 때 실물 R2에 `APPLY_RECIPE`를 보내고 같은 명령의 로트·레시피 버전이 일치하는 `DONE`을 확인한다. R3·R5의 `healthy`는 장애 판단에, `ready`는 새 작업 허가에 사용한다. `healthy`를 아직 보내지 않는 실행본은 기존 `ready` 기준으로 판단한다.

대기 로트는 `mes/lot.next_lot`에서 읽는다. R2·R3·R5가 레시피 적용을 확인하면 `line/mes/lot/activate`에 `ACTIVATE_LOT`를 보내고, `mes/line/lot/activate/result`의 같은 `cmdId`의 `DONE`과 활성 로트 번호·레시피 ID·버전이 일치하는지 확인한다. 둘 다 확인한 뒤 WPF에 새 현재 로트와 착수 완료를 알린다.

착수 중 레시피 확인이 끝나기 전에 실패하면 R1을 재시작해도 `RUN`을 보류한다. MES에 유효한 대기 로트를 예약하고 WPF에서 다시 착수해 장비 설정과 MES 활성 로트가 일치하면 운전을 시작할 수 있다. 재시작 복구에 사용하는 기존 `R1_MES_PENDING_DIR`은 같은 경로를 유지한다.

AGV는 해당 교체 작업의 도크 사용 허가와 `SWAP_DONE`을 대조한다. 진행 중 예약을 파일에 저장해 재시작 뒤 해당 도크를 계속 보류하고 작업 상태를 조회한다. 현재 구현은 실물 경로가 검증되기 전까지 허가 중 새 로봇 이송 전체를 보류한다. 이송 중 재검 요청은 `IN_MOTION`으로 접수하며, 실제 분리 경로가 연결되기 전에는 원래 공정으로 완료하고 분리 실패와 회수 대상 응답을 보낸다.

배차의 `DELAYED`가 현재 교체 작업과 일치하면 도크 예약을 유지하고 WPF의 AGV 상태에 지연 경고를 표시한다. MES에는 공급기 출구 통과를 `EXIT_IR`로, 실제 칸 점유와 로봇 복귀가 확인된 적재를 `SLOT_VERIFIED`로 전달한다. 재검 요청의 대상은 `cycleId`로 대조한다.

## 남은 작업

- R4 빈칸 목록은 장비 비정상 또는 상태 응답 만료 때 삭제하며, 실제 R4 프로그램에서 관측 갱신과 이송 상태를 확인한다.
- R2 실물에서 속도 적용 응답과 실제 출력, R3·R5 실행본에서 레시피 적용 및 상태 응답을 확인한다. IR 센서와 CAM1 결과를 대조할 필드는 R2·R3 후속 협의를 따른다.
- R6와 로트 귀속·`cycleId` 조회를 확인한다. AGV 차량 쪽 최종 이탈 신호와 재개 필드, 재검 트레이로 이어지는 R4·R5 명령과 완료 확인을 맞춘다.
- NG 수거 IR의 시리얼 응답과 MES 저장 규칙을 맞춘다. 한 장 수거와 보조 벨트 전체 비움을 분리하고, 같은 보조 벨트의 NG 두 장 운전은 투입 위치와 로봇·플로터 동선을 확인한 뒤 연결한다.
- 여러 장 운전의 실물 실행은 구간 점유와 안전한 투입 간격을 확인한 뒤 연결한다. 세 장·네 장 추적은 검증된 구간 수에 맞춰 확장한다.
- WPF의 착수 버튼·로트 표시와 R1 응답을 대조하고 알람 복구를 후속 검증한다.

날짜별 작업·검증 내역은 [진행기록](docs/진행기록.md)에 기록한다. 팀 기준은 [결정사항](../docs/결정사항.md)을 따른다.
