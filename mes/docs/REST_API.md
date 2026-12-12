# MES REST API (WPF·웹용)

기본 주소: `http://<MES PC IP>:5000` · 응답은 JSON(UTF-8). 실시간 갱신은 MQTT 유지 메시지(`mes/...`) 또는 `/api/stream`(SSE).

## 조회

| 메서드 | 주소 | 설명 |
|---|---|---|
| GET | `/api/health` | MQTT·DB 연결, 설비별 마지막 응답(초), AGV 상태, `dispatcher`(배차 프로그램 상태)·`dispatcher_online`, `test_mode`(시험 설정) |
| GET | `/api/kpi?lot={id}` | KPI 전체 (lot 생략 = 진행 중 로트). 아래 예시 |
| GET | `/api/discs?lot=&result=NG&limit=100` | 원판 목록 (최신순, `limit` 최대 500). `?unassigned=true` 면 로트 미지정(`lot_id` 없음) 원판만 |
| GET | `/api/discs/{번호}` | **"7번 원판 어떻게 됐어?"** → `story`(한 문장), `disc`, `timeline`, `history`, `alarms`. 선택한 처리 건의 `can_hold`와 보류 상태 `hold`도 반환 |
| GET | `/api/discs/{번호}?pass_id={id}` | 같은 번호의 지난 통과 보기. 해당 처리 건이 없으면 HTTP 404 |
| GET | `/api/discs/{번호}?cycleId=c-18` | 처리 건(cycleId)으로 보기. `?runId=` 는 예전 형식 기록용. `history`에 `cycle_id`·`recipe_version`·`lot_check` |
| GET | `/api/discs/unassigned` | '귀속 확인 필요' 원판 (로트 번호가 MES에 없거나 서로 다름) |
| GET | `/api/lots` | 로트 목록. `status`: PENDING(적용 대기) · RUN · DONE · CANCELED. 마감 수량 `fed`(투입) · `inspected` · `ok`(양품, 귀속 확인 필요 원판 제외) |
| GET | `/api/lots/{id}/export.xlsx` | 엑셀 (요약·원판·다이 판정·마킹·알람·이벤트) |
| GET | `/api/recipes` | 레시피 (이름·버전) |
| GET | `/api/alarms?active=1&limit=100` | 알람 (active=1 이면 진행 중만) |
| GET | `/api/holds` | 보류 기록 (SPC · 원판). 원판 처리 건의 `pass_id`, 위치 `location`, 보류·해제 응답과 사유 `ack_result`·`ack_reason`·`release_ack`·`release_reason`, 해제 결과 미확인 `release_unconfirmed`를 표시 |
| GET | `/api/pallets` | 도크·팔레트·칸 맵 + AGV 배차 기록 (배차는 배차 프로그램이 같은 DB에 기록) |
| GET | `/api/events?limit=100&disc=7` | 받은 원본 메시지 |
| GET | `/api/stream` | Server-Sent Events (웹 화면 실시간). 한 줄 = `{type, ts, ...}` — `event`(equip·name·disc·text·**payload** 원문), `agv_task`(cmd_id·event·dock·full·spare·spare_dock), `dispatcher`, `lot`, `state`, `alarm`, `hold`, `kpi`, `disc` |

## 명령

