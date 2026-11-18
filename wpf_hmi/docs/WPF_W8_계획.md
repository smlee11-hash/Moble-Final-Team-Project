# W-8 계획 — 지난 기록 화면을 R6 MES REST에 연결 (2026-11-18)

> 상태: 기준 · 담당: R7 이성민 · 최종 수정: 2026-11-18

> 근거: [mes/docs/REST_API.md](../../mes/docs/REST_API.md), MES 코드 `mes/src/WaferMes/Api.cs`·`Services/Dto.cs`·`Services/KpiCalc.cs`·`Services/Story.cs`·`Data/Rows.cs` (11-18 main),
> WPF `Core/Mes/IMesClient.cs`·`Kpi.cs`·`Recipes.cs`, [데이터목록 v0.2](WPF_데이터목록_v0.2.md) 3절(제안, MES 실제와 다름).
> 진행 방식: 계획 확인 → 단계마다 확인.

**R7 결정 (11-18)**
- 4절: **a·b·c·d·e·f·g 넣음** (d는 8-2), h·j 뺌, i 보류
- ⑤ 범위: **"이번 로트 / 지난 로트"**로 시작
- ⑥ 레시피: **A안** — `recipe_fields.json`에 `TODO(R6: MES가 칸 정의 제공 시 교체)`
- ③ 알람 확인: **MQTT `ALARM_ACK`(R1) 유지**
- 시각: MES PC = 한국 시각으로 읽음, 변환 한 곳(`MesMapper`)에 `TODO(R6 확인)`
- 8-1부터, 8-1 끝나면 PR 하나

**로트·레시피·화면 경계 확정 (11-18, R6 회신 반영)** — [협의/2026-11-18_R7_R1_R6_로트레시피_화면경계_확정](../../docs/협의/2026-11-18_R7_R1_R6_로트레시피_화면경계_확정.md)
- 로트는 MES 웹이 만들고(`mes/lot` retain, 레시피 사본 고정), R1은 그 로트로 운전, **WPF는 표시만**
- WPF `RECIPE_SELECT` 명령 없앰 → ⑥ 레시피는 **보기 전용** (8-3을 "레시피 보기 + 현재 로트 레시피 값 표시"로 줄임, 저장 없음)
- 위쪽 띠 로트·레시피 = `line/state`의 `lot`·`recipe`·`recipeVersion`, 비어 있으면 **"로트 없음"**
- 원판 보류·해제는 MES 웹 전용 → WPF에 버튼 없음, 상태 표시만 (어떤 이벤트·필드로 받을지는 TODO(R1))
- 빈 팔레트 반납·AGV 수동 배차는 MES 웹 전용 → WPF 작업자 신호의 `PALLET_RETURNED`는 TODO(R1) 표시만 (R1이 쓰는지 확인 뒤 정리)
- 레시피 `params` 키 주인: `belt_speed_mm_s` R1, `spc_n` R6, `inspect.*` R3, `marking` R5. `ideal_cycle_s`는 `params` 밖(R6)

## 0. 한눈에

- **목표**: ②웨이퍼 맵·이력 ③알람 이력 ⑤통계·OEE ⑥레시피를 가짜 MES 대신 R6 MES REST로 채운다. MES가 꺼져도 화면은 멈추지 않고 "MES ○ · 오래됨".
- **방법**: `IMesClient`는 그대로, `HttpMesClient`를 새로 끼운다. 설정 `Mes:Mode=fake|http`, `Mes:BaseUrl`. JSON ↔ 화면 모델 변환은 `MesMapper` 한 곳.
- **라인(MQTT)과 MES(REST)는 따로 고른다**: `Line:Mode=fake` + `Mes:Mode=http`도 가능 → 내 PC에서 `run_mes.bat` + `run_fake_line.bat`(MES 가짜 라인)로 지난 기록 화면만 시험.
- **MES 시각**: REST 시각은 오프셋 없는 MES PC 현지 시각(`yyyy-MM-ddTHH:mm:ss`, MES가 받은 UTC를 현지로 바꿔 저장 — `MesService.cs` 226행) → WPF는 현지 시각으로 읽음. TODO(R6) 확인.

## 1. 화면별 대응표 (WPF 칸 ↔ MES 응답)

표시: ✅ 그대로 / ✏️ 이름·형식만 다름 / 🧮 WPF가 계산 / ❌ MES에 없음 / ➕ MES에만 있음(4절)

