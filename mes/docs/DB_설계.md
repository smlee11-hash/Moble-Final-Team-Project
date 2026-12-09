# MES DB 설계 (SQLite)

> 상태: 기준 · 담당: R6 조민경 · 최종 수정: 2026-12-09

DB는 **SQLite 파일 하나**(`src/WaferMes/mes_dev.db`)입니다. 설치·계정이 필요 없고, MES와 AGV 배차 프로그램이 같은 파일을 씁니다 (WAL 모드라 한쪽이 읽는 중에도 다른 쪽이 기록 가능).
2026-11-20부터 MySQL 지원은 뺐습니다.

표 13개. 정의는 `src/WaferMes/Data/Db.cs`(CREATE TABLE)와 `Data/Rows.cs`(C# 클래스), 같은 내용의 SQL은 `sql/schema_sqlite.sql`.
날짜는 글자(TEXT), JSON도 글자(TEXT), 참·거짓은 0/1(INTEGER)로 저장합니다.

열 이름은 `snake_case`(disc_no), C# 속성은 `PascalCase`(DiscNo) — Dapper가 자동으로 연결합니다.

```mermaid
erDiagram
    recipes ||--o{ lots : "버전 고정"
    lots ||--o{ discs : "로트의 원판"
    discs ||--o{ die_results : "다이 4개"
    discs ||--o{ marks : "마킹 점"
    discs ||--o{ pallet_slots : "칸 적재"
    pallets ||--o{ pallet_slots : "칸 4개"
    discs ||--o{ events : "시간순 기록"
    lots ||--o{ alarms : ""
    lots ||--o{ holds : "SPC 보류"
    pallets ||--o{ agv_tasks : "교환"
    agv_tasks ||--o{ agv_dock_requests : "허가 요청 발행"
    equipment_states }o--|| lots : "시간대로 연결"
```

| 표 | 한 줄 | 핵심 열 | 설계 이유 |
|---|---|---|---|
| `recipes` | 레시피 버전 | name, **version**, belt_speed, ideal_cycle_s, params(JSON) | 고치지 않고 새 버전 추가 → 지난 로트 기록 보존 |
| `lots` | 생산 단위 | lot_no, **recipe_snapshot(JSON)**, planned_qty, fed_count, status(PENDING·RUN·DONE·CANCELED), reserved_at, req_id, activate_cmd_id | 예약할 때 레시피를 사본으로 고정, R1 활성화 요청 ID로 중복 활성화 방지 |
| `discs` | 원판 **한 번 통과** | disc_no, **pass_no**, result, state, pallet, slot, angle, notch_err, run_id(운전 회차), **cycle_id**(처리 건), recipe_version, lot_check | 원판 15개를 번호 그대로 다시 넣어도 이력이 겹치지 않음. lot_check = 귀속 확인 필요(UNKNOWN_LOT·LOT_MISMATCH) |
| `die_results` | 다이 판정 | die, status, defect_type, x_mm, y_mm, area | 웨이퍼 맵·파레토·다이 위치별 불량률 |
| `marks` | 마킹 점 | die, x_mm, y_mm, **inside**, err_mm, skipped | 검사 → 마킹 → 카메라 확인 폐루프 기록 |
| `events` | 받은 메시지 원본 | ts, topic, name, disc_no, payload(JSON), **msg_key(UNIQUE)** | 재현·감사. 재전송 메시지 중복 저장 방지 |
| `alarms` | 알람 관리 | code, level, raised_at, **acked_at/by**, cleared_at | 발생·확인·해제 시각과 처리자 → MTTR |
| `equipment_states` | 설비 상태 구간 | equip, state, **e10**, started_at, ended_at | SEMI E10 분류 → 가동률·OEE |
| `pallets` | 팔레트 | code, dock, status, trips | 도크 맵 |
| `pallet_slots` | 칸 적재 이력 | pallet_id, slot_no, disc_id, placed_at, emptied_at | `emptied_at IS NULL` = 지금 그 칸에 있음 |
| `agv_tasks` | AGV 배차 (배차 프로그램이 기록) | **cmd_id(UNIQUE, A7)**, dock, full/spare, trigger_src, status, retries, req_id, permit·permit_req·permit_at | 명령 번호로 ACK·재전송·중복 실행 방지, R1 도크 사용 허가(마지막 요청 ID) |
| `agv_dock_requests` | 도크 허가 발행 이력 | task_id, **request_id(UNIQUE)**, mismatch, granted | 허가 응답을 못 받았을 때 발행을 시도한 번호만 대조하고, 새 허가 주기가 시작되면 이전 이력을 정리 |
| `holds` | SPC 보류 · 원판 보류 | rule_name, die, disc_ids, triggered_at, released_by, separation, location, recovered_at/by | 누가 왜 풀었는지, 실물 재검 분리·회수까지 남김 |

## 자주 쓰는 SQL

```sql
-- 7번 원판 이력 (최신 통과부터)
SELECT id, pass_no, result, state, pallet_code, slot_no, inspected_at, finished_at
FROM discs WHERE disc_no = 7 ORDER BY id DESC;

-- 7번 원판 최신 통과의 시간순 기록
SELECT ts, equip, name FROM events
WHERE disc_id = (SELECT MAX(id) FROM discs WHERE disc_no = 7) ORDER BY ts;

-- 로트별 수율
SELECT l.lot_no, COUNT(*) AS 검사, SUM(d.result='OK') AS OK, ROUND(AVG(d.result='OK')*100,1) AS 수율
FROM lots l JOIN discs d ON d.lot_id = l.id GROUP BY l.id ORDER BY l.id DESC;

-- 불량 종류 파레토
SELECT defect_type, COUNT(*) AS 건수 FROM die_results WHERE status='NG'
GROUP BY defect_type ORDER BY 건수 DESC;

-- 다이 위치별 불량률
SELECT die, ROUND(AVG(status='NG')*100,1) AS 불량률 FROM die_results GROUP BY die;

-- 알람 MTTR (초)
SELECT code, COUNT(*) AS 횟수, ROUND(AVG((julianday(cleared_at) - julianday(raised_at)) * 86400),1) AS MTTR
FROM alarms WHERE level='ALARM' AND cleared_at IS NOT NULL GROUP BY code;

-- 지금 팔레트 맵
SELECT p.code, p.dock, s.slot_no, d.disc_no
FROM pallets p LEFT JOIN pallet_slots s ON s.pallet_id=p.id AND s.emptied_at IS NULL
LEFT JOIN discs d ON d.id=s.disc_id ORDER BY p.code, s.slot_no;
```
