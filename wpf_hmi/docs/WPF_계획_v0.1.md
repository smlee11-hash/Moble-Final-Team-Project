# WPF 운전 화면 — 계획 v0.1 (2026-11-11)

> 상태: 기준 · 담당: R7 이성민 · 최종 수정: 2026-11-18

읽은 문서: CLAUDE.md → ../docs/프로젝트_배경.md → ../docs/시스템구조_역할분담_v0.3.md + 그림 3장(../docs/그림/) → WPF_데이터목록_초안.md(v0.2로 대체, 11-17 삭제) → docs/화면설계 PNG 6장 → **../docs/7단계_신호표_v0.3.md, ../docs/7단계_상태기계_v0.1.md** (9절에 반영).
진행: W-1 계획 완료, W-2(뼈대·공통 틀) 진행.

## 0. 10줄 요약
1. 웨이퍼 모형(Ø40 원판, 다이 2×2)이 매거진 → 주 벨트(이동 중 CAM1 규칙 기반 판정) → 게이트 → 받침(CAM3 각도) → 로봇 분기로 흐름.
2. OK는 로봇이 J6로 노치 맞춰 팔레트 칸에 놓음. NG는 보조 벨트 → CAM2 위치 확인 → XY 플로터가 불량 다이에 점 → 수거함. 판정 불가도 수거함.
3. 팔레트 4칸이 차면 MES가 AGV를 불러 교환. 같은 위치 불량 3연속이면 MES가 공급을 자동 보류(SPC).
4. 4층 구조: ① 설비(아두이노·myCobot·플로터·AGV·카메라 3대) ② 설비 제어(C# 라인 컨트롤러 + Python 서비스) ③ 공장 서버(Mosquitto·MES·MySQL) ④ 화면(WPF·Flask).
5. 역할: R1 우지훈 라인 컨트롤러·Contracts·토픽 / R2 김승환 공급·벨트·아두이노 / R3 양승희 CAM1 검사 / R4 김상원 로봇+CAM3 / R5 조영준 마킹+CAM2 / R6 조민경 MES·DB·웹→AGV / R7 이성민 WPF·GitHub 관리·병합 (11-12부터, 이전 R1 — [결정사항](../../docs/결정사항.md)).
6. 전체 동작 허가는 R1 한 곳. 명령은 번호 → ACK → DONE/ERR 규칙으로 처리하고, 같은 번호는 다시 실행하지 않음.
7. WPF는 장비를 직접 움직이지 않음. 버튼은 MQTT `line/cmd`로 R1에 보내고 `line/cmd/ack`로 결과를 받음.
8. 실시간 상태(state·equip·discs·event·alarm·counters·pallets·link)는 R1이 MQTT로 발행하고 WPF가 구독함 → 즉시 갱신.
9. 지난 이력·알람 이력·KPI·레시피는 R6 MES REST로 조회함. 카메라 영상은 R3·R4·R5의 MJPEG(합의 필요).
10. WPF는 가짜 라인으로 6화면을 먼저 완성하고, R1 Contracts가 오면 MQTT로 바꾼 뒤 실물에 붙임. 완료 기준: "화면만 보고 시작 → 적재·마킹·반출".

## 1. 이 PC 환경 (실제 명령으로 확인, 2026-11-11)
| 항목 | 결과 | 의미 |
|---|---|---|
| `dotnet --list-sdks` | **9.0.315, 10.0.301** — **.NET 8 SDK는 없음** | SDK 9/10으로도 `net8.0-windows` 빌드 가능 |
| `dotnet --list-runtimes` | Microsoft.WindowsDesktop.App **8.0.28** 있음(9.0.17, 10.0.9도 있음) | .NET 8 WPF 실행 가능 |
| vswhere | **VS Community 2026 (18.7)**, **VS Community 2022 (17.14)** — 둘 다 .NET 데스크톱 워크로드(ManagedDesktop) 설치됨 | WPF 개발 가능 |
- 권장: 팀(R1 라인 컨트롤러도 .NET 8)과 맞추려고 대상은 `net8.0-windows`로 둠. SDK는 지금 있는 10.0.301로 충분함. 맞추고 싶으면 .NET 8 SDK를 설치하고 `global.json`으로 고정함. → **사용자 결정**

## 2. 솔루션·프로젝트 구조 (CLAUDE.md 3절 제안 확정안)
```
wpf_hmi/
  WpfHmi.sln
  global.json (선택)        Directory.Build.props  (net8.0-windows, Nullable, LangVersion, 공통 패키지 버전)
  run_hmi_fake.bat  run_hmi.bat   (ASCII만)
  src/WpfHmi.Core/  (net8.0, WPF 의존 없음 → 테스트 쉬움)
     Models/      임시 모델(LineState, EquipStatus, DiscPos, LineEvent 계열, Alarm, Counters, Pallets, LinkStatus, CmdAck, Command) — TODO(R1) Contracts로 교체
     Sources/     ILineSource, FakeLineSource(+FakeScenario), MqttLineSource(W-7), Topics.cs(토픽 이름은 설정값)
     Store/       LineStore
     Commands/    CommandService(번호 발급·대기·타임아웃)
     Mes/         IMesClient, FakeMesClient, MesRestClient(W-8)
     Options/     LineOptions(Mode fake|mqtt, Broker, MesBaseUrl, CameraUrls, CmdTimeoutSec, StaleSec, Operator)
  src/WpfHmi.App/   (net8.0-windows, UseWPF)
     App.xaml(.cs) Generic Host 시작, DI 등록
     appsettings.json (+ appsettings.Local.json, git 제외)
     Themes/ Colors.xaml, Typography.xaml, Controls.xaml(버튼·카드·표·뱃지), Converters
     Shell/  ShellWindow.xaml(공통 틀), ShellViewModel, TopBar·AlarmBanner·SideMenu (UserControl)
     Views/  MainView, WaferView, AlarmView, ManualView, StatsView, RecipeView + 부품(LineDiagram, WaferMapControl, KpiTile, BarRow, CameraPanel)
     ViewModels/ 아래 4절
  tests/WpfHmi.Tests/ (net8.0-windows — VM 테스트 때문) LineStore·FakeLineSource·CommandService·VM 테스트
  docs/ (키트 docs 복사)
```

## 3. NuGet 패키지 (nuget.org API로 2026-11-11 조회)
| 패키지 | 조회한 최신 안정 버전 | net8 지원 | 제안 |
|---|---|---|---|
| CommunityToolkit.Mvvm | 8.4.2 | net8.0 O | **8.4.2** |
| MQTTnet | 5.2.0.1603 (4.x 최신 4.3.7.1207) | net8.0 O | **R1과 같은 주 버전**으로 맞춤. v5는 ManagedClient가 없어 재연결을 직접 구현해야 함 → **R1과 확인 필요** |
| Microsoft.Extensions.Hosting | 11.0.0 (net10/11 대상, net8에서는 netstandard2.0으로 대체됨) / 10.x 최신 10.0.15 / 8.x 최신 8.0.1 | — | **8.0.1** 제안(.NET 8과 맞춤). 10.0.15의 net8 대상 여부는 **확인 필요** |
| (Hosting에 포함) Configuration.Json·Binder·Options | Hosting과 같은 버전 | | 별도 추가 불필요 |
| System.Text.Json | .NET 8 기본 포함 | | 추가 안 함 |
| 그래프 | ScottPlot.WPF 5.1.59 / LiveChartsCore.SkiaSharpView.WPF 2.0.5 | | **처음엔 안 씀**(Stats 막대는 XAML 도형으로). 필요해지면 하나만 |
| 테스트 | xunit 2.9.3 + xunit.runner.visualstudio 4.0.1(net8.0) + Microsoft.NET.Test.Sdk 18.11.1 / 또는 xunit.v3 4.0.3 | O | xunit v2 조합이 가장 무난. runner 4.x와 v2 호환 여부는 **확인 필요**(설치 후 `dotnet test`로 검증하고 고정) |
- 모든 버전은 `Directory.Packages.props`(중앙 관리)에 고정함.

## 4. 핵심 설계
### 4-1. ILineSource (가짜/진짜 교체)
```
interface ILineSource : IAsyncDisposable
  ConnectionState Connection {get;}            // Connected / Connecting / Disconnected
  event Action<ConnectionState> ConnectionChanged
  event Action<LineMessage> MessageReceived     // 하나의 판별 유니온: StateMsg, EquipMsg, DiscsMsg, EventMsg, AlarmsMsg, CountersMsg, PalletsMsg, LinksMsg, AckMsg
  Task StartAsync(CancellationToken) / StopAsync
  Task SendAsync(Command cmd)                    // cmdId는 CommandService가 붙임
```
- 이벤트는 백그라운드 스레드에서 발생함 → **LineStore가 Dispatcher로 UI에 반영**함(소스는 UI를 모름).
- 선택: `appsettings.json` `"Line": {"Mode": "fake"}` → DI에서 Fake/Mqtt 중 하나를 등록함. bat는 `--Line:Mode=fake`처럼 명령줄 인자로 덮어씀.
- MqttLineSource(W-7): 토픽 → 메시지 변환은 `ContractsMapper` 한 곳에서 함(Contracts가 오면 여기만 바꿈). 재연결은 지수 대기, 끊기면 Connection=Disconnected.

### 4-2. LineStore (현재 상태 한 곳)
- ObservableObject 싱글턴. 보관하는 것:
  - `State`(mode, run, recipe, ver, lot, uptime, holdReason)
  - `Equip` 사전(feeder·mainbelt·gate·station·robot·auxbelt·plotter·agv·cam1~3 → state/sub/disc/detail)
  - `Discs`(라인 위 원판 위치) / `Pallets`(A·B 칸, spare, bin)
  - `Counters`(지표 8개) / `ActiveAlarms`(ObservableCollection, 개수·최고 등급 계산 → 알람 요약·탭 배지·흐름 띠 색)
  - `RecentEvents`(최근 N건, 링 버퍼) / `LastInspection`(최근 검사 카드) / `Links`(연결 표)
  - `Connection` + `LastMessageAt` → `IsStale`(설정 StaleSec 초과 시 "오래됨")
- 메시지 하나 = 해당 부분만 교체함(retained 메시지는 전체를 교체). 갱신은 모두 `Dispatcher.InvokeAsync`로 처리함(UI 스레드를 막지 않음). 테스트에서는 동기 디스패처를 주입함.
- CommandService: 명령을 보낼 때 cmdId(세션 접두 + 순번)를 붙임 → PendingCommands에 둠 → ack(ACK/DONE/ERR)로 상태를 바꿈 → `CmdTimeoutSec` 초과 시 "응답 없음" 경고. VM은 결과를 `CommandResult` 문자열로 표시함.

### 4-3. 화면별 ViewModel
| VM | 데이터 | 명령 |
|---|---|---|
| ShellViewModel | 위쪽 띠(모드·운전·레시피·로트·연결 3개·시계·작업자), 위쪽 탭 6개·알람 배지, **공정 흐름 띠 9칸**(FlowNodeViewModel: 상태 한 줄·색), 알람 요약(최고 등급 1건) | 탭 이동, 알람 요약 → ③ |
| MainViewModel | 지표 8, LineDiagram(설비·원판 위치), 최근 검사, NG 마킹 중 카드, 카메라 탭, 이벤트 기록 6건 | RUN·PAUSE·DRAIN(확인 창), 작업자 신호(MAG_REFILLED·BIN_EMPTIED·PALLET_RETURNED) |
| WaferViewModel | 원판 목록(필터 번호·전체·NG만), 선택 원판 상세(다이 맵·이력·사진) ← IMesClient | DISC_REMOVED(확인 창), 엑셀(TODO R6) |
| AlarmViewModel | 활성 알람(LineStore) + 이력(IMesClient, 오늘) | ALARM_ACK(거부 이유 표시) |
| ManualViewModel | 자동/수동 상태, 장치 카드 6개(공급·주벨트 / 게이트·보조 / 로봇 / 플로터 / 카메라 / AGV) 상태·명령 로그 | SET_MODE(확인 창, 일시정지 중에만), MANUAL(device, action, value) — IsManual일 때만 CanExecute |
| StatsViewModel | 범위(이번 로트·오늘·전체), OEE 3요소, 불량 종류, 다이 위치별, 5분 수율, 설비 상태 시간, 보류 이력 ← IMesClient.GetKpi | 범위 전환 |
| RecipeViewModel | 레시피 목록·값 편집(이송·검사·로봇·마킹·자동 보류), 설비 연결 표(LineStore.Links) | RECIPE_SELECT(확인 창), 새 버전 저장(POST, TODO R6), v비교 |
- 공통: DeviceCardViewModel, WaferMapViewModel(D1~D4 상태), KpiTileViewModel.
- 화면 전환은 ContentControl + DataTemplate(VM→View)로 하고, VM은 싱글턴(돌아와도 상태 유지).

## 5. 공통 틀·테마
- **B안(11-11 확정)** ShellWindow Grid: 0행 위쪽 띠(48, `#2A2F37`) / 1행 위쪽 탭 6개(선택 = 파란 밑줄 3px, 알람 배지, 오른쪽 끝 "비상정지는 라인 옆 하드웨어 버튼") / 2행 공정 흐름 띠(64, 흰 바탕: 공급 ▶ CAM1 검사 ▶ 게이트 ▶ 받침 ▶ 로봇 ▶ OK·팔레트 / NG·마킹 ▶ 수거함 ▶ AGV, 칸 색 = 평소 회색·경고 노랑·알람 빨강 + ▲/■ 글자) + 오른쪽 끝 알람 요약(있을 때만, 누르면 ③) / 3행 화면(ContentControl). 시안: `화면설계/레이아웃후보/후보B.png`. 왼쪽 메뉴·별도 알람 띠는 없앰. ① 운전 화면의 라인 상태도는 흐름 띠와 겹치지 않게 원판 위치 중심으로.
- 위쪽 띠 연결 표시: 라인 컨트롤러·MES·MQTT ●(연결)/○ 회색(끊김), 시계는 고정폭.
- Themes:
  - `Colors.xaml` — CLAUDE.md 5절 색 토큰을 Color + SolidColorBrush로 정의(Brush.Bg, Brush.Panel, Brush.Border, Brush.Text, Brush.SubText, Brush.TopBar, Brush.Select, Brush.Ok, Brush.Ng, Brush.AlarmBg, Brush.Warn, Brush.WarnBg, Brush.Equip, Brush.Belt)
  - `Typography.xaml` — FontFamily.Ui = 맑은 고딕, FontFamily.Num = Consolas, 글자 크기 단계, 스타일 Text.Title/Label/Num/Unit
  - `Controls.xaml` — Button.Default/Primary(운전 초록)/Danger(원판 뺌)/Toggle, MinHeight 44; Card(Border 패널), Badge, StatusChip(위쪽 띠), DataGrid 표 스타일, TextBox 숫자 입력, ComboBox
  - `Converters` — 상태→브러시, 결과(OK/NG/UNKNOWN)→색·문구, bool→Visibility, 오래됨 표시
- 색만으로 구분하지 않음: 상태 문구(■ 알람, ▲ 경고, OK/NG/판정 불가)를 항상 함께 표시함.
- LineDiagram: Canvas에 설비 박스·벨트·원판 원을 배치함. 원판 위치는 location → 좌표 테이블로 정하고, mainbelt는 posMm 비율로 x를 보간함.

## 6. 가짜 라인 시나리오 (FakeLineSource)
- 설정값(`Fake` 섹션): 틱 간격, 원판 투입 주기(예: 8 s), OK/NG/판정 불가 비율, 매거진 수, 수거함 최대, 팔레트 칸 수 4, 랜덤 시드(재현용). 숫자는 화면설계 예시를 기본으로 하되 **실물값 아님** 표시.
- 원판 한 장 (번호 순): `DISC_FED`(매거진-1) → mainbelt posMm 증가 → CAM1 지점 `INSPECTED`(다이 4개 상태·각도·procMs) 또는 `INSPECT_FAIL` → gate 열림/닫힘 → station 도착 → robot `PICKED` → OK: `PLACED` pallet A-n / NG·불가: `PLACED` auxbelt → `MARK_START`/`MARK_DONE`(NG만) → `BINNED`(수거함+1).
- 동시 진행: 벨트에 원판 2~3개가 겹쳐서 흐름(대기열).
- 팔레트: A가 4/4가 되면 FULL → 다음은 B에 적재, `AGV_SWAP`(SWAPPING → 몇 초 뒤 A 빈 팔레트, spare-1). spare가 0이면 경고.
- 알람·경고 (가끔/조건):
  - 경고 `STATION_DELAY` 받침 도착 지연(랜덤 확률)
  - 경고 원판 번호 못 읽음
  - 알람 `BIN_FULL` 수거함 가득 → 로봇 NG 작업 멈춤. 작업자 신호 BIN_EMPTIED 전에는 ALARM_ACK가 ERR("원인 남아 있음")
  - 알람 `FEED_JAM` 공급 걸림(낮은 확률), 매거진 0 → 공급 대기 경고 → MAG_REFILLED로 해소
  - SPC: 같은 다이 위치 NG 3연속 → `HOLD`(run=HOLD) → 일정 시간 뒤 또는 확인 후 `RESUME`
- 명령 응답: RUN/PAUSE/DRAIN 상태 전이(DRAIN: 공급 멈추고 남은 원판 처리 후 STOPPED), SET_MODE MANUAL은 PAUSED가 아니면 ERR, MANUAL은 MANUAL 모드가 아니면 ERR, 정상이면 ACK → 0.5~2 s 뒤 DONE.
- 시험용 "빠른 시나리오" 옵션: 시작 직후 수거함 7/8, 팔레트 A 3/4로 두어 알람·만재를 금방 보게 함.
- FakeMesClient: 생성된 이벤트를 메모리에 쌓아 원판 목록·이력·알람 이력·KPI를 계산함 → ②③⑤가 의미 있는 숫자를 보여 줌.

## 7. 단계별 진행과 확인 방법 (키트 W-2~W-8과 맞춤)
| 단계 | 내용 | 확인 방법 |
|---|---|---|
| W-2 뼈대 | wpf_hmi에 키트 복사, sln·3개 프로젝트, Directory.Packages.props, 테마, Shell(위쪽 띠·탭·공정 흐름 띠·알람 요약·빈 화면 6), appsettings, run_hmi_fake.bat, 테스트 1개 | bat 더블클릭으로 창이 뜸, 탭 6개 전환, `dotnet test` 통과, 스크린샷을 Main.png와 나란히 비교 |
| W-3 가짜 라인+① | Models, ILineSource, FakeLineSource, LineStore, CommandService, MainView 전체 | 원판이 상태도에서 움직임, 지표 증가, 운전/일시정지가 ack 표시와 함께 동작, 수거함 가득 → 흐름 띠 수거함 칸 빨강·알람 요약·탭 배지, 테스트: Store 갱신·명령 타임아웃·시나리오(시드 고정) |
| W-4 ②③ | WaferView·AlarmView, FakeMesClient | 목록 선택 → 다이 맵·이력, NG만 필터, 수거함 비우기 전 [확인]이 거부 이유를 보여 주고 비운 뒤 해제됨 |
| W-5 ④⑥ | ManualView·RecipeView, 확인 창 | 자동일 때 버튼 잠김 → 일시정지·수동 전환 후 활성, 명령 로그 표시, 레시피 선택 확인 창 |
| W-6 ⑤ | StatsView(XAML 막대), IMesClient.GetKpi | 범위 탭 전환, 가짜 데이터와 숫자 일치(테스트로 계산 검증) |
| W-7 MQTT | R1 Contracts·토픽 반영, MqttLineSource, 재연결·오래됨 | 로컬 Mosquitto + 가짜 발행 스크립트, 브로커 끄고 켜기 → ○/● 전환, R1 가짜 장치 컨트롤러와 원판 한 장 끝까지 |
| W-8 MES·카메라 | MesRestClient, MJPEG 표시 | R6 서버로 ②③⑤⑥ 조회, 카메라 탭 전환 |
- 단계마다: 실행 방법·확인 방법·남은 일을 한국어로 짧게 보고, R1 검토용 작업 보고를 씀.

## 8. 남은 확인·결정 (지어내지 않음)
- TODO(R1): 토픽·필드 이름·retained, Contracts 배포 방식(NuGet/프로젝트 참조), MQTTnet 주 버전, 수동 명령 ↔ 신호표 1:1, `line/discs` 발행 가능 여부, KPI 발행 주체
- TODO(R6): MES 주소·REST 형식, 사진 저장 위치, 엑셀
- TODO(R3·R4·R5): 카메라 MJPEG 주소·포트
- 결정(11-11): .NET 8 SDK 따로 설치 안 함 → SDK 10.0.301로 net8.0 대상 빌드. 키트는 wpf_hmi에 복사함

## 9. 신호표 v0.3·상태기계 v0.1 반영 (알람·작업자 신호·운전 모드)

### 9-1. 운전 모드 — 두 축으로 나눔
| 축 | 값 (상태기계 1절) | 위쪽 띠 표시 | 비고 |
|---|---|---|---|
| **운전 상태** | 시작 준비 / 운전 / 일시정지 / 비우기 / 정지 가능 / 알람 / 비상정지 | `시작 준비`(회색) · `운전 중`(초록) · `일시정지`(회색) · `비우기 중`(회색) · `정지 가능`(회색) · `■ 알람`(빨강) · `■ 비상정지`(빨강) | 데이터목록 초안의 `run`(RUNNING/PAUSED/DRAINING/STOPPED/HOLD)보다 상태기계가 기준 → **TODO(R1)**: Contracts 열거형을 상태기계 7개로 맞춰 달라고 요청 |
| **조작 모드** | 자동 / 수동 | `모드 자동` / `모드 수동` | 상태기계에 수동 모드가 없음 → **TODO(R1)**: 수동 모드를 운전 상태와 별도 축으로 둘지(제안: 일시정지·정지 가능일 때만 수동 전환 허용) |
| 보류(HOLD) | MES 자동 보류 | 운전 상태 옆 `▲ 공급 보류` 칩 | 신호표는 `SPC_ALARM` = ▲ 경고·운전 계속, 화면설계·MES는 "공급 자동 보류" → **TODO(R1·R6)**: 보류가 공급만 멈추는지(운전 상태는 유지) 확정 |

운전 상태별 메인 버튼 활성 (상태기계 1절 전이 기준, 최종 판단은 R1이 ack로):
| 운전 상태 | 운전 | 일시정지 | 비우기 | 작업자 신호 |
|---|---|---|---|---|
| 시작 준비 | – | – | – | 가능 |
| 운전 | (현재) | O | O(확인 창) | 가능 |
| 일시정지 | O | (현재) | – | 가능 |
| 비우기 | O | – | (현재) | 가능 |
| 정지 가능 | O | – | – | 가능 |
| 알람 | – (알람 화면에서 확인) | – | – | 가능 |
| 비상정지 | – (하드웨어 해제 후 `RESUME` → 알람 상태) | – | – | – |
- 화면에서 막아도 **진짜 허가는 R1**: 버튼은 막되, 보낸 명령이 ERR이면 이유를 그대로 표시.
- `RESUME`(비상정지 해제)을 WPF 버튼으로 둘지 하드웨어로만 둘지 → **TODO(R1)** (지금 계획: WPF에 버튼 없음, 설계 메뉴 하단 문구 "비상정지는 라인 옆 하드웨어 버튼").
- `DRAIN 완료` → "정지 가능" + 이벤트 기록 "비우기 완료 — 라인 안 원판 0".

### 9-2. 작업자 신호 (신호표 3절)
| 신호 | 화면 위치 | 확인 창 | 결과 표시 |
|---|---|---|---|
| `RUN` / `PAUSE` | ① 운전 조작 | 없음 | ack → 버튼 아래 결과 줄 |
| `DRAIN` | ① | **있음** "공급을 멈추고 남은 원판을 끝까지 처리합니다" | |
| `ALARM_ACK,알람ID` | ③ 활성 알람 [확인] | 없음 | ERR 이유(예: "수거함이 아직 가득") 카드 안에 표시 |
| `DISC_REMOVED,번호` | ② 원판 상세 [원판 뺌 신호], ③ 알람 카드(원판 관련 알람일 때) | **있음** "#09 원판을 손으로 뺐습니까? 대기열에서 지웁니다" | |
| `MAG_REFILLED` | ① 작업자 신호 ▾ | 없음 | |
| `BIN_EMPTIED` | ① 작업자 신호 ▾ | 없음 | |
| `PALLET_RETURNED` | ① 작업자 신호 ▾ | 없음 | [잠정] |
- ③ 알람 카드의 "조치" 문구에 해당 작업자 신호 버튼을 바로 붙임(예: `BIN_FULL` 카드 → [수거함 비움] 신호 → [확인]). 순서: 원인 처리 신호 → 확인.

### 9-3. 알람·경고 목록 (상태기계 1절, 신호표 8절)
■ 알람 11 (공급·게이트·로봇 새 작업 멈춤, 확인 필요):
| 코드 | 화면 제목 | 조치 문구(신호표 8절 요약) | 원판 뺌 버튼 |
|---|---|---|---|
| `FEED_JAM` | 공급 걸림 | 출구에 걸린 원판을 빼고 확인 (검사 전이라 원판 뺌 신호 불필요) | – |
| `EXIT_STUCK` | 출구 센서 계속 막힘 | 출구 원판 제거 후 확인 | – |
| `CAM1_STALE` | 카메라1 영상 없음 | USB 확인 → 영상 복구 후 확인. 그동안 지나간 원판은 판정 불가 | – |
| `GATE_PASS` | 게이트 통과 실패 | 원판을 게이트 뒤로 밀어 보냄 → 닫힘 후 확인 (뺐다면 원판 뺌 신호) | O |
| `STATION_ARRIVE_FAIL` | 받침 도착 실패 | 걸린 원판 제거 → 원판 뺌 신호 → 확인 | O |
| `PICK_FAIL` | 로봇 집기 2회 실패 | 원판 제거 → 원판 뺌 신호 → 확인 | O |
| `PLOTTER_FAULT` | 마킹 중 플로터 멈춤 | 펜 올림 확인 → 리셋·원점 → 확인 (남은 다이만 다시 찍음) | – |
| `MARK_CAL` | 점 3장 연속 다이 밖 | 시험지로 보정 다시 → 확인 | – |
| `BIN_FULL` | 수거함 가득 | 수거함 비움 → [수거함 비움] 신호 → 확인 | – |
| `COMM_LOST` | 통신 끊김 (장치명) | 선·전원 확인 → 재연결 후 확인. 로봇이 원판을 든 채면 위치 먼저 확인 | – |
| (코드 미정) | 카메라2가 원판을 못 찾음 | **TODO(R1)** 코드 이름 | – |

▲ 경고 (기록하고 운전 계속): `ID_MISMATCH` · `DISC_LOST` · `CAM3_STALE`(짧을 때, 길면 알람) · 집기 실패 1회 · 마킹 마크 실패 · 점 한 장 다이 밖 · `SPC_ALARM` · 노치 방향 ±10° 초과 · 받침 도착 지연(화면설계 예시) · 매거진 비었음(`MAG_EMPTY`) · 예비 팔레트 없음(`NO_SPARE`).
- 경고 코드 이름이 없는 것들은 **TODO(R1)**. 화면 문구는 이 표를 기준으로 하고, 코드 → 제목·조치 문구 표는 `appsettings`가 아닌 **Core의 사전 한 곳**(AlarmCatalog)에 둠. 모르는 코드가 오면 코드 그대로 + 받은 detail 표시.
- 알람 요약(흐름 띠 오른쪽 끝): 알람이 하나라도 있으면 빨강(가장 최근 알람 1건 + 개수), 경고만 있으면 노랑. 해당 설비 칸도 같은 색.
- 카메라 "모름" 상태(영상 끊김): 상태도에서 해당 칸을 빗금/회색 "?"로, "비었음"으로 그리지 않음.

### 9-4. 가짜 라인 시나리오 보강 (6절에 추가)
- 시작 시 "시작 준비"(2~3 s, 장치 READY 이벤트) → 운전.
- 오류 넣기: 설정의 확률 + **개발용 단축키(Ctrl+Shift+F1~)로 신호표 8-7절 오류 15종 중 하나를 즉시 발생** — 알람 화면·확인 거부 흐름을 시험하기 위함. 가짜 모드에서만 동작.
- 원인 남음 판정: `BIN_FULL`은 BIN_EMPTIED 전, `COMM_LOST`·`CAM1_STALE`은 복구 시간 전, `STATION_ARRIVE_FAIL`·`PICK_FAIL`·`GATE_PASS`는 DISC_REMOVED 전 → ALARM_ACK에 ERR + 이유.
- 대기열 번호 맞추기: 가끔 `ID_MISMATCH`(그 원판 UNKNOWN), DISC_REMOVED 시 대기열 삭제.
- 비우기: 공급 멈춤 → 남은 원판 처리 → "정지 가능" + `DRAIN 완료`.

### 9-5. W-2(뼈대)에 반영한 것
- Core에 열거형만 먼저: 운전 상태 7개(상태기계), 조작 모드 2개, 알람 등급 2개 + 한국어 표시 문구. 위쪽 띠는 이것으로 그림.
- 알람 요약·흐름 띠는 모양만(데이터 없음 → 칸 상태 "-", 요약 숨김). 미리 보기는 `--Ui:PreviewSample=true`.
- **11-11 레이아웃 B안으로 변경**: 왼쪽 메뉴 → 위쪽 탭, 알람 띠 → 공정 흐름 띠 + 알람 요약. 흐름 순서는 Core `LineFlow`(테스트 있음).

## 10. 진행 기록

### W-3 (11-11) 가짜 라인 + ① 운전 화면 — 완료
- Core
  - `Models/LineModels.cs`: 임시 모델(데이터목록 초안 기준), `AlarmCatalog`(9-3 표)
  - `Sources/ILineSource`, `Fake/FakeLine`(한 걸음씩 도는 시뮬, 시드 재현)·`FakeLineSource`(타이머)
  - `Store/LineStore`(현재 상태, UI 스레드 반영)·`CommandService`(번호·받음·완료/거부/응답 없음)·`EventText`(문구 한 곳)
- 가짜 라인이 하는 것
  - 원판 흐름: 시작 준비 2 s → 공급 → 검사 → 게이트 → 받침 → 로봇 → 팔레트 / 보조 벨트·마킹 → 수거
  - 팔레트 만재 → AGV 교환, 예비 0 → 경고
  - 알람·경고: 확률로 생기거나 개발용 단축키 Ctrl+Shift+F1~F12로 바로 일으킴 (목록은 "가짜 라인" 칩에 마우스를 올리면 나옴)
  - 원인이 남아 있으면 확인 거부, 같은 번호 명령은 다시 실행 안 함
  - 비우기 → 정지 가능, 운전 중 수동 전환 거부
- 화면
  - ① 운전: 지표 8, 원판 위치 상태도, 운전 조작(운전 상태별 활성, 비우기 확인 창, 작업자 신호 ▾, 최근 명령 결과), 최근 검사 웨이퍼 맵, 최근 NG, 카메라 자리, 이벤트 기록 6줄
  - 공통 틀: 흐름 띠 9칸·알람 요약·탭 배지·위쪽 띠가 LineStore로 바로 갱신
- 확인
  - 테스트 31개 통과 (가짜 라인 11, 상태 보관·명령 8 등)
  - UI 자동화: 일시정지 → "완료"·버튼 비활성, 운전 → "완료"; 빠른 시나리오에서 수거함 가득 → ■ 알람 칩·탭 배지·요약·수거함 칸 빨강, 알람 중 운전 버튼 비활성
  - 화면: `screenshots/W3_운전화면.png`, `W3_알람상태.png`
- 실행 옵션 예: `run_hmi_fake.bat --Fake:SpeedFactor=3 --Fake:FastScenario=true` (3배속, 수거함·팔레트 거의 찬 상태로 시작)
- 남은 것 / 주의
  - 배속을 올리면 가짜 이벤트 시각이 실제 시계보다 앞서감 (1배속에서는 같음)
  - 상태도의 벨트 속도·좌표는 화면용 시작값. 실물값은 TODO(R1·R2)
  - 연결 끊김 "오래됨" 표시는 W-7(MQTT)에서
  - 카메라 영상은 W-8, 원판 이력 보기 링크는 W-4

### W-3 보완 (11-11) 운전 화면 수정
- 라인 상태도: 캔버스 940 × 290으로 다시 배치(빈 공간 줄임), 원판 40 px·번호 14 pt, 안쪽 색(흰색 검사 전 / 연초록 OK / 연주황 NG / 회색 판정 불가) + 아래 글자(OK·NG·불가), 팔레트 칸 36 px
- 최근 검사: 웨이퍼 맵 132 px·다이 글자 키움, NG 줄은 내용과 "마킹: …"을 두 줄로
- 이벤트 기록: 스크롤로 최대 200건, 알람 줄 연빨강·경고 줄 연노랑 바탕, [전체 / 알람·경고만] 거르기, 긴 줄은 마우스를 올리면 전체 글
- 경고 글자색은 노랑 바탕에서 읽히게 어두운 노랑(`B.WarnText` #8A6200) 추가

### W-3 보완 2 (11-11) 카메라 칸·공통 틀
- 카메라: 이벤트 기록 옆(왼쪽 아래)으로 옮겨 크게. 16:9 영상 자리 + 왼쪽 위 "CAM1 검사 · R3", 가운데 "영상 연결 전 / TODO(R3) 영상 주소 합의", 오른쪽 아래 "○ 연결 전". 비율·주소는 담당과 합의 후
- 최근 검사: 오른쪽 칸 남는 높이를 웨이퍼 맵이 채움(최대 230 px), 결과 글자 위·최근 NG 아래
- 흐름 띠: 9칸이 폭을 고르게 나눔, 이름 14 pt·상태 13 pt, 상태 글자색도 경고·알람이면 색, 잘리면 마우스를 올려 전체 글
- 알람 요약: 늘 같은 자리(폭 260). 없으면 회색 "알람·경고 없음", 경고 노랑, 알람 빨강
- 가짜 라인의 흐름 띠 상태 글자를 칸에 맞게 짧게 (예: "적재 #05→A-4", "■ 가득 16/16"). 실제 글자는 R1이 정함 TODO(R1)

### 보완 3가지 (11-11)
1. **예외 처리·로그**
   - 화면 오류는 한국어 안내 창을 띄우고 화면은 계속 켜 둠. 백그라운드·작업 오류는 로그에 남김. 시작에 실패하면 안내 후 종료
   - 가짜 라인 루프가 멈추면 연결 끊김(○)으로 표시하고 로그에 남김 (`ILineSource.Error`)
   - 로그 파일: `logs/날짜.log` (`run_hmi_fake.bat`은 `wpf_hmi\logs`). 남기는 것: 시작·종료, 연결 상태, 운전 상태, 알람 발생·해제, 명령 보냄·완료·거부·응답 없음, 작업자 신호
   - 설정: `Log:Dir`, 남길 수준은 `Logging:LogLevel`
2. **ViewModel 테스트 24개 추가 (전체 55개)**
   - 운전 상태별 버튼 7가지, 수동 모드일 때 운전 버튼
   - 비우기 확인 창 예/아니오, 작업자 신호는 확인 창 없이 보냄
   - 지표·가동 시간 형식, 웨이퍼 맵 칸 순서·색, 이벤트 거르기, 카메라 담당 표시
   - 알람 요약·탭 배지(없음/경고/알람), 위쪽 띠, 흐름 띠 칸, 알람 요약 → 알람 화면
3. **해상도 확인**: 1366×728(1366×768 화면 최대화), 1440×900, 1920×1040 스크린샷 (`screenshots/해상도_*.png`)
   - 창 최소 높이 760 → 700. 화면이 기본 창(1440×900)보다 작으면 자동 최대화, `Ui:StartMaximized=true`면 항상 최대화
   - 왼쪽 상태도 : 아래 줄 = 2 : 1 (아래 최소 150)
   - 운전 조작 설명 문구는 버튼 툴팁으로 옮김 (꺼진 버튼에서도 보임)
   - 벨트 이름표를 원판이 지나가지 않는 자리로 옮김 (원판 결과 글자와 겹침 해결)
   - 1366에서는 상태도·웨이퍼 맵이 작아지지만 잘리지는 않음. 현장 PC 해상도가 정해지면 다시 확인

### W-4 (11-11) ② 웨이퍼 맵·이력 + ③ 알람 — 완료
- Core
  - `Mes/IMesClient`: 원판 목록·원판 하나·알람 이력 조회 (데이터목록 초안 3절 REST 제안 기준, TODO(R6))
  - `Mes/FakeMesClient`: 가짜 MES. 라인 메시지를 받아 원판 이력(투입·검사·로봇·마킹·수거·반출·제거)과 알람 이력(발생·확인·해제·처리자)을 메모리에 모음
  - 임시 모델 `LineEvent`에 `AlarmId`·`User`(처리자) 추가. TODO(R1): Contracts에 같은 정보 요청
  - `LineStore.AlarmsChanged`: 알람 목록을 다 바꾼 뒤 한 번만 알림 (카드가 다시 만들어져 거부 이유가 사라지던 문제 해결)
- ② 웨이퍼 맵·이력
  - 원판 목록: 번호 찾기("07"·"#07"), [전체/NG만], 엑셀(TODO(R6), 비활성)
  - 고른 원판: 결과·로트·레시피·지금 위치, 다이 맵, 판정 사진 자리(TODO(R3·R5·R6)), 단계별 이력(안 일어난 단계는 회색 "대기")
  - [원판 뺌 신호]: 라인에 있는 원판만, 확인 창 → DISC_REMOVED
  - 운전 화면 "원판 이력 보기 →"로 바로 이동
- ③ 알람
  - 지금 걸린 알람·경고 카드: 알람이 위, 조치 문구, 조치 신호 버튼(예: [수거함 비움]), [#09 원판 뺌](원판을 빼야 하는 알람), [원판 이력], [확인]
  - [확인] → ALARM_ACK. 원인이 남아 있으면 거부 이유가 카드에 남음
  - 알람 이력(오늘): 구분·발생·내용·확인·해제·처리자·원인·메모. 메모 입력·엑셀은 MES 기능 TODO(R6)
- 확인
  - 테스트 67개 통과 (가짜 MES 4, 웨이퍼 VM 4, 알람 VM 4 추가)
  - 실행: 수거함 가득 알람 → [확인] → "거부: 수거함이 아직 가득합니다 (16/16)…" 카드에 표시. 웨이퍼 화면 목록·맵·이력 표시
  - 화면: `screenshots/W4_알람화면.png`, `W4_알람확인거부.png`, `W4_웨이퍼화면.png`
- 남은 것: 실제 MES REST·사진·엑셀은 W-8. 알람 이력 기간은 "오늘"만

### W-4 보완 (11-11)
1. **버그: 목록이 새로 고쳐질 때마다 맨 위로 튐** → 원판 목록·알람 이력을 통째로 바꾸지 않고, 빠진 줄 지우기·새 줄 끼우기·바뀐 줄 내용만 고치기. 스크롤 위치와 선택이 그대로 남음
   - 고르던 원판이 거르기로 빠지면 남은 목록의 첫 원판을 고름
2. **새 알람 깜빡임 + 경과 시간**: 아직 알람 화면에서 안 본 새 알람·경고가 있으면 흐름 띠 오른쪽 알람 요약이 깜빡이고 "새 알람 · 열기 →". 알람 화면을 열면 멈춤. 알람 카드에 "2분 12초째"
3. **요약·거르기**: 원판 목록 위 "전체 · OK · NG · 판정 불가 · 검사 전" 개수(전체 기준). 알람 이력 [오늘 / 최근 1시간]·[전체 / 알람만] + "n건 · 알람 · 경고 · 걸려 있음"
4. **웨이퍼 맵 불량 위치 점**: 불량 다이 칸 안에 위치 점. 가정 = 스티커 25 mm 중심 기준, x 오른쪽 +, y 위쪽 +, 다이 한 칸 12.5 mm (`DieCell.ToCell`) → 11-16 실물 다이 8.5 mm로 바꿈 (아래). TODO(R3): 위치 기준 합의
   - 가짜 라인의 불량 위치도 그 다이 칸 안에서 만들도록 맞춤
- 테스트 84개 통과 (17개 추가)
- 화면: `screenshots/W4_웨이퍼화면.png`(NG만, 점 표시), `W4_알람확인거부.png`(경과 시간·거르기·요약)
- 참고: 배속을 올리면 가짜 알람 시각이 실제보다 앞서 경과 시간이 짧게 보임 (1배속에서는 정확)

### W-5 (11-11) ④ 수동 점검 + ⑥ 레시피·설비 — 완료
- ④ 수동 점검
  - 위 띠: 지금 모드 설명 + [자동]·[수동]. 자동 → 수동은 일시정지·정지 가능 상태에서만, 확인 창 → SET_MODE. 수동 모드면 노랑 띠
  - 장치 카드 6개(공급·주 벨트 / 게이트·보조 벨트 / 로봇 / XY 플로터 / 카메라 / AGV). 버튼은 수동 모드에서만 켜짐 → MANUAL {device, action, value}
  - 벨트 속도 입력(숫자만, 허용 범위 TODO(R2)), 로봇 자세 이동 목록 = dev/robot_teach/data/poses.yaml 이름(가상 예시, `Line:RobotPoses`, TODO(R4))
  - 카드마다 상태 줄(LineStore 설비 상태)과 최근 명령 3개("게이트 열기 · 완료" / "거부: 이유")
  - 수동 동작 목록은 Core `ManualActions` (데이터목록 초안 2절). TODO(R1): 신호표 장치 명령과 1:1 확인
- ⑥ 레시피·설비
  - 레시피 목록(사용 중 표시) → 묶음별 값(이송 R2 · 검사 R3 · 로봇 R4 · 마킹 R5 · 자동 보류 R6). 바뀐 칸 노랑, 숫자가 아니면 빨강
  - [v2와 비교](이전 버전 값, 다르면 파랑 굵게), [되돌리기], [새 버전으로 저장](확인 창, 기존 버전은 그대로 → v4), [다음 로트에 사용](확인 창 → RECIPE_SELECT)
  - 설비 연결 표(line/link): 장치·담당·연결·상태·응답. 주소는 "가짜 장치"로만(실물 주소 지어내지 않음), [다시 연결]은 명령이 정해지지 않아 꺼 둠 TODO(R1)
  - 레시피 항목·값은 코드가 아니라 `fake_recipes.json`(화면설계 예시 값, 실물값 아님) — 진짜는 MES REST TODO(R6)
- 가짜 라인 추가: 수동 동작(밀대·FEED·벨트 운전/정지/속도·게이트·보조 벨트·로봇 자세·그리퍼·플로터·AGV 교환·CAM1 시험 촬영), 설비 연결 목록(통신 끊김이면 아두이노 ○), 레시피 선택(운전 중이면 로트가 끝나 정지 가능이 될 때 적용)
- 확인
  - 테스트 101개 통과 (17개 추가)
  - UI 자동화: 자동 운전 중 장치 버튼 꺼짐 → 일시정지 → [수동] → 확인 창 [예] → 버튼 켜짐 → 게이트 열기·그리퍼·시험 점·도크 A 교환 모두 "완료"
  - 화면: `screenshots/W5_수동_자동중.png`, `W5_수동_수동모드.png`, `W5_레시피설비.png`
- 남은 것: 관절 각도 표시(R4 데이터), 실제 레시피 REST(W-8), 다시 연결 명령(R1)

### W-6 (11-12) ⑤ 통계·OEE — 완료
- Core: `Mes/Kpi.cs`(KpiReport·범위 이번 로트/오늘/전체), `IMesClient.GetKpiAsync` (GET /kpi 제안, TODO(R6))
- 가짜 MES 계산 (`FakeMesClient.Kpi.cs`): 판정 수·OK·NG·판정 불가, 불량 종류(많은 순), 다이 위치별, 5분 묶음 수율, 설비 상태 시간(최근 15분, 공급·로봇·플로터·AGV를 가동/대기/고장으로), SPC 이력(해제까지 걸린 시간). OEE는 라인의 최근 지표를 그대로 씀 — 계산 주체 TODO(R1·R6)
- 화면: 카드 6개(화면설계 Stats.png). 그래프 라이브러리 없이 도형(막대 = 두 칸 비율, 다이 = 진하기). 화면을 보는 동안 2초마다 새로 조회
- 5분 수율 빨강 기준은 임시 값 `Ui:YieldWarnPct`(70 %) — 목표 수율은 팀이 정함
- 테스트 110개 통과 (9개 추가: 숫자끼리 맞는지, 설비 시간 나눔·15분 창, SPC 해제 시간, 로트 거르기, 화면 문구·색)
- 화면: `screenshots/W6_통계화면.png` (4배속 70초, SPC 오류 넣기 1회)
- 탭·거르기 버튼의 키보드 점선 테두리 없앰

### 정리·수정 (11-12) — 팀원 결과 기다리는 동안
- 가짜 라인 이벤트 시각을 실제 시계로 (배속이어도 위쪽 시계·알람 경과 시간·5분 수율이 맞음). 테스트는 시뮬 시각 그대로
- 흐름 띠 로봇 칸: 자세 이름만(그리퍼 닫힘이면 "· 잡음") → 잘리지 않음
- 레시피 고르기 칸 넓힘, 항목 이름·"이전:" 글자 줄바꿈
- 목록 줄(이벤트·원판·알람 이력·레시피)이 화면 읽기 프로그램에서 형식 이름 대신 내용으로 읽히게
- 안 쓰는 코드 정리: 빈 화면 대체 템플릿·PlannedStep, 안 쓰는 속성·using
- `CLAUDE.md`: 2절 기술(고정 버전), 3절 실제 폴더 구조, 4절 알람 요약 동작, 7절 실행·시험(옵션·단축키·로그·테스트·화면 크기) 새로 씀
- `docs/WPF_데이터목록_v0.2.md`: v0.1 초안을 지금까지 결정으로 고침 → **R1·R6에게 보낼 문서** (0절 바뀐 것, 5절 물어볼 것)
- 테스트 110개 통과, 화면: `screenshots/수정_운전화면.png`, `수정_레시피.png`

### 디버깅 4가지 (11-12) — 팀원 결과 받기 전
1. **오류 넣기 12종 + 비상정지 회복 테스트** (`tests/FaultRecoveryTests.cs`, 19개)
   - 경고 4종(받침 지연·집기 1회 실패·번호 불일치·같은 위치 불량): 운전 계속, 확인하면 사라짐, 원판은 계속 처리
   - 알람(공급 걸림·마킹 보정): 알람 중 새 공급 없음 → 확인 → 운전
   - 카메라1 끊김·통신 끊김: 복구 전 [확인] 거부("카메라1 영상이 아직 없습니다" 등) → 복구 뒤 확인 → 운전. 끊긴 동안 지나간 원판은 판정 불가
   - 집기 2회 실패: 1회째 경고·재시도, 2회째 알람 → 원판 뺌 전 거부 → 뺌 → 확인
   - 플로터 멈춤: 마킹 중 원판이 멈춰 있다가 확인 뒤 이어서 마킹·수거
   - 알람 두 개면 둘 다 확인해야 운전
2. **비상정지·시작 준비·알람 중 화면** (가짜 라인에 비상정지 추가: Ctrl+Shift+E 누름, Ctrl+Shift+R 해제)
   - 비상정지: 모든 장치·원판 멈춤, 운전·수동 전환 거부 → 해제 → "비상정지 해제됨" 알람 → 확인 → **일시정지**(바로 운전하지 않음) → 운전
   - **버그 고침**: 비상정지 중에는 명령 결과(완료·거부)를 안 보내 화면에 "응답 없음"이 뜰 뻔함
   - 비상정지면 흐름 띠 오른쪽 알람 요약이 "■ 비상정지"를 먼저 보여 줌
   - ④ 수동 화면 문구: 알람·비상정지·시작 준비일 때 맞는 안내 (전에는 "자동 운전 중(■ 알람)"으로 나옴)
   - 시작 준비 중 운전 버튼 모두 꺼짐 확인
3. **연속 조작·확인 창 중 알람**
   - 운전 명령(운전·일시정지·비우기) 결과를 기다리는 동안 세 버튼을 잠깐 잠금 → 40번 빠르게 눌러도 14번만 보내지고 상태가 맞음 (전에는 40번 다 보내짐)
   - 비우기 확인 창이 떠 있는 동안 알람이 생겨도 화면은 계속 갱신, [예] 뒤에는 라인이 "운전 또는 일시정지 중에만 비울 수 있습니다"로 거부하고 이유가 보임
- 테스트 129개 통과, 화면: `screenshots/상태/`
4. **30분 오래 돌리기** (5배속, 원판 782장 처리, 1분마다 탭 바꾸기, 기록 `docs/오래돌리기_2026-11-12.csv`)
   - 작업 메모리: 시작 124 MB → 9분 192 MB → 30분 197 MB. 처음에 늘다가 멈춤, 계속 새는 모습 없음
   - 핸들 537~552, 스레드 13~20으로 그대로. CPU 30분 동안 218초(한 코어의 약 12 %, 5배속 기준)
   - 로그: 오류·치명 0건, 경고 96건(받침 도착 지연 47 · 번호 불일치 24 · 집기 1회 실패 23 · 같은 위치 불량 2), 정상 종료
   - **남은 문제**: 경고는 [확인]을 눌러야 사라지므로 오래 돌리면 활성 경고가 계속 쌓임(30분에 96개). 신호표는 경고 = "기록하고 계속 운전"이라 확인이 꼭 필요하지는 않음 → 처리 방법 결정 필요

### 같은 경고 묶기 (11-12, 오래 돌리기 결과로 결정)
- ▲ 경고는 같은 코드끼리 카드 한 장("받침 도착 지연 ×47", "처음 10:16:20부터 47번", 경과 시간은 처음부터). ■ 알람은 묶지 않음(하나하나 원인 처리)
- [확인]하면 묶인 알람 번호마다 ALARM_ACK (라인 약속은 그대로). 알람 이력은 한 건씩 그대로
- 탭 배지·알람 요약도 묶음 기준("▲ 2" = 2종). 묶음 규칙은 Core `AlarmGroup` 한 곳
- 데이터목록 v0.2: 1-3절에 설명, 5절 9번에 "경고도 확인이 필요한지 / R1이 묶어 보낼지" 질문 추가
- 테스트 134개 통과, 화면: `screenshots/상태/경고묶음_알람화면.png`

### 개발 잠시 중단 (11-12)
- W-1~W-6 완료 상태에서 멈춤. 팀원과 의논·앞으로 방향·WPF 사용법은 Cowork에서 진행
- 인계 문서: `docs/WPF_인계_Cowork_2026-11-12.md` (현재 상태·결정 기록·화면·사용법·의논할 것·남은 일·재개 방법)
- 대표 화면 그림: `docs/화면_현재/` (screenshots 폴더는 git 제외라 문서용으로 복사)

### 불량 위치 점을 실물 다이에 맞춤 (11-16)
- 검사 대상 = `기획/검사대상_웨이퍼시편/웨이퍼시편_사각스티커_v0.2` (스티커 25 mm, 다이 2×2 · 한 변 8.5 mm · 간격 2 mm, `wafer_v02.py`) 확인
- 전: 스티커를 12.5 mm 네 칸으로 나눠 점을 찍음 → 다이 한가운데 불량이 칸 가운데에서 비켜 보임
- 후: 웨이퍼 맵 칸 하나 = 실제 다이 한 개(중심 ±5.25 mm, 8.5 mm). 다이 밖(간격·테두리) 값은 칸 끝으로. 치수는 Core `Models/StickerGeometry` 한 곳
- 가짜 라인 불량 위치도 실제 다이 안(중심에서 1.0~9.5 mm)에서 만듦. 다이 순서(D1 왼쪽 위 → 시계 방향)·좌표 방향은 원래 스크립트와 같았음
- 좌표 원점·방향·단위는 여전히 TODO(R3) 합의
- 테스트 135개 통과

### W-7 시작 (11-17) — 계획 `docs/WPF_W7_계획.md`
- R1 PR #4 병합 (`contracts/dotnet` 공통 타입, `line_controller`). R1 최종 회신(11-17)을 계획서에 반영

### W-7 7-1 명령 규칙을 R1 합의에 맞춤 (11-17)
- 명령 번호 `W{yyyyMMdd}T{HHmmss}-{실행별 4자}-{순번}`, 보내는 시각 `DateTimeOffset`(+09:00 보존)
- 응답 대기 두 단계: `Line:AckTimeoutSec`(1 s) 안에 받음이 없으면 "응답 없음", `Line:DoneTimeoutSec`(명령별, PAUSE 60 s) 안에 완료가 없으면 "결과 확인 중". 늦게 온 응답은 반영. 값은 TODO(R1) 연동 시험
- 버튼: 비우기는 운전 중에만, 일시정지는 운전·비우는 중, 운전·비우기 결과를 기다리는 동안에도 일시정지는 열어 둠. 내가 보낸 일시정지가 진행 중이면 운전·일시정지·비우기 잠금
- R1 일시정지 흐름(DRAINING → 원판 처리 → PAUSED + 완료): 진행 중엔 위쪽 띠 "일시정지 중 · 현재 원판 처리 후 정지", 결과 줄 "일시정지 · 받음 · 현재 원판 처리 후 정지"
- 가짜 라인을 R1과 같게: 일시정지는 라인이 비면 PAUSED + 완료(알람·비상정지면 거부), 일시정지 중 비우기 거부, 비상정지 해제 → ESTOP 유지 + "해제 · 장비 상태 확인 중" → 3 s 뒤 원판 있으면 일시정지·없으면 정지 가능 (이벤트 type은 TODO(R1), 지금 OPERATOR)
- 팔레트 칸 표기는 그대로 (`팔레트 A-1`, R1과 같음)
- 테스트 148개 통과, 빌드 경고 0. 화면 확인: 일시정지 → 14초 뒤 일시정지 완료, 그동안 버튼 잠김

### W-7 7-2 MQTT 연결 + 7-3 공통 타입 (11-17)
- 공통 타입이 이미 main에 있어 7-2와 7-3을 한 번에: Core가 `contracts/dotnet/LineContracts.csproj` 참조, MQTTnet 5.2.0.1603
- `Sources/Mqtt/MqttLineSource`: 접속(클라이언트 `wpf-hmi-{실행 4자}`), 끊기면 1→2→4…최대 `Line:ReconnectMaxSec`(10 s)로 다시 연결, 붙을 때마다 9개 토픽 다시 구독, `line/cmd` QoS 1·Retain 끔, 끊겨 있으면 안 보냄(자동 재전송 없음)
- `Sources/Mqtt/LineMapper`: state·cmd·ack·equip·event·alarm은 공통 타입 + `LineMessageJson.Options`, discs·counters·pallets·link·event.inspection은 v0.2 이름. UTC 시각 → 이 PC 시각. 깨진 JSON·모르는 값은 로그만 남기고 버림
- 화면: 위쪽 칩 "MQTT 192.168.0.153", MQTT ●○, 라인 컨트롤러는 생존 신호 전까지 "?"(TODO(R1) → 11-18 `line/link`로 해결), 끊기면 "■ 연결 끊김 · 화면 값 오래됨" + 운전 버튼·작업자 신호 잠금. 시작 때 뜨던 "아직 안 만듦" 안내 창 삭제
- `run_hmi.bat`(ASCII), `appsettings.json` 브로커 192.168.0.153:1883
- 테스트 166개 통과 (변환 13개 + 테스트 안 브로커 6개: 유지 메시지, 명령 QoS·Retain, 깨진 JSON, 브로커 껐다 켜기, 브로커 없음, 주소 빔)
- **R1 실제 프로그램으로 확인** (이 PC에 브로커를 띄우고 `line_controller` 기본 실행 + `run_hmi` 같은 설정): ① 준비됨 → 운전 → ACK·DONE·RUNNING, R1 콘솔 `MAIN_RUN` 1번 ② 준비 안 됨 → "거부: R2 공급·컨베이어가 준비되지 않았습니다.", 정지 가능 유지 ③ 브로커 끔 → "연결 끊김 · 오래됨"·버튼 잠김, 다시 켬 → 자동 재연결

### W-7 7-4 첫 시험 준비 (11-17)
- 개발 기능 `Dev:AllowResend`(기본 꺼짐): 켜면 **Ctrl+Shift+D** = 마지막 명령을 같은 번호·같은 본문으로 다시 보냄, 위쪽에 노란 "개발 · Ctrl+Shift+D 같은 번호 다시" 칩. 결과 줄은 "운전 (같은 번호 다시) · 완료"
- R1 실제 프로그램으로 시험 3 확인: 같은 번호 `DONE`이 다시 오고 R1 `MAIN_RUN`은 1번 → **R1 첫 시험 3가지를 이 PC에서 모두 통과**
- 시험 순서표 `docs/W7_첫시험_순서.md` (사전 확인 · 실행 명령 · 3가지와 화면에 보여야 할 것 · 끝나고 할 것)
- 네트워크: 이 PC 192.168.0.152(같은 대역)이지만 **192.168.0.153:1883 연결 안 됨**(11-17, ping도 안 됨) → 시험 날 R6에게 브로커 PC·Mosquitto·방화벽 확인 (→ 11-17 해결: R6 PC Mosquitto 외부 접속 + 방화벽 허용, 첫 시험 통과)
- 테스트 167개 통과

### W-7 첫 시험 · 대기 시간 (11-17)
- 팀 브로커 192.168.0.153에서 R1 우지훈과 첫 시험 3가지 통과 (정상 시작 · 같은 번호 다시 → R1 한 번만 실행 · 준비 부족 → 거부 사유). 응답은 ACK·DONE 모두 1 s 미만(모의 R2)
- 대기 시간 정함 (R1·R7): ACK 3 s, 완료 RUN·DRAIN·기본 5 s, PAUSE 60 s. RUN·PAUSE는 실물 R2 연결 뒤 다시 잼 (`docs/WPF_W7_계획.md` 1절, `../docs/협의/2026-11-17_R1_대기시간_회신.md`)

### W-7 7-5 놓친 결과 조회 (11-17)
- 완료 대기 시간이 지나면(연결 중이어도) 같은 `cmdId`로 `line/cmd/result/get`을 1번, 끊겼다 다시 붙으면 1번 더 조회. 처음 연결은 조회 안 함. **명령은 다시 보내지 않음**
- 결과 줄: 조회 중 "결과 확인 중" → 답 DONE·ERR·ACK면 완료·거부·"받음 · 라인 컨트롤러가 아직 처리 중", 답이 없거나(ACK 대기 시간) `found:false`면 **"결과 미확인"**(노랑) + 이유 + 지금 라인 상태. 끊긴 채 시간이 지나면 바로 "결과 미확인 · 연결 끊김"
- 결과를 기억하는 명령은 최근 20개, 내 목록에 없는 번호의 답은 무시 (다른 WPF가 물은 답)
- `ILineSource.RequestResultAsync`, 구독에 `line/cmd/result` 추가(10개), 가짜 라인도 처리 기록으로 답함
- 테스트 180개 통과(3번 반복), 빌드 경고 0. R1 실제 프로그램 확인은 다음 시험: R1 재시작 뒤 → "결과 미확인 · 기록 없음", 운전 직후 연결 끊었다 붙이기 → "완료"

### W-7 마무리: 라인 컨트롤러 생존 표시 · 문서 정리 (11-18)
- 위쪽 띠 "라인 컨트롤러": `line/link`(R1 공통 타입 `LineLinkStatus`)의 owner `R1` 줄 `connected` → ● 연결 / ○ 끊김. 아직 못 받았거나 WPF의 MQTT가 끊기면 ?(R1은 살아 있을 수 있음), 다시 붙으면 유지 발행된 `line/link`로 ●/○. 가짜·mqtt 같은 규칙
- R1 비정상 종료 → LWT로 R1 줄 하나만 온 경우: ⑥ 설비 연결 표의 다른 장비는 "끊김"이 아니라 "? 알 수 없음"(회색). 장비 구분은 owner + device, 순서 유지
- 판정은 `LineStore` 한 곳 (`LineControllerOwner = "R1"`, TODO(R1 확인)). `lastSeen` 오래됨 판단은 안 함 — TODO(R1: line/link 주기 재발행 여부 확인), W7 계획 6절
- 가짜 라인 R1 줄을 R1 예제(`r1Online`)와 같은 모양으로 (지연 없음)
- 문서: CLAUDE.md·W7 계획·README의 지난 상태·옛 경로·병합 규칙 정리, `docs/진행기록.md` 11-17·11-18
- 테스트 192개 통과 (생존 표시 12개 추가), 빌드 경고 0

### W-8 8-1 MES REST: ② 원판·③ 알람 이력 (11-18)
- 계획 `docs/WPF_W8_계획.md` (화면별 대응표·R6 질문 10개·단계 8-1~8-5, R7 결정 반영)
- `Mes:Mode=fake|http`, `Mes:BaseUrl`(기본 `http://127.0.0.1:5000`)·`TimeoutSec` 3·`PollSec` 5. 라인(`Line:Mode`)과 따로 고름
- Core `Mes/Http/`: `HttpMesClient`(원판 목록·상세·알람 이력, `/api/health` 주기 확인), `MesMapper`(snake_case → 화면 모델, 시각 변환 한 곳 — MES PC = 한국 시각, TODO(R6 확인)), `MesDtos`(MES 응답 모양 사본). `MesStatus`(MES ●○?▲·오래됨)
- ② 통과마다 한 줄(재투입 `28·2`), 열 "검사 시각", 상세는 MES 한 문장 답·통과 고르기·MES 이력 그대로(스크롤). `DiscRecord`에 `Key`·`Pass`·`Story`·`Passes`, 시각은 `Time`
- ③ MES 알람 이력(기간은 받아서 거름). 알람 확인은 MQTT `ALARM_ACK`(R1) 그대로
- 실패(꺼짐·시간 초과·오류·깨진 JSON) → `MesUnavailableException` → 화면 값 유지 + 위 노란 띠, 위쪽 MES ○. ⑤⑥은 http 모드에서 "8-2·8-3에서 연결" 안내
- 테스트: R6 MES 실제 응답(이 PC, MES 가짜 라인 30장)을 `tests/WpfHmi.Tests/MesSamples/`에 저장 → 18개 추가, 전체 210개 통과, 빌드 경고 0. 화면: 같은 MES로 ②(18번 2번째 통과)·③(알람 5건) 표시 확인