### ② 웨이퍼 맵·이력 — `GET /api/discs`, `GET /api/discs/{no}`

| WPF (`DiscRecord`) | MES | 표시 |
|---|---|---|
| `No` | `disc` (번호 못 읽으면 null) | ✏️ null 처리 필요 (R6 질문 6) |
| `FedAt` | 없음. 목록엔 `inspected_at`, 상세 `timeline`의 투입 이벤트 | ❌ → 목록 열을 **"검사 시각"**으로 바꿈 |
| `Result` | `result` OK/NG/UNKNOWN | ✏️ |
| `DefectText` | `dies[].status=="NG"`의 `die`+`type`, UNKNOWN이면 `unknown_reason` | 🧮 |
| `Location` | `state_label` (+ `pallet`·`slot`) | ✏️ |
| `OnLine` | `finished_at == null` | 🧮 |
| `Inspection.Dies` | `dies[] {die, status, type(OPEN/BRIDGE/PAD_MISSING/OTHER), x_mm, y_mm, area_mm2}` | ✏️ (`PAD_MISSING`↔`MissingPad`) |
| `Inspection.AngleDeg` | `angle_deg` | ✅ |
| `Inspection.ProcMs` | 없음 | ❌ → "-" (모델을 nullable로) |
| `Inspection.FailReason` | `unknown_reason` | ✏️ |
| `Steps` (고정 7단계, 안 일어난 단계는 시각 없음) | 상세 `timeline[] {ts(ms), name, label, equip, payload}` — **일어난 것만** 시간순 | ✏️ → MES 순서 그대로 보여 줌 (고정 단계 틀은 버림) |
| `Lot` | 목록 `lot_id`(숫자), 상세 `lot`(로트 번호) | 🧮 목록은 `/api/lots`로 id→번호 |
| `Recipe` | 원판엔 없음. `/api/lots`의 `recipe`(시작 때 고정 사본) | 🧮 |
| 거르기: 번호 | `?no=` | ✅ |
| 거르기: NG만(NG+판정 불가) | `?result=NG` 하나만 | 🧮 두 번 조회하거나 받아서 거름 |
| (없음) | `story`, `marks[]`, `history[]`(재투입, `run_id`), `on_hold`, `notch_err_deg`, `slot_angle_ok` | ➕ |

- 원판 키: 같은 번호를 다시 넣으면 통과마다 줄이 생김 → 상세는 **최신 통과**, `?runId=`로 지난 통과 (`history[].run_id`).

### ③ 알람 이력 — `GET /api/alarms?limit=`

| WPF (`AlarmHistoryRow`) | MES (`AlarmDto`) | 표시 |
|---|---|---|
| `AlarmId` (R1 `alarmId` 문자열) | `id` (MES DB 숫자) | ❌ R1 알람과 이어 줄 키 없음 (R6 질문 3) |
| `Code` / `Level` | `code` / `level` ALARM·WARN | ✅ / ✏️ |
| `Title` | `name` (MES 한국어 이름) | ✏️ (없으면 WPF `AlarmCatalog`) |
| `Detail` | `message` | ✏️ |
| `RaisedAt`·`AckAt`·`ClearedAt` | `raised_at`·`acked_at`·`cleared_at` | ✏️ |
| `Handler` | `acked_by` | ✏️ |
| `Memo` | 없음 | ❌ |
| 기간 `from` | 없음 (`limit`만, 최신순) | 🧮 받아서 거름 |
| (없음) | `source`(LINE/MES/AGV), `equip`, `disc`, `duration_s` | ➕ |

- 알람 확인 버튼은 **지금처럼 MQTT `ALARM_ACK`(R1)** 유지. MES `POST /api/alarms/{id}/ack`는 안 씀 (두 번 보내지 않게, R6 질문 3).

### ⑤ 통계·OEE — `GET /api/kpi?lot={id}`

