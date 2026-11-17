# Wafer Line MES (C#) — 2팀 최종 프로젝트 R6 (MES 서버 · DB · 웹)

라인에서 오는 모든 보고(MQTT)를 받아 **기록하고, 판단하고, 보여 주는** 공장 서버입니다.
**C# · ASP.NET Core (.NET 10) · Dapper + MySQL/SQLite · MQTTnet · ClosedXML**

```
 ① 설비      아두이노 · 카메라 · myCobot · 플로터 · AGV
 ② 설비 제어  C# 라인 컨트롤러(R1) + 검사·로봇·마킹 서비스
                 │  line/+/event · line/+/state · line/alarm          ▲ line/cmd (HOLD_FEED …)
                 ▼                                                     │
 ③ MES ─────  [MqttWorker] → [MesService: 원판 추적 · 알람 · SPC 자동 보류 · AGV 배차] → MySQL
                 │  mes/kpi · mes/disc/{번호} · mes/pallets (유지)     │ agv/cmd SWAP
                 ▼                                                     ▼
 ④ 화면      WPF 운전 화면(R7) · 이 MES 관리 웹(REST/SSE) · 엑셀         AGV
```

## 할 수 있는 것

| 기능 | 실제 공장 개념 | 어디서 보나 |
|---|---|---|
| **공정 3D**: 팀 3D 라인 배치 그대로, MES가 받은 실제 이벤트로 원판·로봇·플로터·AGV가 움직임 (원판은 스티커 v0.2 모양) | Digital Twin | 웹 「공정 3D」 `/line` |
| **원판 추적**: "7번 원판 어떻게 됐어?" → 한 문장 답 + 웨이퍼 맵 + 시간순 기록 + 재투입 이력 | Traceability | 웹 「원판 추적」, `GET /api/discs/7` |
| **SPC 연속 불량 경고**: 같은 다이 위치 3장 연속 불량 → 경고(다이 위치·원판 번호·불량 종류), 공급은 계속. `SpcAutoHold=true`면 공급 보류 명령 + 알람, 사유 남기고 해제 | SPC · Auto Hold | 웹 「알람 · 보류」 |
| **알람 관리**: 발생 → 확인(누가) → 해제, 지속 시간, MTTR·MTBF | Alarm Management | 웹 「알람 · 보류」 |
| **AGV 배차**: 팔레트 만재 → 예비 팔레트 예약 후 SWAP, ACK 없으면 같은 번호로 재전송 → 알람, AGV 바쁘면 대기열 | MCS / AMHS | 웹 「팔레트 · AGV」 |
| **팔레트 전자 맵**: 도크 5곳 · 팔레트 4장 · 칸마다 원판 번호 | FOUP map | 웹 「팔레트 · AGV」 |
| **KPI**: 수율, UPH, 택트, 불량 파레토, 다이 위치별 불량률, 마킹 정확도 | Yield · Pareto | 웹 「대시보드」 |
| **OEE**: 설비 상태를 SEMI E10 6분류로 → 가용률 × 성능 × 품질 | OEE · E10 | 웹 「대시보드」 |
| **레시피 버전**: 고치지 않고 새 버전, 로트 시작 때 사본 고정 | Recipe Mgmt | 웹 「로트 · 레시피」 |
| **엑셀 내보내기**: 요약·원판·다이·마킹·알람·이벤트 6장 | 리포트 | 로트 목록의 [엑셀] |
| **중복 방지**: 같은 메시지를 다시 받아도 한 번만 기록 | 멱등성 | `events.msg_key` UNIQUE |

## 실행 방법 ① — Visual Studio (개발할 때)

1. **.NET 10 SDK** 설치 (dotnet.microsoft.com → .NET 10.0 → SDK x64). Visual Studio 2026이면 이미 들어 있음
2. `WaferMes.sln` 더블클릭 → 솔루션 탐색기에서 **WaferMes** 오른쪽 클릭 → **시작 프로젝트로 설정** → **F5**
3. 브라우저 `http://127.0.0.1:5000`
4. 가짜 라인: **WaferMes.FakeLine** 오른쪽 클릭 → 디버그 → 새 인스턴스 시작
   (또는 `run_fake_line.bat`)

Visual Studio 없이: `run_mes.bat` → `run_fake_line.bat` (둘 다 .NET 10 SDK 필요)

## 실행 방법 ② — 설치 없이 바로 (실행판 zip)

