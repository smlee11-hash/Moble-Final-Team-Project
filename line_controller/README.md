# 라인 컨트롤러

> 상태: 기준 · 담당: R1 우지훈 · 최종 수정: 2026-12-03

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

H-009의 CAM1·CAM3 45초 대기와 복구만 시험하려면 두 번째 명령 끝에 `--recovery-only`를 붙입니다.

H-013의 고정부와 원형 마킹만 시험하려면 두 번째 명령 끝에 `--aux-clamp-only`를 붙입니다. 실물 시험은 한 장 순차 운전으로 실행하고, MES에서 `params.marking:"CIRCLE"`로 예약한 로트를 착수합니다.

같은 브로커에서는 R1을 한 번만 실행합니다. 한 장 순차 경로인 `--line`은 모의 R2를 쓰고 R3~R6는 MQTT로 연결합니다. `--line COM6`은 같은 순차 경로에서 R2를 실물 USB에 연결합니다. 팀 브로커 주소와 포트는 `R1_MQTT_HOST`, `R1_MQTT_PORT`에 설정합니다.

실물 USB 포트를 열 수 없어도 R1은 MQTT 연결을 유지합니다. WPF의 설비 연결에서 R1과 R2가 구분되고, R1은 R2 USB 오류와 정지 미확인 상태를 알립니다. USB 재연결 후 첫 상태 응답으로 실제 출력을 확인합니다. 공급기에 명령을 보낸 뒤 응답을 기다리는 동안에도 장비 상태 조회를 계속합니다.

여러 원판 추적의 단독 시험은 `--multi-wafer-demo`로 실행합니다. `--line-multi`는 이 PC의 시험 브로커에서 모의 R2를 사용하는 최대 세 장 경로입니다. `--line-multi COM6`은 같은 경로에서 R2를 USB에 연결하는 실물 시험 옵션입니다.

동시 경로는 주 벨트와 받침을 합쳐 한 장, 로봇 적재 한 장, 보조 벨트 한 장을 관리합니다. 이송 중인 R4 작업과 CAM3의 새 `STATION_EMPTY`를 대조해 다음 원판을 보냅니다. 보조 벨트에 앞 NG가 있으면 도착한 다음 NG의 이송을 보류합니다. [R4 복귀 전 비움 협의](../docs/협의/2026-12-02_동시운전_픽업받침비움/요청.md)와 실물 검증이 남아 있습니다.

기본 실행은 뒤에 인자를 붙이지 않습니다. MQTTX에서 시작 버튼을 모의할 때 이 경로를 사용합니다. 모의 R2는 기본 준비 상태이며, 실패를 재현하려면 재실행 전에 `R1_SIM_R2_READY`를 `false`로 설정합니다.

```powershell
dotnet run --project .\line_controller\LineController.csproj
dotnet run --project .\line_controller\LineController.csproj -- --line
dotnet run --project .\line_controller\LineController.csproj -- --line COM6
dotnet run --project .\line_controller\LineController.csproj -- --line-multi
dotnet run --project .\line_controller\LineController.csproj -- --line-multi COM6
```

통합 실행의 WPF 착수 버튼은 `line/state.startLotAllowed`와 `startLotBlockReason`으로 제어합니다. R1은 착수 요청 직후 CAM1 검사 구역을 다시 조회합니다. CAM2 마킹 구역이나 CAM3 픽업 받침에 원판이 보고되면 화면 표시와 실제 착수를 함께 차단합니다. 같은 CAM1 조회의 최신 응답에서 비움을 확인하고 R2가 정지·대기 상태를 보고한 뒤 장비에 레시피 적용을 요청합니다. CAM1 수동 촬영의 결과는 WPF 명령 응답으로 전달합니다. 주 벨트 속도는 로트 레시피와 수동 점검에서 모두 10~60 mm/s의 정수로 검증합니다. 수동 속도는 주 벨트 정지와 공급 준비를 확인한 뒤 USB `MAIN_SET_SPEED`로 전달합니다. R2가 정지 상태와 적용값을 보고하면 완료로 응답하고, 자동 모드로 돌아갈 때 활성 로트 속도를 복원합니다. R2 실물 USB 연동 시험은 남아 있습니다. 픽업 받침의 원판 도착과 비움은 R4의 CAM3 보고를 사용합니다. [WPF 메시지 규격](../contracts/messages/README.md)

자동 NG 이송은 R2의 최신 `STATE?`에서 시작 IR 비움과 보조 벨트 펄스 정지를 확인하고, R5의 펜 대기 상태를 대조한 뒤 허용합니다. 시작 IR은 로봇이 원판을 내려놓을 자리의 점유를 봅니다.

