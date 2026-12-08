# Wafer Line MES (C#) — 2팀 최종 프로젝트 R6 (MES 서버 · DB · 웹)

> 상태: 기준 · 담당: R6 조민경 · 최종 수정: 2026-12-03

최근 진행: 2026-12-03 → [docs/진행기록.md](docs/진행기록.md)

라인에서 오는 모든 보고(MQTT)를 받아 **기록하고, 판단하고, 보여 주는** 공장 서버입니다.
**C# · ASP.NET Core (.NET 10) · Dapper + SQLite · MQTTnet · ClosedXML**

```
 ① 설비      아두이노 · 카메라 · myCobot · 플로터 · AGV
 ② 설비 제어  C# 라인 컨트롤러(R1) + 검사·로봇·마킹 서비스
                 │  line/+/event · line/+/state · line/alarm          ▲ mes/line/cmd (HOLD_DISC 등)
                 ▼                                                     │
 ③ MES ─────  [MqttWorker] → [MesService: 원판 추적 · 로트 · 알람 · SPC 경고] → SQLite ◀─ 같은 DB
                 │  mes/kpi · mes/disc/{번호} · mes/pallets (유지)     ▲ agv/dispatch/*        │
                 ▼                                                     ▼                       │
    AGV 배차 ─  [agv/dispatcher: 따로 실행 · 대기열 · 재전송 · R1 SWAP 응답] ─ agv/cmd SWAP ─▶ AGV
 ④ 화면      WPF 운전 화면(R7) · 이 MES 관리 웹(REST/SSE) · 엑셀
```

역할 분담 v2 (R1 협의안 2026-11-18): **AGV 배차는 별도 프로그램**([../agv/dispatcher](../agv/dispatcher))이 맡아 MES 웹을 다시 켜도 AGV 작업이 끊기지 않습니다.
MES는 기록·로트·화면, 배차 프로그램은 AGV 판단. 둘은 같은 DB를 씁니다.

## 할 수 있는 것

| 기능 | 실제 공장 개념 | 어디서 보나 |
|---|---|---|
| **공정 3D**: 팀 3D 라인 배치 그대로, MES가 받은 실제 이벤트로 원판·로봇·플로터·AGV가 움직임 (원판은 스티커 v0.2 모양) | Digital Twin | 웹 「공정 3D」 `/line` |
| **원판 추적**: "7번 원판 어떻게 됐어?" → 한 문장 답 + 웨이퍼 맵 + 시간순 기록 + 재투입 이력 | Traceability | 웹 「원판 추적」, `GET /api/discs/7` |
| **SPC 연속 불량 경고**: 같은 다이 위치 3장 연속 불량 → 경고(다이 위치·원판 번호·불량 종류), 공급은 계속. `SpcAutoHold=true`면 공급 보류 명령 + 알람, 사유 남기고 해제 | SPC · Auto Hold | 웹 「알람 · 보류」 |
| **알람 관리**: 발생 → 확인(누가) → 해제, 지속 시간, MTTR·MTBF | Alarm Management | 웹 「알람 · 보류」 |
| **AGV 배차** (배차 프로그램): R1 교체 요청(`line/mes/cmd`) → 예비 팔레트 확인 → R1 도크 사용 허가 → SWAP, ACK 없으면 같은 번호로 재전송 → 알람, AGV 바쁘면 대기열, 일시정지·재개 (재시작·재연결 뒤에도 작업자 재개 전에는 안 보냄) | MCS / AMHS | 웹 「팔레트 · AGV」 |
| **로트 전환**: 웹에서 다음 로트 예약(적용 대기) → WPF 비우기·착수 → R1 활성화 요청(`ACTIVATE_LOT`, 로트·레시피 ID·버전 확인) 때 이전 로트 종료 + 새 로트 적용을 한 번에. 이벤트의 `lotNo`로 늦게 온 결과도 원래 로트에, 모르는 로트는 '귀속 확인 필요' | Lot Tracking | 웹 「로트 · 레시피」 |
| **실물 재검**: 원판 보류 → 이송 중이면 분리 예약 → 분리 완료/불가, 이미 끝난 원판은 위치와 함께 회수 대상 → [회수 완료] | Hold · Rework | 웹 「알람 · 보류」 |
| **팔레트 전자 맵**: 도크 5곳 · 팔레트 4장 · 칸마다 원판 번호 | FOUP map | 웹 「팔레트 · AGV」 |
| **KPI**: 수율, UPH, 택트, 불량 파레토, 다이 위치별 불량률, 마킹 정확도 | Yield · Pareto | 웹 「대시보드」 |
| **OEE**: R1의 `line/state.run` 전환을 MES가 기록하고, E10 가동 구간을 기준으로 가용률 × 성능 × 품질을 계산 | OEE · E10 | 웹 「대시보드」 |
| **레시피 버전**: 고치지 않고 새 버전, 로트 시작 때 사본 고정 | Recipe Mgmt | 웹 「로트 · 레시피」 |