| WPF (`KpiReport`) | MES | 표시 |
|---|---|---|
| 범위 이번 로트 / 오늘 / 전체 | **로트 하나만** (`lot` 생략 = 진행 중 로트, 없으면 가장 최근) | ❌ 오늘·전체 없음 → **"이번 로트 / 지난 로트(목록에서 고름)"** (R7 결정 11-18, 8-2 반영) |
| `Inspected`·`Ok`·`Ng`·`Unknown` | `counts.inspected`·`ok`·`ng`·`unknown` | ✅ |
| `OeePct`·`AvailPct`·`PerfPct`·`QualPct` | `oee.oee`·`availability`·`performance`·`quality` (0~1) | 🧮 ×100 |
| `Defects` | `pareto[] {type, count}` | ✏️ |
| `DefectsByDie` | `dies {D1: {ng, total, rate, types}}` | ✏️ |
| `Yield5Min` | `series {labels, OK[], NG[], UNKNOWN[], bucket_s}` — 칸 크기가 로트 길이에 따라 60 s 이상 | 🧮 칸마다 수율 계산, 제목을 "구간별 수율(n분 간격)"으로 |
| `EquipTimes`(최근 15분) | `e10 {설비: {PRODUCTIVE, STANDBY, UNSCHEDULED_DOWN, SCHEDULED_DOWN, …초}}` — **로트 전체 기간** | 🧮 가동=PRODUCTIVE, 대기=STANDBY, 고장=…_DOWN. 기간이 다름을 표시. 설비 이름이 WPF 키와 같은지 R6 질문 7 |
| `Spc` | `GET /api/holds` (`rule, die, detail, triggered_at, released_at`) + 알람 `by_code`의 `SPC_WARN` | ✏️ (기본 설정은 경고만이라 보류가 거의 없음) |
| (없음) | `uph`, `takt_s`, `lead_time_s`, `alarms {count, stops, downtime_s, mttr_s, mtbf_s}`, `marking`, `notch`, `bin_count` | ➕ |

### ⑥ 레시피 — `GET /api/recipes` (보기 전용, 11-18 확정 — 저장·로트 시작은 MES 웹)

| WPF | MES | 표시 |
|---|---|---|
| `GetRecipeFieldsAsync` (칸 정의: 이름·단위·묶음·담당·종류) | **없음** (`/recipes/fields` 없음) | ❌ → 2절 제안 |
| `RecipeInfo.Name`·`Version`·`CreatedAt`·`Note` | `name`·`version`·`created_at`·`note` | ✏️ |
| `RecipeInfo.Author` | 없음 | ❌ (R6 질문 4) |
| `RecipeInfo.Values {키: 값}` | 고정 `belt_speed_mm_s`, `ideal_cycle_s` + 자유 JSON `params` (예: `inspect.min_defect_mm2`, `inspect.open_px`, `marking`, `spc_n`) | 🧮 평평하게 펴서 `params.inspect.open_px` 같은 키로 |
| ~~`SaveRecipeAsync`~~ | `POST /api/recipes` — MES 웹에서만 (11-18 확정) | WPF는 안 씀 → 저장 버튼 없앰 |
| ~~"다음 로트에 사용" (MQTT `RECIPE_SELECT` → R1)~~ | 로트는 MES 웹이 만들고 `mes/lot`으로 알림 (11-18 확정) | **없앰** |
| (새로) 지금 로트의 레시피 값 | `/api/lots` 맨 위(진행 중) 로트의 `recipe` 사본 | 🧮 ⑥에 "지금 로트: L-… · STD v1" 값 표시 |

**칸 정의가 없는 문제 — 제안 (A 추천)**
- **A. WPF가 칸 정의 파일을 가짐**: `recipe_fields.json`(라벨·단위·묶음·담당·범위)을 MES 키(`belt_speed_mm_s`, `params.inspect.open_px` …) 기준으로 둠. 파일에 없는 키도 "기타" 묶음에 글자 칸으로 보여 줌 → MES가 키를 늘려도 화면에서 사라지지 않음. 지금 `fake_recipes.json`의 칸(화면설계 예시)은 가짜 모드에만 남김.
- B. R6에게 `GET /api/recipes/fields` 추가 요청 — 기다리는 동안 ⑥이 막힘.

## 2. HttpMesClient 설계

```
 화면 VM ── IMesClient (그대로)
              ├─ FakeMesClient          Mes:Mode=fake (기본)
              └─ HttpMesClient (새로)   Mes:Mode=http
                    ├─ MesDtos     MES 응답 모양 그대로 (snake_case, WPF 쪽 사본 — MES DTO 공용화 전까지)
                    ├─ MesMapper   MesDtos → 화면 모델 (변환은 여기 한 곳)
                    └─ HttpClient  Mes:BaseUrl, 시간 제한 Mes:TimeoutSec
       MesHealth (새로) ── GET /api/health 주기 조회 → 위쪽 띠 "MES ●○", Changed 신호
```

