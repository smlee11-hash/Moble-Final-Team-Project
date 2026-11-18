# CLAUDE.md — WPF 운전 화면 (R7 이성민)

> Claude Code가 매번 읽는 설명서. 결정이 바뀌면 여기부터 고친다.
> **지금 상태 (2026-11-18): W-7(MQTT로 R1과 연결) 거의 끝** — 계획 `docs/WPF_W7_계획.md`, 날짜별 기록 `docs/진행기록.md`. 명령 규칙·MQTT 연결(공통 타입)·첫 시험(11-17 팀 브로커, 3가지 통과)·대기 시간 확정(ACK 3 / RUN·DRAIN·기본 5 / PAUSE 60 s)·놓친 결과 조회·라인 컨트롤러 생존 표시(`line/link`) 완료. 남은 것: R1 실물로 놓친 결과 조회 확인, 7-6 데이터목록 v0.3. **W-8(MES REST) 진행 중** — 계획 `docs/WPF_W8_계획.md`, 8-1(②원판·③알람 이력을 MES에서)·8-2(⑤ KPI, 이번 로트 / 지난 로트) 완료, 다음 8-3 ⑥ 레시피 보기. 로트·레시피는 MES 웹이 만들고 WPF는 표시만 (11-18 확정, `RECIPE_SELECT` 없앰 — 결정사항). 카메라는 R3·R4·R5 대기. 11-12 이전 상황은 `docs/WPF_인계_Cowork_2026-11-12.md`.
> **팀 공통 AI 규칙은 `../AGENTS.md`** (브랜치·PR·병합·문서 규칙). 이 파일은 WPF 세부 규칙만.
> **처음이면 `../docs/결정사항.md` → `../docs/프로젝트_배경.md`부터 읽기** — 팀 결정, 라인 전체 흐름, 4층 구조, 7명 역할이 정리돼 있다. 확정 문서 원본은 `../docs/시스템구조_역할분담_v0.3.md`. 팀 공용 문서(배경·구조·신호표·상태기계·그림)는 저장소 맨 위 `docs/`에만 있다.

