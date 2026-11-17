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

## 2026-11-16 개발 기록

모의 장비로 운전 시작, 정상 적재, 팔레트 교체, 불량 마킹·수거, MES 응답, 일시정지·비우기·알람을 검증했습니다. R1의 날짜별 진단 로그는 실행 파일 폴더의 `logs/r1-YYYY-MM-DD.log`에 기록하며, `R1_LOG_DIR`로 위치를 바꿀 수 있습니다.

실물 장비를 연결한 전체 운전, 물리 비상정지 피드백과 수동 점검은 검증이 남아 있습니다.

## 2026-11-17 WPF v0.2 연동

`--line`의 WPF 메시지를 데이터 목록 v0.2에 맞췄습니다. 정상 적재와 보조 벨트 도착은 `line/event`의 `PLACED`, 수거 확인은 `BINNED`를 사용합니다. `line/equip/{설비}`는 `{state, sub}`를, `line/alarm`은 문자열 `alarmId`가 포함된 활성 알람 배열을 유지 발행합니다. `ALARM_ACK`로 원인이 남은 알람을 확인해도 해당 알람은 목록에 남습니다.

로컬 브로커에서 WPF 형식의 이벤트 본문과 재구독 시 유지 메시지를 시험했습니다. 알람 해제·복귀는 후속 작업입니다. [WPF 데이터 목록 v0.2](../wpf_hmi/docs/WPF_데이터목록_v0.2.md)

같은 날 `line/link`에 R1 온라인·오프라인과 통합 실행 시 R2~R6의 연결 상태를 추가했습니다. 로컬 브로커에서 정상 종료, 강제 종료 시 LWT, 장비 응답 만료, 늦은 구독 시 최신 상태 수신을 확인했습니다. R7은 `owner:"R1"` 항목의 `connected`를 상단 표시와 연결합니다. [MQTT 메시지 규격과 예제](../contracts/messages/README.md)

팀 브로커에서 WPF가 보낸 운전 요청을 모의 R2 기본 실행으로 확인했습니다. R1 콘솔에서 정상 시작의 `ACK → DONE`과 `RUNNING`, 준비 부족의 `ACK → ERR`와 사유, 같은 ID의 `DONE` 재응답과 `MAIN_RUN` 1회를 확인했습니다. R1을 정상 종료하고 다시 실행할 때 `line/link` 오프라인·온라인 발행도 확인했습니다.

## 2026-11-17 R2 메인 벨트 단독 시험

`--r2-main-belt`에서 공급 없이 메인 벨트 가동·정지를 검증합니다. 모의 시리얼 8건을 통과했습니다. 새로 확인한 항목은 벨트 단독 가동·정지, 시작 응답 유실 후 정지 요청, 정지 미확인 실패 처리입니다. R2의 JSON 연동 펌웨어에서의 시험은 남아 있습니다.

## 2026-11-17 MES 저장 미확인 기록 복구

`--line`은 MES 이벤트를 발행하기 전에 로컬 파일에 보관합니다. 앱을 다시 실행하면 R6의 DB 쓰기 가능 응답을 받은 뒤 같은 ID와 본문으로 다시 전송하고, 해당 ID의 `EVENT_SAVED`를 받으면 파일을 제거합니다. 기본 보관 위치는 `%LOCALAPPDATA%\Moble\LineController\mes-pending`이며 `R1_MES_PENDING_DIR`로 변경합니다. 브로커 주소·포트·TLS 설정별로 보관 경로가 나뉩니다.

모의 MES에서 저장 실패 응답, R1 강제 종료와 재시작 뒤 동일 본문 재전송, 일치하는 저장 확인 후 파일 제거를 검증했습니다. 실제 R6 DB에서 중복 없이 한 건만 저장되는지는 팀 연동 때 확인합니다.

같은 ID에 다른 내용이 저장돼 R6가 `EVENT_CONFLICT`를 보내면 R1은 원본을 `.conflict` 파일로 보관합니다. 날짜별 로그의 `mes-event-conflict`에 이벤트 ID와 사유를 기록하고, 통합 실행 시작 시 보류 건수를 표시합니다. 로컬 모의 MES에서 재시작 후에도 충돌 건은 보류하고 다른 미확인 건은 다시 보내는 것을 검증했습니다.

## 2026-11-17 협의 기록 · 후속 적용

| 담당 | 협의한 내용 | 현재 상태 |
|---|---|---|
| R4 로봇·CAM3 | `healthy`는 진행 중 이송 유지 판단, `ready`는 새 이송 허가에 사용합니다. 이송 중에는 `activeCmdId`로 R1이 보낸 이송과 대조합니다. | R1 회신 작성. R1 코드 반영 전 |
| R5 마킹·CAM2 | 기존 연동규격을 사용합니다. 보조 벨트 투입 자리 비움, 펜 이탈의 확인 근거, CAM2 배출 관측 범위를 확인합니다. | R1 회신 작성. 확인 결과에 따라 필요한 변경만 협의 |
| R6 MES | MES 명령은 `mes/line/cmd`, 결과는 `line/mes/cmd/result`를 제안했습니다. SPC는 같은 다이 위치가 3장 연속 NG이면 경고를 남기고 공급을 이어가는 초기안입니다. | R1 협의안 작성. MES 명령 수신은 R1 적용 전. 자동 공급 보류와 재개는 추후 논의 |
| R7 WPF | 화면 대기 초기값은 ACK 3초, 운전·비우기 DONE 5초, 일시정지 DONE 60초입니다. 비우기 DONE은 `DRAINING` 진입을 뜻하며 실제 비우기 완료는 `DRAIN_DONE`으로 확인합니다. | WPF 초기값 반영. 운전·일시정지는 실물 R2에서 재측정 예정 |

팀에서 확정된 내용은 [팀 결정사항](../docs/결정사항.md)에 기록합니다.