- **설정** (`MesOptions`, `appsettings.json` "Mes"): `Mode` fake/http, `BaseUrl`(기본 `http://127.0.0.1:5000`. 팀 MES 주소는 미정 / 담당 R6 확인 → 정해지면 `appsettings.Local.json`), `TimeoutSec` 3, `PollSec` 5. 지금 `Line:MesBaseUrl`(빈 값)은 옮기고 지움.
- **JSON**: `JsonNamingPolicy.SnakeCaseLower`. 모르는 필드는 무시, 필수 필드가 없으면 그 응답만 버리고 로그.
- **시각**: 오프셋 없는 문자열은 이 PC 현지 시각으로 (MES PC와 같은 시간대 가정, TODO(R6)). 오프셋이 붙어 오면 `ToLocalTime`.
- **실패·타임아웃·MES 꺼짐**
  - 조회 실패는 `MesUnavailableException` 하나로 → VM은 **마지막 값을 그대로 두고** 화면 위에 "MES 연결 안 됨 · 마지막 조회 HH:mm:ss" (오래됨)
  - `MesHealth`가 `/api/health` 실패하면 위쪽 띠 "MES ○", 성공하면 "MES ●" (`mqtt`·`db`가 false면 ▲ 글자로)
  - 로그는 처음 실패만 경고, 이어지는 실패는 Debug (MQTT와 같은 방식)
- **새 기록 알림 (`Changed`)**: `/api/health`의 `received`(MES가 받은 메시지 수)가 늘면 `Changed` → 보고 있는 화면만 다시 조회. SSE는 쓰지 않음 (4절).
- **쓰기**: 없음 — WPF는 MES에 읽기만 (레시피 저장·로트·보류는 MES 웹, 11-18 확정). 알람 확인은 MQTT(R1).
- **테스트**: MES를 내 PC에서 돌려 받은 실제 JSON을 `tests/.../MesSamples/*.json`으로 저장 → 가짜 `HttpMessageHandler`로 `HttpMesClient`·`MesMapper` 시험 (MES 없이 돌아감). 꺼짐·타임아웃·500·깨진 JSON도.

## 3. 화면별로 바뀌는 것

- **② 웨이퍼 맵·이력**
  - 목록 열: 번호·**검사 시각**·결과·불량·위치·라인 안·로트
  - 상세 맨 위에 MES `story` 한 문장(4절 a), 아래 시간순 기록은 MES `timeline` 그대로
  - 재투입이면 "1번째 통과 / 2번째 통과" 고르기 (`history`, `runId`)
  - 웨이퍼 맵에 마킹 점(`marks`) 표시(4절 e)
- **③ 알람 이력**: 기간 거르기는 받아서, 열에 "출처(라인/MES/AGV)"·"지속 시간" 추가 가능, 메모 열은 비움. 활성 알람은 지금처럼 MQTT `line/alarm`
- **⑤ 통계·OEE**: 범위 탭을 "이번 로트 / 지난 로트"로(R6 답 전엔 오늘·전체 탭을 꺼 둠), 5분 수율 → 구간별 수율, 설비 시간 = 로트 전체 E10, SPC = 보류 기록 + SPC 경고 수
- **⑥ 레시피 (보기 전용, 11-18 확정)**: 칸 정의는 1절 A, 값은 MES 키, 버전 목록 보기 + 지금 로트의 레시피 값 표시. 편집·저장·"다음 로트에 사용" 버튼은 없앰 (MES 웹 「로트·레시피」에서)
- **위쪽 띠**: 로트·레시피 = `line/state` 값, 비어 있으면 "로트 없음"

## 4. MES가 이미 주는데 WPF에 없는 것 — 넣을지 정해 주세요