## 1. 무엇을 만드나
웨이퍼 검사 라인(2팀 최종 프로젝트)의 **작업자용 운전 화면(HMI)**. WPF, C#.
- 라인 전체 구조는 4층: ① 설비(아두이노·myCobot·XY 플로터·AGV·카메라 3대) ② 설비 제어(현장 PC: **C# 라인 컨트롤러** = R1 우지훈 + 담당별 Python 서비스) ③ 공장 서버(MQTT 브로커·MES·MySQL = R6 조민경) ④ 화면(**이 WPF** = 현장 작업자, MES 웹(R6, ASP.NET) = 관리자·품질 — 로트·레시피·보류는 MES 웹).
- **WPF는 장비를 직접 움직이지 않는다.** 모든 명령은 MQTT `line/cmd`로 라인 컨트롤러에 보내고, 상태·이벤트는 MQTT로 받는다. 지난 이력·통계는 MES REST로 조회한다.
- 화면 설계: `docs/화면설계/` (6화면 PNG + 정적 HTML). 화면 구조·색·문구는 이 설계를 따른다.
- 받고 보낼 데이터: **R1 공통 타입 `../contracts/`가 기준** (state·cmd·ack·result·equip·event·alarm·link). 공통 타입이 아직 없는 discs·counters·pallets·이벤트 검사 결과만 `docs/WPF_데이터목록_v0.2.md` 이름으로 받는다.
- 계획·진행 기록: `docs/WPF_계획_v0.1.md` (9절 신호표·상태기계 반영, 10절 단계별 진행 기록).

## 2. 기술 (버전은 `Directory.Packages.props` 한 곳에 고정, nuget.org에서 확인한 값)
- 대상 `net8.0-windows`(Core는 `net8.0`). 이 PC는 .NET 8 SDK 없이 SDK 10.0.301로 빌드(런타임 8.0.28 있음)
- MVVM: CommunityToolkit.Mvvm 8.4.2 / DI·설정·로그: Microsoft.Extensions.Hosting 8.0.1 (+ Options 8.0.2, Logging.Abstractions 8.0.2)
- MQTT: **MQTTnet 5.2.0.1603** (R1과 같은 버전, W-7). 5.x는 자동 재연결이 없어 `MqttLineSource`가 직접 다시 붙음. 테스트는 MQTTnet.Server 5.2.0.1603으로 테스트 안 브로커
- R1 공통 타입: `..\contracts\dotnet\LineContracts.csproj` 프로젝트 참조 (네임스페이스 `Moble.LineContracts`). 화면 모델과의 변환은 `Sources/Mqtt/LineMapper` 한 곳
- JSON: System.Text.Json
- 그래프: 라이브러리 없이 XAML 도형(⑤ 통계 막대·다이 진하기)
- 테스트: xUnit 2.9.3 + xunit.runner.visualstudio 4.0.1 + Microsoft.NET.Test.Sdk 18.11.1 (Core·가짜 라인·ViewModel)

## 3. 폴더 구조 (지금)
```
WpfHmi.sln  Directory.Build.props  Directory.Packages.props  run_hmi_fake.bat
src/WpfHmi.Core/   (WPF 없음 → 테스트 쉬움)
  Models/    임시 모델(LineModels), DisplayText(한국어 문구), AlarmCatalog(알람 코드→제목·조치), ManualActions, LineFlow
  Sources/   ILineSource · IFaultInjector · IUiDispatcher
    Mqtt/    MqttLineSource(접속·재연결·구독·발행) · LineMapper(JSON ↔ 화면 모델, 공통 타입 사용)
  Fake/      FakeLine(한 걸음씩 도는 시뮬, 시드 재현) · FakeLineSource(타이머)
  Store/     LineStore(현재 상태, line/link 합치기·라인 컨트롤러 생존) · CommandService(번호·ACK·완료/거부/응답 없음·결과 조회) · EventText
  Mes/       IMesClient · FakeMesClient(원판·알람 이력, 레시피, KPI) · Recipes · Kpi · MesStatus(MES ●○·오래됨)
    Http/    HttpMesClient(R6 MES REST) · MesMapper(MES JSON ↔ 화면 모델, 시각 변환 한 곳) · MesDtos(MES 응답 모양 사본)
  Options/   LineOptions · FakeOptions · MesOptions
src/WpfHmi.App/
  Shell/     ShellWindow(공통 틀) · ShellViewModel · Converters
  Views/ ViewModels/   화면 6개 + LineDiagram · WaferMapView
  Themes/    Colors · Typography · Controls · Converters
  Infrastructure/  WpfDispatcher · DialogService · FileLogger · UiOptions
  appsettings.json · appsettings.Local.example.json · fake_recipes.json(화면설계 예시 레시피, 실물값 아님)
tests/WpfHmi.Tests/
docs/   WPF 전용: 화면설계/(+레이아웃후보/), 데이터목록 v0.2, 계획서 (공용 배경·구조·신호표·상태기계는 ../docs/)
screenshots/ logs/   (git 제외)
```
- **데이터 공급은 인터페이스 하나(`ILineSource`)로**: 가짜(`FakeLineSource`) ↔ 진짜(`MqttLineSource`)를 설정으로만 바꾼다. 화면·ViewModel 코드는 하나.
- 가짜 라인은 실제처럼 시간 흐름이 있어야 한다: 원판 투입 → 검사(OK/NG/판정 불가) → 받침 → 로봇 → 팔레트 또는 보조 벨트·마킹 → 수거, 가끔 경고·알람, 팔레트 만재 → AGV.
- 화면은 `WpfHmi.Core/Models`의 화면 모델만 쓴다. R1 공통 타입(`Moble.LineContracts`) ↔ 화면 모델 변환은 `LineMapper` 한 곳에서만.
- 지난 기록(원판 이력·알람 이력·레시피·KPI)은 `IMesClient` 하나로. `Mes:Mode=fake`(기본, `FakeMesClient`) ↔ `http`(`HttpMesClient`, R6 MES REST). 라인(`Line:Mode`)과 따로 고른다. MES 조회가 실패하면 화면 값은 그대로 두고 위에 노란 띠(`PageViewModel.MesNote`).

## 4. 화면 6개 (docs/화면설계 참고)
① 운전(메인) ② 웨이퍼 맵·이력 ③ 알람 ④ 수동 점검 ⑤ 통계·OEE ⑥ 레시피·설비 연결.
공통 틀 (**11-11 B안 확정**, 시안 `docs/화면설계/레이아웃후보/후보B.png`. 화면설계 PNG 6장의 왼쪽 메뉴는 이 틀로 대체):
- 위쪽 띠: 모드·운전 상태·레시피·로트·연결 상태·시계·작업자
- 위쪽 탭 6개(항상 같은 자리, 선택 = 파란 밑줄), 오른쪽 끝에 "비상정지는 라인 옆 하드웨어 버튼"
- **공정 흐름 띠**(모든 화면 고정): 공급 ▶ CAM1 검사 ▶ 게이트 ▶ 받침 ▶ 로봇 ▶ OK·팔레트 / NG·마킹 ▶ 수거함 ▶ AGV. 칸마다 이름 + 지금 상태 한 줄, 경고 노랑(▲)·알람 빨강(■). 순서는 Core `LineFlow`
- 알람 요약: 흐름 띠 오른쪽 끝, 늘 같은 자리(없으면 회색 "알람·경고 없음"). 아직 알람 화면에서 안 본 새 알람이면 깜빡임. 누르면 알람 화면. 따로 알람 띠는 두지 않음
- ① 운전 화면의 라인 상태도는 흐름 띠와 겹치므로 **원판 위치 중심**으로 그린다

## 5. 디자인 규칙
- **평소엔 회색, 이상할 때만 색** (산업용 HMI 방식). 정상 설비는 무채색, 알람 빨강·경고 노랑·NG 주황빨강만 튄다. 색만으로 구분하지 않고 글자(■ 알람, ▲ 경고, OK/NG)를 같이.
- 색 토큰: 배경 `#D6DAE0`, 패널 `#F4F5F7`, 테두리 `#C3C8CF`, 글자 `#1D2129`, 보조 글자 `#5B6470`, 위쪽 띠 `#2A2F37`, 선택 `#2B5BB8`, 운전·OK `#2E7D4F`, NG `#B23A12`, 알람 배경 `#FBE3E3`, 경고 `#E0A100`/배경 `#FFF4D1`, 설비 선 `#6B7280`, 벨트 `#9AA3AE`
- 글꼴: 맑은 고딕(또는 Noto Sans KR), **숫자는 고정폭**(Consolas/JetBrains Mono), 단위 항상 표시
- 버튼 최소 높이 44px. 모든 글자·버튼·메시지 **한국어**
- 운전 버튼(운전·일시정지·비우기·작업자 신호)은 메인에만. 수동 조작은 ④에서만, **수동 모드일 때만 활성**

## 6. 동작 규칙
- 데이터는 이벤트로 **즉시 갱신** (2차 프로젝트 피드백: 최신 결과가 화면에 바로 안 바뀜). UI 스레드를 막지 않는다(Dispatcher로 반영).
- 연결 끊김은 위쪽 띠 MQTT 표시를 회색 ○로, 화면 값에는 "오래됨" 표시. 자동 재연결.
- 라인 컨트롤러 ●/○/?: `line/link`의 owner R1 줄 `connected`. 아직 못 받았거나 WPF 쪽 MQTT가 끊기면 ?(R1은 살아 있을 수 있음). 새 목록에서 빠진 장비는 "알 수 없음". 판정은 `LineStore` 한 곳.
- 명령은 번호를 붙여 보내고 `line/cmd/ack`로 성공·거부 이유를 받아 화면에 보여 준다. 응답 없으면 경고.
- 확인 창: 비우기, 수동 모드 전환, 원판 뺌 신호, 레시피 변경.

## 7. 실행·시험
- `run_hmi_fake.bat` 더블클릭 = 빌드 후 가짜 라인으로 실행. 뒤에 옵션을 붙일 수 있음 (예: `--Fake:SpeedFactor=3 --Fake:FastScenario=true`)
- `run_hmi.bat` = 빌드 후 MQTT로 실행 (`Line:BrokerHost` 192.168.0.153:1883). 다른 브로커면 `run_hmi.bat --Line:BrokerHost=127.0.0.1`. 받은 JSON 원문까지 보려면 `--Logging:LogLevel:Default=Debug`
- 연동 시험용: `run_hmi.bat --Dev:AllowResend=true` → Ctrl+Shift+D = 마지막 명령을 같은 번호로 다시 보내기 (평소엔 끔)
- 명령 대기 시간: `Line:AckTimeoutSec` 3 s(응답 없음), `Line:DoneTimeoutSec` 명령별 RUN·DRAIN·기본 5 s / PAUSE 60 s(넘으면 결과 조회 → 결과 미확인) — R1·R7 11-17 정함, RUN·PAUSE는 실물 R2 뒤 다시 잼. 놓친 결과는 `line/cmd/result/get`으로 시간 초과 1번·재연결 1번만 조회, 명령은 다시 보내지 않음
- 진짜 MES로 지난 기록 보기: `run_hmi_fake.bat --Mes:Mode=http` (기본 주소 `http://127.0.0.1:5000` = 이 PC에서 `..\mes\run_mes.bat` + `run_fake_line.bat`). 다른 MES면 `--Mes:BaseUrl=http://주소:5000`. 시각은 MES PC = 한국 시각으로 읽음 (`MesMapper.Time`, TODO(R6 확인))
- 개발용 오류 넣기(가짜 라인만): Ctrl+Shift+F1~F12 — 목록은 위쪽 "가짜 라인" 칩에 마우스를 올리면 나옴
- 로그: `wpf_hmi\logs\날짜.log` (시작·종료·연결·운전 상태·알람·명령 결과). 화면 오류는 안내 창 후 계속 동작
- 테스트: `dotnet test` (가짜 라인·상태 보관·명령·가짜 MES·화면 ViewModel)
- 화면 크기: 기본 1440×900, 화면이 더 작으면 자동 최대화(`Ui:StartMaximized`로 늘 최대화)

## 8. 작업 방식 (Claude에게)
- 새 기능은 **계획 먼저**, 확인받고 단계별로. 단계 끝마다 실행 방법·확인 방법·남은 일을 한국어로 짧게.
- 실행: `run_hmi_fake.bat`(가짜 라인), `run_hmi.bat`(MQTT). bat 안은 영어(ASCII)만.
- 설정은 `appsettings.json`, 이 PC 전용 값은 `appsettings.Local.json`(git 제외).
- 모르는 값(토픽 이름·필드·MES 주소·카메라 영상 방식)은 **지어내지 말고** contracts → 없으면 데이터목록 v0.2 기준 + `TODO(R1)`, `TODO(R6)` (또는 "미정 / 담당 R? 확인") 표시.
- 팀 저장소 [Moble-Final-Team-Project](https://github.com/smlee11-hash/Moble-Final-Team-Project)의 `wpf_hmi/` 폴더 (이 PC: `C:\Moble_Lee\final_Project\team_repo\wpf_hmi`).
- 작업은 개인 브랜치 `R7-leesungmin`에서 → `main`으로 PR(제목 `R7 이성민: 한 일`, PR 양식 사용). `main`에서 직접 작업하지 않음. 병합은 R7 이성민이 매일 오후 5시에 일반 Merge (`../AGENTS.md`, `../docs/결정사항.md`).
- 이관 전 옛 사본은 `C:\Moble_Lee\final_Project\_보관_이관전\`(팀 저장소 밖) — 고치지 말 것.