`WaferMes-실행판-win-x64.zip` 압축 풀기 → `run_mes.bat` → `run_fake_line.bat`.
.NET 설치가 필요 없습니다. "Windows의 PC 보호" 창이 뜨면 **추가 정보 → 실행**.

## 필요한 것: Mosquitto (MQTT 브로커)

mosquitto.org/download → Windows 64-bit 설치 → 「서비스」에서 **Mosquitto Broker 시작**.
다른 PC(라인 컨트롤러·AGV·WPF)가 접속하려면 `deploy/mosquitto.conf` 두 줄을 설치 폴더의 `mosquitto.conf`에 추가 → 서비스 재시작.
방화벽 창이 뜨면 **개인·공용 둘 다 체크 → 액세스 허용** (1883 MQTT, 5000 웹).

## DB 바꾸기: SQLite(연습) ↔ MySQL(발표·실사용)

`src/WaferMes/appsettings.json` (실행판은 `WaferMes/appsettings.json`)에서 **한 단어만** 바꿉니다.
```json
"Provider": "sqlite"     →     "Provider": "mysql"
```
MySQL을 쓰려면 먼저 `mes` 계정을 만드세요: MySQL Workbench에서 `sql/create_db.sql` 열고 ⚡ 실행
(또는 `mysql -u root -p < sql\create_db.sql`). 표 12개는 MES가 처음 켜질 때 자동으로 만듭니다.

## 가짜 라인 (`tools/WaferMes.FakeLine`)

라인 컨트롤러가 보낼 메시지를 **신호표 v0.3 순서 그대로** 흉내 냅니다.
불량은 **웨이퍼 모형 스티커 v0.2 정답표 그대로** (예: 4번 = D1 끊김, 18번 = 다이 4개 모두 불량) — 인쇄한 스티커와 화면이 똑같이 나옵니다. 부품이 오기 전에 MES·WPF를 먼저 완성할 수 있습니다.

| 옵션 | 뜻 |
|---|---|
| `--discs 30` `--speed 2` | 30장 처리(원판 15장을 돌려 씀 → 재투입 이력), 2배속 |
| `--random` `--pool 15` `--ng 0.3` | 정답표 대신 무작위 불량 |
| `--faults` | 공급 걸림 · 검사 실패 · 번호 불일치 · 마킹 다이 밖 · 로봇 정비 |
| `--spc-demo` | 4·5·6번째에 05·09·13번(모두 D2 불량) → **SPC 자동 보류** (웹에서 해제해야 재개) |
| `--manual-ack` | 알람을 웹에서 [확인]해야 풀림 |
| `--agv-drop-ack` | AGV가 첫 명령을 못 받은 척 → **재전송** 시연 |
| `--agv-only` / `--no-agv` | AGV만 가짜 / 진짜 AGV 사용 |
| `--lose-acks` | MES 저장 확인을 10 % 못 받은 척 → 같은 이벤트 ID로 재전송 (DB엔 한 번만) |

## 발표·면접 시연 순서 (5분)

1. 「공정 3D」 띄우고 가짜 라인 실행 → 원판이 검사·로봇·마킹·AGV를 실제 이벤트대로 지나감. 대시보드로 넘어가 KPI 확인
2. 6번째 원판에서 **SPC 자동 보류** 알림 → 「알람·보류」에서 사유 입력 후 해제 → 공급 재개
3. 팔레트 4칸 참 → 「팔레트·AGV」에서 **자동 배차**, 재전송(↻) 표시, 두 번째 팔레트는 **대기열**
4. 「원판 추적」에 `7` → 한 문장 답 + 웨이퍼 맵(불량 위치·마킹 점) + 시간순 기록
5. 「로트」에서 엑셀 내려받기 → 6장 시트

## 코드 구조