| # | 무엇 | 어디에 | 일 | 추천 |
|---|---|---|---|---|
| a | `story` 한 문장 ("7번 원판 … NG 수거함에 있음") | ② 상세 맨 위 | 작음 | ✅ |
| b | MTTR·MTBF·정지 시간 (`alarms.mttr_s` …) | ⑤ 지표 칸 | 작음 | ✅ |
| c | UPH·택트·리드타임 | ⑤ 지표 칸 | 작음 | ✅ |
| d | 마킹 정확도(다이 안 비율·평균 오차), 노치 오차 | ⑤ | 작음 | 선택 |
| e | 마킹 점(`marks`) 위치 | ② 웨이퍼 맵 | 중간 | ✅ |
| f | 재투입 이력(`history`, `runId`) | ② 상세 | 중간 | ✅ |
| g | 엑셀 (`/api/lots/{id}/export.xlsx`) | ②③의 꺼 둔 [엑셀] 버튼 | 작음 | ✅ |
| h | SSE `/api/stream` 실시간 | 전체 | 큼 | ❌ — 라인 실시간은 이미 MQTT로 받음, 지난 기록은 `received` 조회로 충분 |
| i | MES MQTT 유지 메시지 `mes/status`·`mes/kpi`·`mes/alarms/active` | 위쪽 띠 MES ●○ | 중간 | 보류 — `mes/status`에 끊김(LWT)이 있는지 R6 답 뒤 |
| j | SPC 보류 해제·AGV 배차·팔레트 맵 | — | — | ❌ MES 관리 웹 몫 |

## 5. R6에게 물어볼 것 (코드에서 확인한 사실만 근거로)

1. **시각**: REST 시각이 오프셋 없는 MES PC 현지 시각인데, MES PC가 늘 한국 시각인지, 오프셋(`+09:00`)을 붙여 줄 수 있는지
2. **KPI 범위**: `/api/kpi`는 로트 하나만 — WPF ⑤의 "오늘·전체"가 필요한지, 아니면 WPF를 "이번 로트 / 지난 로트"로 바꿔도 되는지
3. **알람**: MES 알람 `id`와 R1 `line/alarm`의 `alarmId`를 이어 줄 키가 있는지. WPF는 알람 확인을 MQTT `ALARM_ACK`(R1)로 보내는데, MES `acked_at`·`acked_by`가 그때도 채워지는지 (MES `POST .../ack`는 WPF가 안 써도 되는지)
4. **레시피 칸**: 칸 정의(라벨·단위·범위)를 MES가 줄 계획이 있는지, 없으면 WPF 파일(`recipe_fields.json`)로 관리해도 되는지. `author` 필드를 추가할 수 있는지 — `params` 키 주인은 11-18 확정 (위 R7 결정)
5. ~~**로트 시작·레시피 적용**~~ → 11-18 확정: 로트는 MES 웹이 시작, `RECIPE_SELECT` 없앰
6. **번호 없는 원판**: `disc`가 null인 기록(번호 못 읽음)을 화면에서 어떻게 부를지, `?no=`로 찾을 방법
7. **설비 이름**: `e10`·`timeline`의 설비 키 목록(`line/{설비}/state`에서 옴) — WPF 흐름 띠 키(`feeder`, `cam1` …)와 같은지
8. **MES 주소**: 팀 시연 때 MES PC 주소·포트 (브로커와 같은 PC인지)
9. **MES 생존**: `mes/status` 유지 메시지에 LWT(offline)가 있는지 → 있으면 WPF "MES ●○"를 MQTT로 볼 수 있음
10. **DTO 공유**: MES DTO를 공용 `contracts`로 옮길 계획(결정사항 미정 줄) — 그 전까지 WPF는 응답 모양 사본을 둠

## 6. 단계

| 단계 | 내용 | 확인 방법 |
|---|---|---|
| **8-1** 기반 + ② ③ 읽기 | `MesOptions`, `HttpMesClient`(원판 목록·상세·알람 이력), `MesMapper`, `MesHealth`(MES ●○, `received`로 새로고침), 오래됨 표시. 4절 a·f(고르면) | 내 PC `run_mes.bat` + `run_fake_line.bat` → `run_hmi_fake.bat --Mes:Mode=http` → ②에서 7번 원판 = MES 웹 「원판 추적」 7과 같음, ③ = 「알람·보류」와 같음. MES 끄면 "MES ○ · 오래됨", 켜면 복구. 테스트: 저장한 실제 JSON으로 매퍼·실패 처리 |
| **8-2** ⑤ KPI | 로트 선택(`/api/lots`), KPI 변환·계산, 4절 b·c·d(고르면) | ⑤ 숫자가 MES 웹 「대시보드」와 같음 (수율·OEE 3요소·파레토·다이별). 테스트: 고정 JSON → 계산값 |
| **8-3** ⑥ 레시피 보기 + 로트 경계 | 칸 정의(1절 A, `recipe_fields.json` TODO(R6)), 레시피 버전 목록·값 **보기만** + 지금 로트 레시피 값 표시. `RECIPE_SELECT`·저장 버튼 없앰. 위쪽 띠 로트·레시피 = `line/state`(비면 "로트 없음"). 보류 상태 표시·`PALLET_RETURNED`는 TODO(R1) 표시만 | ⑥ 값 = MES 웹 「로트·레시피」의 같은 버전 값, 지금 로트 = MES 웹 진행 중 로트. 로트 없으면 위쪽 "로트 없음" |
| **8-4** 엑셀·마킹 점 | 4절 e·g (고르면) | [엑셀] → MES 엑셀 파일 저장, 마킹 점 위치 = MES 웹 맵 |
| **8-5** 카메라 | R3·R4·R5 영상 주소·형식 받은 뒤 | 미정 / 담당 R3·R4·R5 확인 — 지금은 시작하지 않음 |
| 문서 | CLAUDE.md·README·진행기록·데이터목록 v0.3(3절을 MES 실제로) | 단계마다 |

