# R3 CAM1 로트 레시피 적용 회신

> 상태: 참고 · 담당: R3 양승희 · 최종 수정: 2026-11-20

## 실행

팀 통합본의 프로젝트 루트에서 `inspection.r3.mqtt_service`를 실행합니다. CAM1 시험 화면을 닫은 뒤 R1과 같은 브로커 주소를 사용합니다. 처음 실행하는 환경에서는 [Python 환경 설치](../../README.md)를 먼저 진행합니다.

```powershell
inspection\.venv\Scripts\python.exe -m inspection.r3.mqtt_service --camera 0 --mqtt-host "브로커주소" --mqtt-port 1883
```

## 요청과 완료 확인

- 요청은 `line/r3/cmd`, 응답은 `line/r3/reply`를 사용합니다. QoS는 1이고 retain은 끕니다.
- `cmdId`와 `lotNo`는 비어 있지 않은 문자열, `recipeId`와 `recipeVersion`은 양의 정수입니다.
- R1은 라인을 비우고 정지한 상태에서 요청합니다. R3는 검사 구역이 비어 있을 때 `ACK`를 보내고 새 기준을 검사기에 적용한 뒤 `DONE`을 보냅니다.
- 같은 요청을 다시 보내면 해당 `cmdId`의 기존 최종 응답을 돌려줍니다. 이미 쓰인 ID로 내용이 바뀐 요청을 보내면 `CMD_ID_CONFLICT`로 응답합니다.

```json
{"cmdId":"recipe-r3-002","cmd":"APPLY_RECIPE","lotNo":"L-002","recipeId":1,"recipeVersion":3,"params":{"inspect":{"min_defect_mm2":0.12,"open_px":7}}}
{"cmdId":"recipe-r3-002","status":"ACK"}
{"cmdId":"recipe-r3-002","status":"DONE","lotNo":"L-002","recipeId":1,"recipeVersion":3}
```

## 지원하는 검사 설정

| `params.inspect` 키 | 허용값 | 검사기에 적용되는 값 |
|---|---|---|
| `min_defect_mm2` | 숫자 0.02~0.60 mm² | `judge.min_defect_area_mm2` |
| `open_px` | 정수 1~15 | `judge.open_px` |

`params.inspect`는 JSON 객체가 필요합니다. 생략한 키는 R3 서비스를 시작할 때 읽은 YAML 값을 사용합니다. 통합본 예시 설정은 0.12 mm²와 3 px이며, 현장 설정 파일이 있으면 그 값을 우선합니다. 빈 객체를 보내면 두 값 모두 시작 시 설정을 사용합니다. 레시피는 실행 중인 검사기에 적용되므로, R3를 재시작한 뒤에는 착수 시 레시피를 다시 전달해야 합니다.

실패 응답은 `{"cmdId":"recipe-r3-002","status":"ERR","reason":"INVALID_INSPECT_PARAMS"}` 형태입니다.

- `INVALID_RECIPE_METADATA` · 로트 번호, 레시피 ID 또는 버전이 잘못됐습니다.
- `INVALID_INSPECT_PARAMS` · 검사 설정 객체, 키 또는 값이 잘못됐습니다.
- `ZONE_BUSY` · 검사 구역에 원판이 있거나 검사 중입니다. 구역을 비운 뒤 새 `cmdId`로 요청합니다.
- `RECIPE_APPLY_FAILED` · 새 검사기를 준비할 수 없어 기존 설정으로 유지합니다.

## 시험할 때 확인할 것

1. 라인이 비어 있을 때 요청하고 `DONE`의 네 식별 필드가 요청과 일치하는지 확인합니다.
2. 첫 원판을 통과시킵니다. 검사 결과는 기존 `line/r3/event`로 나오며, `results/r3_pass_audit_YYYYMMDD.jsonl`의 해당 검사 `recipe.inspect`에서 적용값을 확인합니다.
3. 같은 `cmdId`와 내용으로 다시 요청해 기존 `DONE`만 돌아오는지 확인합니다. 같은 ID로 값을 바꾸면 `ERR`가 나옵니다.

모의 원판의 첫 검사에 적용된 값과 로컬 MQTT의 요청·응답을 확인했습니다. 팀 브로커에서 R1과 착수 왕복을 확인하는 실물 시험이 남아 있습니다.