고정부를 사용하면 보조 벨트 정지 완료와 CAM2의 원판 정지를 확인한 뒤 막대를 닫습니다. 같은 원판에 새 CAM2 정지 확인을 요청하고, 닫힘과 정지가 확인된 뒤 기존 형식으로 R5에 `MARK`를 보냅니다. 마킹 결과와 펜 복귀 뒤 고정부 열림을 확인한 다음 배출합니다. R2의 막대 위치는 서보 구동 시간으로 추정한 값입니다. [H-013 운전 순서](../docs/협의/2026-12-03_일자고정부_서클마킹/회신_R1.md)

부팅·중단 뒤 열림이 미확인이면 기존 WPF [복구 확인]의 고정부 확인창에서 승인을 받습니다. R1은 승인 당시의 알람 ID, 두 벨트 정지, 로봇 이탈과 펜 대기를 대조하고 열기를 한 번 요청합니다. 응답이 유실되면 원래 USB 명령 결과를 조회합니다. 복구 뒤 운전 시작은 별도 요청입니다. [R7 승인 연동](../docs/협의/2026-12-03_고정부_열기승인/요청.md)

R2가 `STATE?`에 `ngExitCount`와 `ngExitBlocked`를 제공하면 R1은 수거 직전과 직후의 카운트를 대조합니다. 배출 중 카운트 감소나 USB 응답 단절을 감지하면 수거를 보류합니다. 수거 IR 필드가 없는 기존 R2에서는 R5의 기존 수거 응답을 사용합니다. 새 R2 펌웨어와 WPF 실물 연동은 확인 대상입니다.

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

로봇 복귀 뒤 A1 등 목표 칸을 확인하지 못해 R4 이상 알람이 발생한 경우, WPF의 [원판 뺌]으로 해당 이송을 정리할 수 있습니다. R1은 로봇 대기·그리퍼와 받침 비움·같은 이송 ID의 최신 목표 칸 비움을 대조한 뒤 예약을 해제합니다. 같은 R1 실행에서 새 [운전 시작]을 받는 경로를 모의 시험으로 확인했습니다. 실물 재시험은 남아 있습니다.

공급 걸림으로 R2 잠금이 남았을 때 WPF의 [현장 조치 완료]는 `CLEAR_FEED_FAULT`와 새 상태 조회로 이어집니다. R4 이상과 공급 중단이 겹친 경우도 다루며, 정지 응답이 없으면 새 R2 상태에서 벨트 펄스가 꺼졌는지 확인합니다. 복귀 미확인이면 작업자 승인을 받아 한 번만 후퇴를 요청하는 R1 제안을 구현했습니다. R2의 잠금 해제·후퇴 명령과 R7의 승인 화면은 담당자 검토와 실물 연동이 남아 있습니다. [H-007 회신](../docs/협의/2026-11-29_실물시험_후속/회신_R1.md)

[원판 뺌]·[복구 확인]이 거절되면 `ERR.reason`에서 먼저 조치할 조건 하나를 반환합니다. 알람 해제에 남은 조건 전체는 `line/alarm.clearBlockReasons`로 발행합니다. [H-008-R1-3 회신](../docs/협의/2026-12-01_재시험_후속/회신_R1.md)

통합 실행에서 MQTT가 끊기면 R2 정지를 요청하고 같은 프로세스에서 재접속합니다. CAM1 결과 미수신과 CAM3 받침 도착 미확인은 각각 45초로 감시합니다. 복구 시 원래 원판·예약과 최신 상태를 대조하고, 해제 뒤 별도 `RUN`으로 시작합니다. R4의 이전 이송 조회, R6의 새 재검 요청 연결 ID와 작업자 수거 이력, R7의 수거 확인 버튼은 담당자 연동이 필요합니다. [H-009 담당자 요청](../docs/협의/2026-12-01_재시작_없는_운전복구/회신_R1_2026-12-03.md)

마킹 위치로 이동하는 NG 원판은 `AUX_RUN DONE`부터 CAM2 도착을 10초 기다립니다. 미도착이면 보조 벨트부터 정지를 요청하고 `AUX_MARK_ARRIVAL_TIMEOUT`을 알립니다. 최신 R5 상태가 `healthy:false`이거나 진행 중인 마킹 명령이 실패하면 `R5_UNHEALTHY`로 마킹 장치 이상을 알립니다.

[수거함 비움] 보고는 작업자가 버튼을 누른 시각과 원래 이벤트 ID를 담아 MES에 `BIN_EMPTIED`로 전달합니다. MES 저장 확인까지 R1이 원본을 보관합니다. 수신 순서가 바뀌어도 최신 비움 이후 수거량이 유지되는지는 R6 반영본에서 확인합니다. [수거함 비움 협의](../docs/협의/2026-12-03_NG수거함_비움_MES연동/요청.md)

한 장씩 처리하는 통합 초안으로 공급·검사·정상 적재·불량 마킹·수거·팔레트 교체와 MES 저장 확인을 모의 MQTT에서 검증했다. R4의 정상 여부와 신규 이송 준비를 구분하고, 진행 중 이송 ID를 대조한다. R1 생존 표시는 line/link의 owner R1 항목 하나로 발행한다.