> **진행 (11-18) 8-1 완료**
> - `Mes:Mode=http`·`Mes:BaseUrl`·`TimeoutSec`·`PollSec`, `Core/Mes/Http/`(`HttpMesClient`·`MesMapper`·`MesDtos`), `MesStatus`
> - ② 목록 = 통과마다 한 줄(같은 번호 재투입은 `28·2`), 열 이름 "검사 시각", 고르면 상세 조회 → 한 문장 답(a)·통과 고르기(f)·MES 이력 그대로
> - ③ 알람 이력 = MES `/api/alarms` (기간은 받아서 거름), 알람 확인은 MQTT `ALARM_ACK` 그대로
> - 위쪽 띠 MES ●(성공)·○(실패)·?(첫 조회 전)·▲(MES가 브로커·DB에 못 붙음), 실패하면 화면 위 노란 띠 "MES 조회 실패 · 화면 값은 마지막으로 받은 것 (오래됨)"
> - ⑤·⑥은 http 모드에서 "다음 단계(8-2·8-3)에서 연결" 안내만
> - 테스트: MES 실제 응답(11-18 이 PC, MES 가짜 라인 30장)을 `tests/WpfHmi.Tests/MesSamples/`에 저장해 씀 → 18개 추가, 전체 210개 통과
> - 화면 확인: 이 PC에서 MES + MES 가짜 라인 → `--Mes:Mode=http`로 ②(18번 2번째 통과·한 문장 답·이력 20줄)·③(알람 5건) 표시 확인

> **진행 (11-18) 8-2 완료**
> - `IMesClient.GetLotsAsync()`·`GetKpiAsync(lotKey)` (null = 이번 로트). `KpiRange`(이번 로트/오늘/전체) 없앰 → ⑤ "이번 로트 / 지난 로트(목록에서 고름)", 가짜 MES도 같은 방식
> - `MesMapper.Kpi`: `/api/kpi` 값 그대로(OEE ×100), 구간 수율 = series 칸마다 OK ÷ 판정(빈 칸 뺌), 설비 시간 = E10 로트 전체(PRODUCTIVE 가동 / UNSCHEDULED_DOWN 고장 / 나머지 대기, MES 웹 순서), SPC = `/api/holds` 중 로트 기간 것 + `SPC_WARN` 수
> - 4절 b·c·d: 지표 줄(수율·UPH·택트·리드·정지·MTTR·MTBF·마킹 점 다이 안·노치 오차), 시간 글은 MES 웹과 같은 모양("6분 19초")
> - 진행 중 로트가 없으면 "이번 로트"는 MES처럼 가장 최근 로트 + "진행 중인 로트가 없어 가장 최근 로트", 로트가 하나도 없으면 "로트 없음 — 로트는 MES 웹에서 만듭니다"
> - 테스트: MES 실제 응답(로트 1~3, `lots3`·`kpi_lot2`·`kpi_run_empty`·`holds`)으로 8개 추가, 전체 218개 통과. 화면: 이 PC MES로 ⑤ 이번·지난 로트 값 = `/api/kpi` 확인

- 8-1~8-3은 R6 답 없이도 시작 가능한 부분부터 (질문 2·4·5 답에 따라 ⑤ 범위 탭·⑥ 저장 일부만 늦춤)
- 가짜 MES는 그대로 둠 (기본 `Mes:Mode=fake`) → MES 없이도 화면 개발·테스트 가능
- PR #20 병합(11-18) 뒤 시작. 8-1 끝나고 PR 하나