| 메서드 | 주소 | 본문 | 설명 |
|---|---|---|---|
| POST | `/api/lots` | `{"recipeId":1,"qty":20,"operator":"조민경","reqId":"web-1"}` | **다음 로트 예약** (적용 대기, 레시피 버전 고정). 같은 `reqId` 재요청 = 같은 예약. 실제 적용은 R1 `LOT_ACTIVATE` |
| POST | `/api/lots/pending/cancel` | – | 예약 취소 |
| POST | `/api/lots/pending/activate` | `{"by":"web"}` | 시험 설정(`TestMode: true`)일 때만: R1 없이 예약 로트 바로 적용. 아니면 `ok:false` |
| POST | `/api/lots/current/end` | – | 현재 로트 종료 |
| POST | `/api/recipes` | `{"name":"STD","belt_speed_mm_s":50,"ideal_cycle_s":12,"note":"..."}` | 레시피 새 버전 |
| POST | `/api/alarms/{id}/ack` | `{"by":"작업자"}` | 알람 확인 (라인 알람은 라인에 `ALARM_ACK` 요청) |
| POST | `/api/discs/{no}/hold` | `{"cycleId":"c-18","by":"조민경","note":"조명 조정"}` | 선택한 원판 번호와 현재 처리 건을 대조한 뒤 `HOLD_DISC` 요청. 이미 끝난 처리 건에는 `ok:false` |
| POST | `/api/holds/{id}/release` | `{"by":"조민경","note":"조명 조정"}` | 원판 `RELEASE_DISC` 요청 접수. 같은 해제 `cmdId`의 `DONE`에서 그 처리 건만 해제. `ERR` 또는 응답 미확인 시 보류를 유지. 공급 보류는 기존 `RELEASE_FEED` 사용 |
| POST | `/api/holds/{id}/recovered` | `{"by":"조민경","note":"재검 책상"}` | 실물 재검: 분리 완료 또는 최종 적재·수거 위치가 확인된 회수 대상만 받음 (그 밖에는 `ok:false`, 해제 명령 없음) |
| POST | `/api/discs/pass/{id}/lot` | `{"lotNo":"L-251118-1000","by":"조민경"}` | 귀속 확인 필요 원판을 확인한 로트에 붙임 |
| POST | `/api/agv/dispatch` | `{"dock":"A"}` | 시험 설정(`TestMode: true`)일 때만: AGV 교환 요청 → 배차 프로그램에 `agv/dispatch/cmd` DISPATCH. 아니면 `ok:false` (실제 교체는 R1 교체 요청) |
| POST | `/api/pallets/return` | `{"pallet":"P1"}` | 반출 팔레트 반납 → 배차 프로그램에 RETURN_PALLET |

## `/api/discs/7` 예시

```json
{"ok":true,
 "story":"7번 원판 (2번째 통과): 12:02:37 검사 NG(D2 브리지, D3 패드 누락) → 마킹 2점(확인 1/2 다이 안) → NG 수거함에 있음 (12:02:39).",
 "disc":{"disc":7,"pass":2,"result":"NG","state":"IN_BIN","state_label":"수거함","angle_deg":22.4,
         "dies":[{"die":"D2","status":"NG","type":"BRIDGE","x_mm":7.01,"y_mm":5.84,"area_mm2":1.02}, "..."],
         "marks":[{"die":"D2","x_mm":5.4,"y_mm":5.2,"inside":true,"err_mm":0.28}, "..."]},
 "timeline":[{"ts":"2026-11-12T12:02:37.750","name":"INSPECTED","label":"검사","equip":"inspect"}, "..."],
 "history":[{"id":31,"pass":2,"result":"NG","state_label":"수거함"},{"id":7,"pass":1,"result":"NG","state_label":"수거함"}]}
```

## `/api/kpi` 주요 항목

| 키 | 뜻 |
|---|---|
| `counts` | 투입·검사·OK·NG·UNKNOWN·적재·수거함·반출·라인 안 |
| `yield` | 수율 = OK ÷ 검사 |
| `uph`, `takt_s`, `lead_time_s` | 시간당 처리량, 검사 간격, 검사→최종 위치 시간 |
| `pareto` | 불량 종류별 건수 (많은 순) |
| `dies` | D1~D4 위치별 불량 수·비율 |
| `oee` | `oee`, `availability`, `performance`, `quality`, `basis`(계산 기준) |
| `alarms` | 알람 수, ■정지 수, 정지 시간, MTTR, MTBF |
| `timeline`, `e10` | 설비별 상태 구간 (SEMI E10) |
| `marking`, `notch` | 마킹 점 다이 안 비율·평균 오차, 노치 오차 |