통합 실행의 운전 시작에는 MES의 `mes/lot`으로 받은 유효한 로트가 필요하다. 운전 중 로트가 바뀌면 진행 중인 원판은 기존 로트로 끝까지 처리하고, 작업자가 비우기를 요청해 정지가 확인된 뒤 새 로트와 레시피를 적용한다. [로트 연동 코드](Application/IntegratedMesLot.cs)

착수 때 실물 R2에 `APPLY_RECIPE`를 보내고 같은 명령의 로트·레시피 버전이 일치하는 `DONE`을 확인한다. R3·R5의 `healthy`는 장애 판단에, `ready`는 새 작업 허가에 사용한다. `healthy`를 아직 보내지 않는 실행본은 기존 `ready` 기준으로 판단한다.

대기 로트는 `mes/lot.next_lot`에서 읽는다. R2·R3·R5가 레시피 적용을 확인하면 `line/mes/lot/activate`에 `ACTIVATE_LOT`를 보내고, `mes/line/lot/activate/result`의 같은 `cmdId`의 `DONE`과 활성 로트 번호·레시피 ID·버전이 일치하는지 확인한다. 둘 다 확인한 뒤 WPF에 새 현재 로트와 착수 완료를 알린다. 이 과정에서 CAM2 마킹 구역이나 CAM3 픽업 받침이 점유되면 착수를 실패로 응답한다. 구역 비움과 레시피 상태를 확인할 때까지 운전을 보류한다.

착수 시작부터 최대 20초, 그 안의 MES 활성화 확인은 최대 10초를 기다린다. 확정된 실패는 라인 비움·정지와 MES 활성 로트를 확인한 뒤 이전 레시피를 재적용한다. 응답 유실은 같은 요청으로 조회한다. 재시작 후에도 운전 보류를 유지하고, 장비 적용값과 활성 로트를 확인한다. 확인되지 않은 미완료 원판이 남으면 WPF의 [복구 확인]을 받는다. 가동은 별도 `RUN`으로 시작한다.

재시작 뒤 작업자가 원판 제거를 확인하면 R1은 투입 때 저장한 `cycleId`와 `lotNo`를 `DISC_REMOVED`에 담아 MES 기존 저장 응답 경로로 전달합니다. 예전 복구 파일에서 원래 로트를 확인할 수 없는 건은 `lotNo`를 생략합니다. 완료 상태 보존과 검사보다 먼저 도착한 제거의 MES 반영은 [R6 협의 요청](../docs/협의/2026-12-03_재시작복구_원판제거이력/요청.md)을 따릅니다.

`line/state`에 운전 보류와 사유, 저장 지연, 비우기 완료, 복구 확인 정보, 프로그램 실행 시간을 발행한다. `line/discs`와 `line/counters`는 원판 위치와 현재 회차 수량을, `line/pallets`는 도크 상태와 MES가 확인한 빈 팔레트 수를 보낸다. 알람 확인·현장 조치와 일부 R2 수동 동작도 처리한다.

AGV 도크 예약은 재시작 후 복구하며, 기존 작업 상태를 5초 간격으로 최대 3회 조회한다. 확인되지 않은 동안 예약과 경고를 유지한다. 현재 처리 중인 원판만 재검 대상으로 접수하고 공정 위치에 따라 정지한다. MES 기록에서 원판별 수거와 보조 벨트 전체 비움을 구분한다.

## 남은 작업

- 고정부 실물 시험은 R2의 보완 펌웨어, R5 원형 마킹 실행본, R7 고정부 승인 화면 및 R6의 `CIRCLE` 시험 로트로 진행합니다.
- 실제 R2 펌웨어에서 공급·레시피·시작 IR과 수거 IR을 확인한다. R3 검사와 R5 실물 마킹 실행본의 레시피 적용·조회, R4 실제 칸 점유와 로봇 복귀를 검증한다.
- 수거구 IR 감지로 보조 벨트 정지를 요청하는 방식은 감지부터 실제 정지까지 시험해 분류함에 떨어지기 전에 멈출 때만 채택한다.
- [복구 확인], 운전 보류, 비우기 완료, 수량·팔레트 상태를 실제 WPF에서 확인한다. 재착수 조건과 미연결 수동 동작은 담당자와 맞춘 뒤 적용한다.
- MES의 저장 복구·실물 재검 기록, AGV 차량 최종 이탈·교체를 실제 실행본으로 대조한다.
- 여러 장 실물 운전은 투입 허용 신호와 대기 위치를 확인한 뒤 연결한다.

날짜별 작업·검증 내역은 [진행기록](docs/진행기록.md)에 기록한다. 팀 기준은 [결정사항](../docs/결정사항.md)을 따른다.