```
WaferMes.sln
src/WaferMes/                    MES 서버 (ASP.NET Core)
  Program.cs                     시작: 설정 읽기 → DB 준비 → 서비스 등록 → 웹 실행
  MesOptions.cs                  appsettings.json "Mes" 설정 클래스
  Contracts.cs                   MQTT 토픽 · 원판 상태 · 알람 코드 · E10 약속
  Data/Db.cs                     DB 연결, CREATE TABLE(12개, MySQL·SQLite 공용), 트랜잭션(Tx)
  Data/Rows.cs                   표 한 줄 = C# 클래스 (Dapper가 snake_case ↔ PascalCase 연결)
  Services/MesService.cs         ★ 핵심 판단: 원판 추적 · 알람 · SPC 보류 · AGV 대기열 배차
  Services/KpiCalc.cs            수율 · UPH · 파레토 · OEE(E10) 계산
  Services/MqttWorker.cs         MQTT 연결·재연결, 받은 메시지 순서대로 처리, 0.5 s 주기 작업
  Services/ExcelExport.cs        엑셀 6장 (ClosedXML)
  Services/Story.cs              "7번 원판 어떻게 됐어?" 한 문장 답
  Api.cs                         REST API + SSE(실시간) + 화면 주소
  wwwroot/                       웹 화면 (HTML · JS · Chart.js · three.js r128, 인터넷 없이 동작)
  wwwroot/static/line3d.js       공정 3D: SSE 이벤트 → 3D 동작 (장치마다 대기열)
tools/WaferMes.FakeLine/         가짜 라인 + 가짜 AGV (MQTTnet)
tests/WaferMes.Tests/            자동 시험 21개 (xUnit, 브로커·MySQL 없이) → run_tests.bat
sql/  docs/  deploy/             DB 계정 · 표 정의 / 통신 계약 · DB 설계 · REST API / Mosquitto 설정
```

**동시성 설계**: MQTT 메시지와 웹 명령(알람 확인·보류 해제·배차)이 동시에 와도 `MesService`의 `SemaphoreSlim`으로 한 번에 하나씩 처리 → DB 경합·이중 배차 없음. 화면 조회는 읽기 트랜잭션이라 기록을 막지 않음.

## R1(라인 컨트롤러)과의 약속 → `docs/R1_R6_연동_MES구현_v0.2.md`

R1 「운전 설계 초안」 반영: `STATE?` 상태 응답 · 이벤트마다 `EVENT_SAVED` 저장 확인(같은 ID 재전송 = 한 번만 기록, 다른 내용 = 충돌) ·
`runId`로 원판 추적 · `SWAP_REQUEST` → `SWAP_ACK/PROGRESS/DONE/ERR` · `HOLD_DISC`(원판 하나 보류) · 적재 방향 판정 · 배출 추정.
가짜 라인도 같은 방식으로 동작 (`--lose-acks`: 저장 확인을 못 받은 척 → 재전송 시연).

## 팀원과 맞출 것 → `docs/통신계약_MES_v0.1.md` 6절

R1(이벤트 토픽·이름, 명령 받기), R3(불량 위치 기준점), R7(WPF가 쓸 REST·MQTT), 팀장(도크·팔레트 이름).
R7(WPF)은 같은 C#이라 `Services/Dto.cs`의 레코드(DiscDto, AlarmDto …)를 그대로 가져가 JSON을 받으면 됩니다.

## 확인 상태 (2026-11-13)

- 자동 시험 21개 통과 (SQLite) — R1 연동 6개 추가: 저장 확인·재전송·충돌, STATE?, 교체 요청 흐름, 교체 실패 사유, 원판 보류, A1 칸·방향·마킹·추정
- R1 방식 가짜 라인 + MariaDB: 이벤트 126건 저장 확인, 재전송 13건에도 중복 기록 0건, SWAP_REQUEST → SWAP_DONE, HOLD_DISC 적용 → 받침 대기 → 해제, 예전 DB에 새 칸 자동 추가
- 밝은 화면 · 스티커 v0.2 웨이퍼 맵 · 공정 3D: 가짜 라인 24장(SPC 보류·해제, AGV 교환 3회)으로 화면 오류 없이 동작 확인
- **MariaDB 10.11 + Mosquitto 2.0** 위에서 C# 서버 + C# 가짜 라인 26장 끝까지: SPC 보류 → 해제, 공급 걸림 3회, 번호 불일치, AGV 재전송, 팔레트 교환 4회(대기열), 엑셀 6장 확인
- Windows 실행판은 같은 방식(단일 파일)의 리눅스판으로 동작 확인 — Windows PC에서 직접 실행은 아직
- **실물 라인·실물 AGV와는 아직 연결 안 함** — 라인 컨트롤러(R1)가 계약대로 발행하면 바로 붙음

## MQTT 브로커 점검 도구 (`deploy/`)

| 파일 | 내용 |
|---|---|
| `MOSQUITTO_OPEN.bat` | Mosquitto가 다른 PC(R1·AGV·WPF) 접속을 받도록 설정 열기 (관리자 권한) |
| `MQTT_LOG.bat` | 오가는 메시지를 색으로 구분해 화면·`deploy/mqtt_logs/`에 기록 |
| `MOSQUITTO_DETAIL_LOG.bat` | 브로커 접속·끊김 상세 기록 |