| **엑셀 내보내기**: 요약·원판·다이·마킹·알람·이벤트 6장 | 리포트 | 로트 목록의 [엑셀] |
| **중복 방지**: 같은 메시지를 다시 받아도 한 번만 기록 | 멱등성 | `events.msg_key` UNIQUE |

### CIRCLE 레시피 등록 (R6-17)

MES의 **로트 · 레시피** 화면에서 이름을 `CIRCLE`로 입력합니다. 기존 버전이 있으면 복사된 `params`를 확인하고, 처음 만들 때는 아래 예시를 입력합니다. 기존 현장 레시피에 검사 기준이 있으면 그 값을 유지하세요.

```json
{
  "inspect": {},
  "marking": "CIRCLE"
}
```

`inspect`는 JSON 객체입니다. 빈 객체는 CAM1(R3)이 시작할 때 읽은 검사 설정을 사용합니다. `marking`은 문자열 `"CIRCLE"`입니다. 같은 이름으로 저장하면 새 버전이 생성됩니다.

API를 사용하는 경우 `POST /api/recipes` 본문은 아래와 같습니다. 벨트 속도와 이상 사이클 시간은 팀 시험값에 맞춥니다.

```json
{
  "name": "CIRCLE",
  "beltSpeedMmS": 32,
  "idealCycleS": 12,
  "params": {
    "inspect": {},
    "marking": "CIRCLE"
  }
}
```

1. 저장 후 레시피 목록에서 새 버전과 `params`를 확인합니다.
2. 해당 버전으로 다음 로트를 예약합니다. 이미 구버전으로 예약한 로트가 있으면 예약을 취소하고 새 버전으로 다시 예약합니다.
3. 라인을 비우고 WPF에서 새 예약의 레시피 버전과 [착수] 버튼을 확인합니다. 계속 비활성화되면 R1의 착수 보류 사유를 확인합니다.

## 실행 방법 ① — Visual Studio (개발할 때)

1. **.NET 10 SDK** 설치 (dotnet.microsoft.com → .NET 10.0 → SDK x64). Visual Studio 2026이면 이미 들어 있음
2. `WaferMes.sln` 더블클릭 → 솔루션 탐색기에서 **WaferMes** 오른쪽 클릭 → **시작 프로젝트로 설정** → **F5**
3. 브라우저 `http://127.0.0.1:5000`
4. 가짜 라인: **WaferMes.FakeLine** 오른쪽 클릭 → 디버그 → 새 인스턴스 시작
   (또는 `run_fake_line.bat`)

5. AGV 배차 프로그램: **WaferAgv.Dispatcher** 오른쪽 클릭 → 디버그 → 새 인스턴스 시작 (또는 `../agv/dispatcher/run_dispatcher.bat`).
   켜지 않으면 AGV 교체 요청에 답이 없고 R1 `STATE?`의 `agvState`가 `UNKNOWN`입니다.

Visual Studio 없이: `run_mes.bat` → `../agv/dispatcher/run_dispatcher.bat` → `run_fake_line.bat` (모두 .NET 10 SDK 필요)

**시험 설정**: 가짜 장치로 시험할 때만 `appsettings.json`과 `../agv/dispatcher/dispatcher.json`의 `"TestMode": true`.
그때만 로트 '시험: 바로 적용', 웹 'AGV 교환'(MES가 A/B 도크로 직접 보내는 교환)이 열립니다. 기본은 `false` (R7 PR #24 검토 2026-11-19).

## 실행 방법 ② — 설치 없이 바로 (실행판 zip)

`WaferMes-실행판-win-x64.zip` 압축 풀기 → `run_mes.bat` → `run_fake_line.bat`.
.NET 설치가 필요 없습니다. "Windows의 PC 보호" 창이 뜨면 **추가 정보 → 실행**.

## 필요한 것: Mosquitto (MQTT 브로커)

mosquitto.org/download → Windows 64-bit 설치 → 「서비스」에서 **Mosquitto Broker 시작**.
다른 PC(라인 컨트롤러·AGV·WPF)가 접속하려면 [배포 설정](deploy/mosquitto.conf)을 설치 폴더의 `mosquitto.conf`에 반영한 뒤 서비스를 재시작합니다. 기존 활성 지시문은 값을 바꿔 중복을 피합니다.
방화벽 창이 뜨면 **개인·공용 둘 다 체크 → 액세스 허용** (1883 MQTT, 5000 웹).

## DB: SQLite 파일 하나

설치·계정 없이 `mes_dev.db` 파일 하나에 저장합니다. 표 12개는 MES가 처음 켜질 때 자동으로 만듭니다.
- 위치: `src/WaferMes/appsettings.json`의 `"SqliteFile"` (기본 `mes_dev.db`, 실행 폴더 기준). AGV 배차 프로그램(`../agv/dispatcher/dispatcher.json`)도 **같은 파일**을 가리켜야 합니다.
- 처음부터 다시: MES·배차 프로그램을 끄고 `mes_dev.db`, `mes_dev.db-wal`, `mes_dev.db-shm` 세 파일을 지우면 됩니다.
- 내용 보기: [DB Browser for SQLite](https://sqlitebrowser.org)로 `mes_dev.db`를 열면 됩니다 (MES가 켜져 있어도 읽기는 가능).
- MySQL 지원은 2026-11-20에 뺐습니다. 표 정의는 [`sql/schema_sqlite.sql`](sql/schema_sqlite.sql), 설명은 [docs/DB_설계.md](docs/DB_설계.md).

## 가짜 라인 (`tools/WaferMes.FakeLine`)

라인 컨트롤러가 보낼 메시지를 **신호표 v0.3 순서 그대로** 흉내 냅니다.
불량은 **웨이퍼 모형 스티커 v0.2 정답표 그대로** (예: 4번 = D1 끊김, 18번 = 다이 4개 모두 불량) — 인쇄한 스티커와 화면이 똑같이 나옵니다. 부품이 오기 전에 MES·WPF를 먼저 완성할 수 있습니다.

| 옵션 | 뜻 |
|---|---|
| `--discs 30` `--speed 2` | 30장 처리(원판 15장을 돌려 씀 → 재투입 이력), 2배속 |
| `--random` `--pool 15` `--ng 0.3` | 정답표 대신 무작위 불량 |
| `--faults` | 공급 걸림 · 검사 실패 · 번호 불일치 · 마킹 다이 밖 · 로봇 정비 |
| `--spc-demo` | 4·5·6번째에 05·09·13번(모두 D2 불량) → 기본 설정은 **SPC_WARN 경고만**, 공급 계속. `SpcAutoHold=true`일 때만 자동 보류·웹 해제 후 재개 |
| `--manual-ack` | 알람을 웹에서 [확인]해야 풀림 |
| `--agv-drop-ack` | AGV가 첫 명령을 못 받은 척 → **재전송** 시연 |
| `--agv-only` / `--no-agv` | AGV만 가짜 / 진짜 AGV 사용 |
| `--lose-acks` | MES 저장 확인을 10 % 못 받은 척 → 같은 이벤트 ID로 재전송 (DB엔 한 번만) |

## 발표·면접 시연 순서 (5분)

1. 「공정 3D」 띄우고 가짜 라인 실행 → 원판이 검사·로봇·마킹·AGV를 실제 이벤트대로 지나감. 대시보드로 넘어가 KPI 확인
2. `--spc-demo`의 6번째 원판에서 **SPC 연속 불량 경고** 확인 → 기본 설정에서는 공급 계속. `SpcAutoHold=true`로 별도 설정한 경우에만 자동 보류 → 사유 입력 후 해제 → 공급 재개
3. 팔레트 4칸 참 → R1 교체 요청 → 배차 프로그램이 배차, 재전송(↻) 표시, 두 번째 팔레트는 **대기열**. MES 창을 닫았다 다시 켜도 AGV 작업은 계속
4. 「원판 추적」에 `7` → 한 문장 답 + 웨이퍼 맵(불량 위치·마킹 점) + 시간순 기록
5. 「로트」에서 엑셀 내려받기 → 6장 시트

## 코드 구조

```
WaferMes.sln
src/WaferMes/                    MES 서버 (ASP.NET Core)
  Program.cs                     시작: 설정 읽기 → DB 준비 → 서비스 등록 → 웹 실행
  MesOptions.cs                  appsettings.json "Mes" 설정 클래스
  Contracts.cs                   MQTT 토픽 · 원판 상태 · 알람 코드 · E10 약속
  Data/Db.cs                     SQLite 연결, CREATE TABLE(12개), 트랜잭션(Tx)
  Data/Rows.cs                   표 한 줄 = C# 클래스 (Dapper가 snake_case ↔ PascalCase 연결)
  Services/MesService.cs         ★ 핵심 판단: 원판 추적 · 로트 예약·활성화 · 알람 · SPC 경고(선택 자동 보류) · 실물 재검. AGV는 배차 프로그램에 요청만
  Services/KpiCalc.cs            수율 · UPH · 파레토 · OEE(E10) 계산
  Services/MqttWorker.cs         MQTT 연결·재연결, 받은 메시지 순서대로 처리, 0.5 s 주기 작업
  Services/ExcelExport.cs        엑셀 6장 (ClosedXML)
  Services/Story.cs              "7번 원판 어떻게 됐어?" 한 문장 답
  Api.cs                         REST API + SSE(실시간) + 화면 주소
  wwwroot/                       웹 화면 (HTML · JS · Chart.js · three.js r128, 인터넷 없이 동작)
  wwwroot/static/line3d.js       공정 3D: SSE 이벤트 → 3D 동작 (장치마다 대기열)
tools/WaferMes.FakeLine/         가짜 라인 + 가짜 AGV (MQTTnet)
tests/WaferMes.Tests/            자동 시험 (xUnit, 브로커 없이, MES + 배차 프로그램) → run_tests.bat
../agv/dispatcher/               AGV 배차 프로그램 (따로 실행, 같은 DB, 솔루션에 포함)
sql/  docs/  deploy/             표 정의(SQLite) / 통신 계약 · DB 설계 · REST API / Mosquitto 설정
```

**동시성 설계**: MQTT 메시지와 웹 명령(알람 확인·보류 해제·배차)이 동시에 와도 `MesService`의 `SemaphoreSlim`으로 한 번에 하나씩 처리 → DB 경합·이중 배차 없음. 화면 조회는 읽기 트랜잭션이라 기록을 막지 않음.

## R1(라인 컨트롤러)과의 약속

[../docs/협의/R1_R6_연동_MES구현_v0.2.md](../docs/협의/R1_R6_연동_MES구현_v0.2.md)

R1 「운전 설계 초안」 반영: `STATE?` 상태 응답 · 이벤트마다 `EVENT_SAVED` 저장 확인(같은 ID 재전송 = 한 번만 기록, 다른 내용 = 충돌) ·
`runId`로 원판 추적 · `SWAP_REQUEST` → `SWAP_ACK/PROGRESS/DONE/ERR`(배차 프로그램이 답함) · `HOLD_DISC`(원판 하나 보류) · 적재 방향 판정 · 배출 추정.
역할 분담 v2(2026-11-18): 로트 예약, 이벤트 `lotNo`·`recipeVersion`·`cycleId`, 분리 예약·회수 대상.
R1 문서 반영(2026-11-19): 로트 활성화 `line/mes/lot/activate` ↔ `mes/line/lot/activate/result`, `mes/lot`의 `next_lot`,
AGV 교체는 기존 `line/mes/cmd` ↔ `mes/line/reply` 유지(R1 회신 2026-11-19), 도크 허가 `agv/line/dock/request` ↔ `line/agv/dock/reply`(재요청 5초). 로트 예전 형식도 R1이 옮길 때까지 같이 받음.
재시작 복구 제거(`H-014-R6-1`, 2026-12-03): 이미 끝난 처리 건에 늦게 온 제거·적재·수거는 상태를 바꾸지 않고 수신 이력만 남김. 검사보다 먼저 온 제거는 '검사 기록 없음 · 작업자 제거'로 저장. 제거의 로트는 `cycleId`의 원래 로트, 못 찾으면 귀속 미확인. [R6 회신](../docs/협의/2026-12-03_재시작복구_원판제거이력/회신_R6.md)
NG 수거함 비움(`H-015-R6-1`, 2026-12-03): 수거함 수량 = 가장 최근 `BIN_EMPTIED.ts`보다 늦게 수거된 처리 건 수(전체 로트, DB에서 다시 계산). 늦게 온 비움 보고는 그 사이 수거분을 남기고, 비움보다 이른 늦은 수거는 이력만 남김. [R6 회신](../docs/협의/2026-12-03_NG수거함_비움_MES연동/회신_R6.md)
토픽 표: [통신계약_MES_v0.1.md](docs/통신계약_MES_v0.1.md)
가짜 라인도 같은 방식으로 동작 (`--lose-acks`: 저장 확인을 못 받은 척 → 재전송 시연).

## 팀원과 맞출 것

[통신계약_MES_v0.1.md 6절](docs/통신계약_MES_v0.1.md)

R1(이벤트 토픽·이름, 명령 받기), R3(불량 위치 기준점), R7(WPF가 쓸 REST·MQTT), 팀장(도크·팔레트 이름).
WPF에 제공할 REST·MQTT 항목과 DTO 사용 방식은 미정 / 담당 R6·R7 확인입니다. 서버 DTO는 `src/WaferMes/Services/Dto.cs`에서 확인합니다.

## MQTT 브로커 점검 도구 (`deploy/`)

| 파일 | 내용 |
|---|---|
| `MOSQUITTO_OPEN.bat` | Mosquitto가 다른 PC(R1·AGV·WPF) 접속을 받도록 설정 열기 (관리자 권한) |
| `MQTT_LOG.bat` | 오가는 메시지를 색으로 구분해 화면·`deploy/mqtt_logs/`에 기록 |
| `MOSQUITTO_DETAIL_LOG.bat` | 브로커 접속·끊김 상세 기록 |

## 현재 연동 범위

MES의 가짜 라인·웹·DB 기능과 실제 라인 연동 완료는 구분합니다. MES 전용 명령 토픽은 [R1·R6 회신](../docs/협의/2026-11-17_R6_회신_R1_MES명령_SPC.md)을 따르며, R1의 명령 수신·결과 응답은 후속 구현입니다. 실물 라인·실물 AGV의 전체 연동 검증은 남아 있습니다.
