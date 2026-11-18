# W-7 계획 — MQTT로 라인 컨트롤러(R1)와 연결 (2026-11-16)

> 상태: 기준 · 담당: R7 이성민 · 최종 수정: 2026-11-18

> 근거:
> - R1 회신 [「2026-11-16_R1_R7_WPF_연동_회신」](../../docs/협의/2026-11-16_R1_R7_WPF_연동_회신.md)·[「11-17 최종회신」](../../docs/협의/2026-11-17_R1_R7_WPF_연동_최종회신.md)·[「11-17 대기시간 회신」](../../docs/협의/2026-11-17_R1_대기시간_회신.md)
> - R1 공통 타입 [contracts](../../contracts/README.md)와 [MQTT 예제](../../contracts/messages/r1-r7-mqtt-examples.json)
> - `WPF_데이터목록_v0.2.md` (공통 타입이 아직 없는 discs·counters·pallets만)
>
> 진행 방식: 단계마다 확인받고 다음으로 넘어간다.
> **진행 (11-18)**: 7-1~7-5와 라인 컨트롤러 생존 표시 완료, 첫 시험 통과. 남은 것: 7-6 데이터목록 v0.3, R1 실물로 7-5 확인 (6절).

## 0. 한눈에

- **목표**: WPF에서 [운전]을 누르면 MQTT로 R1에 `RUN`을 보내고, `ACK → DONE`과 `line/state`의 `RUNNING`을 받아 "운전 중"을 표시한다. R1이 말한 첫 시험 3가지가 통과하면 끝이다.
- **방법**: 지금 있는 `ILineSource` 자리에 `MqttLineSource`를 끼운다. 화면과 ViewModel은 그대로 두고, 설정 `Line:Mode=mqtt`로만 바꾼다.
- **공통 타입**: R1 `contracts/dotnet`이 **PR #4로 main에 들어왔다 (11-17).** 첫 시험은 **11-17 팀 브로커에서 3가지 통과** (R1 기본 실행 = RUN만, 3절 7-2 끝 진행 참고).
- **R1 최종 회신(11-17)으로 바뀐 것**: 비우기는 `RUNNING`에서만, 일시정지는 `DRAINING`을 거쳐 `PAUSED`(완료 대기 60초), 이벤트·알람·설비 `ts`는 UTC → 화면에서 한국 시각, 원판 끝은 `PLACED`·`BINNED`, `line/equip` 키는 WPF와 같음, `line/alarm`은 활성 배열(WPF와 같은 필드).
- **단계 순서**: 7-1 명령 규칙 → 7-2 MQTT 기반 → 7-3 공통 타입 연결 → 7-4 첫 시험 준비 → 7-5 결과 조회 → 7-6 문서

## 1. 확정된 값 ([R1 회신 11-16](../../docs/협의/2026-11-16_R1_R7_WPF_연동_회신.md))

| 항목 | 값 |
|---|---|
| 브로커 | `192.168.0.153:1883`, 로그인 없음 (R6 제공) |
| MQTT 라이브러리 | **MQTTnet 5.2.0.1603**<br>· nuget.org에서 확인함(11-16). net8.0 대상, 의존 패키지 없음<br>· 5.x에는 자동 재연결 클라이언트가 없어 재연결을 직접 만든다 |
| 공통 타입 | 프로젝트 참조 `contracts/dotnet/LineContracts.csproj`<br>· 네임스페이스 `Moble.LineContracts`<br>· 타입: `LineCommand`, `CommandAck`, `LineStateInfo`, `LineTopics`, `LineMessageJson.Options`<br>· 결과 조회용: `CommandResultRequest`, `CommandResult` |
| 시각 | `ts`는 `DateTimeOffset` |
| 명령 번호 | `W{yyyyMMdd}T{HHmmss}-{순번}`. 같은 초에 WPF가 여러 대 켜질 수 있으므로 실행별 식별자를 덧붙인다 |
| `line/cmd` | QoS 1, Retain 끔 |
| `line/cmd/ack` | 같은 `cmdId`로 `ACK`·`DONE`·`ERR` 응답. `ERR.reason`은 화면에 그대로 표시 |
| `line/state` | R1이 마지막 상태를 유지(retain) 발행 → 구독하자마자 현재 상태로 화면을 채운다 |
| 운전 규칙 | · `DRAINING`에서 `PAUSE` 허용<br>· `DRAINING`에서 `RUN` 허용: 비우기를 취소하고 운전, `DRAIN_DONE`은 보내지 않음<br>· `PAUSED`에서 `DRAIN` 허용<br>· 비상정지를 해제해도 점검하는 동안은 `ESTOP` 유지. 해제는 이벤트로 알림 → 점검이 끝나면 원판이 남았으면 `PAUSED`, 없으면 `IDLE` |
| 재접속 | 놓친 결과는 `line/cmd/result/get`으로 조회하고 `line/cmd/result`로 받는다. **명령을 자동으로 다시 보내지 않는다** |
| 기타 | 팔레트 칸 이름은 `A1` 형식, 원판 위치는 `location`을 먼저 씀, 원판 끝 표시는 `PLACED`·`BINNED` |

### 대기 시간 (R1·R7 11-17 정함, [협의/2026-11-17_R1_대기시간_회신](../../docs/협의/2026-11-17_R1_대기시간_회신.md))

첫 시험 실측은 ACK·DONE 모두 1초 미만(모의 R2). 값은 `appsettings.json`의 `Line:AckTimeoutSec`·`Line:DoneTimeoutSec`.

| 설정 | 값 | 무엇을 기다리나 | 넘으면 화면 |
|---|---|---|---|
| `AckTimeoutSec` | 3 s | **ACK** = R1이 명령을 접수함 | "응답 없음" |
| `DoneTimeoutSec:RUN` | 5 s | **DONE** = R2 메인 벨트 출력이 켜지고 R1이 `RUNNING`으로 바꿈 | "결과 확인 중" → 결과 조회(7-5) |
| `DoneTimeoutSec:DRAIN` | 5 s | **DONE** = 새 투입을 막고 `DRAINING`에 들어감. 비우기가 끝난 것은 DONE이 아니라 `DRAIN_DONE` 이벤트로 옴 | 같음 |
| `DoneTimeoutSec:PAUSE` | 60 s | **DONE** = 진행 중인 원판 처리가 끝나고 벨트 정지를 확인함 (`PAUSED`) | 같음 |
| `DoneTimeoutSec:Default` | 5 s | 그 밖의 명령의 DONE | 같음 |

- 완료 대기 시간은 명령을 보낸 때부터 잰다 (ACK 대기 포함).
- **RUN·PAUSE는 실물 R2 연결 뒤 다시 잰다** — 실물 R2는 시리얼 응답 대기가 기본 15 s인 구간이 있다. TODO(R1): 통합 모드에서 실측 후 값 조정.

## 2. 구조

```
            ┌───────────── WPF ─────────────┐
 화면·VM ── LineStore ── CommandService      │
                 │            │              │
            ILineSource (그대로)              │
         ┌───────┴────────┐                  │
   FakeLineSource    MqttLineSource (새로)   │
                         │                   │
                    LineMapper (새로)        │  ← 공통 타입 ↔ 화면 임시 모델 변환은 여기 한 곳
                         │                   │
                    MQTTnet 5.2              │
            └────────────┼──────────────────┘
                         │ 192.168.0.153:1883
                    Mosquitto ── R1 라인 컨트롤러
```

- **`MqttLineSource`** (Core `Sources/Mqtt/`)
  - 접속, 끊기면 재연결(대기 시간을 점점 늘림)
  - v0.2 토픽 구독
  - `line/cmd` 발행
  - 받은 메시지를 `LineMapper`에 넘겨 `LineMessage`로 바꾼 뒤 `MessageReceived`로 올린다
- **`LineMapper`**
  - JSON 원문을 화면 임시 모델로 바꾼다
  - 공통 타입이 있는 토픽(`state`·`cmd`·`cmd/ack`·`cmd/result`·`equip`·`alarm`·`event`·`link`)은 공통 타입을 쓴다 (`link`는 11-18부터)
  - 나머지(`discs`, `counters`, `pallets`, 이벤트의 `inspection`)는 공통 타입이 나올 때까지 v0.2 필드 이름으로 읽는다
  - 모르는 토픽이나 깨진 JSON은 로그에만 남기고 화면은 그대로 둔다
- **가짜 MES** (`FakeMesClient`)
  - mqtt 모드에서도 그대로 둔다. 실제 라인 메시지를 모아 ②③⑤ 화면을 채운다
  - 단, 이번 실행 동안 받은 것만 보인다
  - 진짜 MES REST는 W-8
- **mqtt 모드 차이**
  - 오류 넣기 단축키(Ctrl+Shift+F1~)는 동작하지 않게 한다(빈 구현)
  - 위쪽 칩은 "가짜 라인" 대신 "MQTT 192.168.0.153"으로 표시한다

## 3. 단계

### 7-1. 명령 규칙을 R1 합의에 맞추기 (공통 타입 없이 가능)

| 바꿀 것 | 지금 | 바꾼 뒤 |
|---|---|---|
| 명령 번호 | `W{HHmmss}-{순번}` | `W{yyyyMMdd}T{HHmmss}-{실행 4자}-{순번}`<br>예: `W20261116T090000-a1b2-31`<br>실행 4자는 켤 때 무작위로 정한다 → 형식은 R1 확인(6절) |
| 시각 | 임시 모델 `DateTime` | `DateTimeOffset` (`+09:00` 보존) |
| 응답 대기 시간 | `CmdTimeoutSec` 3초 하나<br>넘으면 "응답 없음" | ACK 대기와 완료 대기를 나눈다<br>· ACK가 안 오면 "응답 없음"<br>· ACK는 왔는데 완료가 안 오면 **"결과 확인 중"** |
| 운전 버튼 | 결과를 기다리는 동안 세 버튼 모두 잠금<br>일시정지는 `RUNNING`에서만<br>비우기는 `RUNNING`에서만 | 기다리는 동안에도 **일시정지는 열어 둠** (RUN·DRAIN만 잠금)<br>일시정지: `RUNNING`·`DRAINING` (내가 보낸 일시정지가 진행 중이면 잠금)<br>비우기: `RUNNING`만 (R1 11-17 ①)<br>운전: `PAUSED`·`DRAINING`·`IDLE` (일시정지 진행 중이면 잠금) |
| 일시정지 표시 | 바로 `PAUSED` | R1은 `PAUSE` → `DRAINING` → 원판 처리 후 `PAUSED`+`DONE`. 내가 보낸 일시정지를 기다리는 동안 위쪽 띠에 **"일시정지 중 · 현재 원판 처리 후 정지"** (R1 11-17 ②) |
| 가짜 라인 — 일시정지 | 바로 `PAUSED` | R1과 같게: `DRAINING`으로 바꾸고 라인이 비면 `PAUSED` + 그때 `DONE`. 그동안 RUN·PAUSE·DRAIN은 거부 |
| 가짜 라인 — 비상정지 해제 | `ALARM` + "비상정지 해제됨" 알람 → [확인] → `PAUSED` | `ESTOP` 유지 + 이벤트 "해제 · 장비 상태 확인 중" → 몇 초 뒤 원판이 있으면 `PAUSED`, 없으면 `IDLE`. 이벤트 `type`은 R1이 정할 때까지 `OPERATOR` (TODO(R1)) |
| 가짜 라인 — 비우는 중 운전 | `RUNNING`으로 바꿈 (`DRAIN_DONE` 안 보냄) | 그대로. 테스트만 추가 |
| 가짜 라인 — 일시정지 중 비우기 | 받음 | **거부** (R1과 같게 `RUNNING`에서만) |

- 팔레트 칸 이름은 바꾸지 않는다. R1이 `PLACED.to`에 `팔레트 A-1`로 보내므로 지금 WPF 표기와 같다 (11-17).
- 응답 대기 시간 설정: 7-1 때는 임시 값(ACK 1, RUN·DRAIN·기본 3, PAUSE 60). **첫 시험 뒤 11-17에 ACK 3, RUN·DRAIN·기본 5, PAUSE 60으로 정함** (1절 대기 시간 표)
  - 완료 대기가 끝나면 "결과 확인 중"으로 두고, 늦게 온 `DONE`·`ERR`는 반영한다. 기존 번호로 결과를 조회하는 것은 7-5
- 확인
  - 기존 테스트를 새 규칙에 맞게 고친다
  - 새 테스트: 명령 번호 형식, 두 단계 시간 초과, 대기 중 일시정지 허용, 비우는 중 운전 → `DRAIN_DONE` 없음, 비상정지 해제 흐름
  - 가짜 라인으로 화면 확인

### 7-2. MQTT 기반 (공통 타입 없이 가능)

- 패키지
  - `MQTTnet` 5.2.0.1603: Core
  - `MQTTnet.Server` 5.2.0.1603: 테스트 전용, 테스트 안에서 브로커를 띄움. nuget.org에서 net8.0 대상을 확인함(11-16)
- `MqttLineSource`
  - 접속: 클라이언트 ID는 `wpf-hmi-{실행 4자}`
  - 재연결: 끊기면 1 → 2 → 4 … 최대 `Line:ReconnectMaxSec`(임시 10초)
  - 다시 붙으면 모두 다시 구독한다 → 유지 메시지로 화면이 다시 채워진다
  - 구독 토픽: `line/state`, `line/equip/+`, `line/alarm`, `line/event`, `line/discs`, `line/counters`, `line/pallets`, `line/link`, `line/cmd/ack`
  - `line/cmd`는 QoS 1, Retain 끔
- 연결 표시
  - MQTT ●○: 브로커 연결 상태
  - 끊기면 화면 값에 "오래됨" 표시. `LineStore`의 `LastMessageAt`을 쓴다
  - 끊겨 있는 동안 운전 버튼은 잠근다 (보내도 R1에 닿지 않음)
  - 라인 컨트롤러 ●○?: `line/link`(공통 타입 `LineLinkStatus`)의 owner `R1` 줄 `connected` (11-18 완료)
    - ● 연결 / ○ 끊김(R1 비정상 종료 시 LWT) / ? 아직 못 받음 또는 WPF의 MQTT가 끊김 (R1은 살아 있을 수 있음)
    - 새 목록에서 빠진 장비(LWT로 R1 줄만 옴)는 ⑥ 설비 연결 표에서 "끊김"이 아니라 "알 수 없음"
    - 판정은 `LineStore` 한 곳 (`LineControllerOwner = "R1"`, TODO(R1 확인))
- 설정·실행
  - `appsettings.json`: `Line:BrokerHost`에 `192.168.0.153`(팀 공용 브로커)
  - 이 PC에서만 다르게 쓸 값은 `appsettings.Local.json`
  - `run_hmi.bat`(ASCII): 빌드 후 `--Line:Mode=mqtt`로 실행
  - 시작할 때 뜨던 "MQTT 연결은 아직 만들지 않았습니다" 안내 창은 지운다
- 로그
  - 접속, 끊김, 재연결 시도, 보낸 명령, 받은 응답
  - 받은 JSON 원문은 `Debug` 수준에서만 (평소에는 남기지 않음)
- 확인 (테스트 안 브로커)
  - 접속 → 유지 메시지로 위쪽 띠가 채워짐
  - 브로커를 껐다 켜면 ○ → ● 로 바뀌고 다시 구독됨
  - 명령 JSON 형식과 QoS
  - 깨진 JSON이 와도 화면이 멈추지 않음

> **진행 (11-17)**: 7-1 완료. 7-2와 7-3은 공통 타입이 이미 main에 있어 한 번에 끝냄 (진행 기록: `WPF_계획_v0.1.md` 10절). R1 실제 프로그램 + 이 PC 브로커로 시험 1·2와 재연결 확인함. 7-4 완료(시험 3 확인, 순서표 `W7_첫시험_순서.md`).
>
> **첫 시험 (11-17, 팀 브로커 192.168.0.153, R1 우지훈)**: 3가지 모두 통과.
> ① 정상 시작 → 운전 중·완료 ② 같은 번호 다시 보내기(Ctrl+Shift+D) → R1에서 한 번만 실행 ③ 준비 부족 → 거부 사유 표시.
> 응답 시간은 ACK·DONE 모두 1초 미만(R1 확인). 비우는 중 PAUSE는 이번에 확인 못 함, 생존 신호(LWT)는 R1이 추후 GitHub에 올림(→ 11-17 `line/link`+LWT로 올라옴, 11-18 WPF 반영). 다음은 대기 시간 값 → 7-5.

### 7-3. 공통 타입 연결 (R1이 `contracts/dotnet`을 push한 뒤)

- 참조: Core에 `<ProjectReference Include="..\..\..\contracts\dotnet\LineContracts.csproj" />`
- 변환 규칙
  - `line/cmd`·`line/cmd/ack`·`line/state`는 `Moble.LineContracts` 타입으로 직렬화·역직렬화한다
  - JSON 옵션은 `LineMessageJson.Options`를 쓴다
  - 토픽 이름은 `LineTopics`에서 가져온다
- 이름이 같은 타입(`LineCommand`·`CommandAck`·`LineStateInfo`)은 `LineMapper` 안에서 별칭으로 구분한다. 화면 코드는 바꾸지 않는다.
- 열거형 대응: `RUNNING ↔ RunState.Running`, `ESTOP ↔ RunState.EStop`, `ACK/DONE/ERR ↔ AckStatus`. 모르는 값이 오면 로그를 남기고 무시한다.
- 확인: R1 연동규격의 JSON 예시 3개(RUN 요청, ACK·DONE, RUNNING 상태)를 그대로 테스트 데이터로 쓴다.

### 7-4. 첫 시험 준비

- 시험 3번(같은 번호 다시 보내기)용 개발 기능
  - `Dev:AllowResend=true`로 켰을 때만 동작한다
  - **Ctrl+Shift+D** = 마지막 명령을 같은 `cmdId`·같은 본문으로 다시 보내기
  - 평소에는 꺼져 있다
- 시험 순서표 `docs/W7_첫시험_순서.md`를 만든다. R1 회신의 3가지와 각각 화면에 무엇이 보여야 하는지를 적는다.
  1. 정상: `R1_SIM_R2_READY=true` → [운전] → "접수" → "완료", 위쪽 띠 "운전 중"
  2. 준비 부족: `false`로 R1 재실행 → [운전] → "거부: (R1 사유)", 위쪽 띠 "정지 가능" 유지
  3. 중복: 1번 직후 Ctrl+Shift+D → 같은 번호로 `DONE`이 다시 옴, R1 콘솔의 `MAIN_RUN`은 1번
- 시험 전 이 PC 확인
  - 같은 네트워크에 있는지
  - `192.168.0.153:1883` 연결 확인 (`Test-NetConnection` 명령 하나)
  - 방화벽

### 7-5. 놓친 결과 조회 (R1 제안 ①, 첫 시험 뒤)

> 11-17 수정: 재연결 때뿐 아니라 **완료 대기 시간이 지나면 연결 중이어도 한 번 조회** (R1 대기 시간 회신: "시간이 지나면 결과 미확인을 표시하고 같은 cmdId의 결과를 조회").

**R1 쪽 동작** (`line_controller` 코드 확인): `line/cmd/result/get {cmdId}` → `line/cmd/result {cmdId, found, status, reason}`. 처리 중이면 `found:true, ACK`. 기록은 메모리에만 있어 **R1을 다시 켜면 `found:false`**.

**언제 조회하나 — 한 명령에 최대 두 번, 명령은 절대 다시 보내지 않음**

| 계기 | 조건 | 횟수 |
|---|---|---|
| ① 시간 초과 | 완료 대기 시간(1절 표)이 지났는데 DONE·ERR가 없음 (ACK가 없던 "응답 없음"도 포함) | 1번 |
| ② 재연결 | 끊겼다가 다시 붙음 (처음 연결은 아님). 아직 DONE·ERR를 못 받은 명령 | 1번 |

- ① 때 연결이 끊겨 있으면 조회를 보내지 않고 바로 "결과 미확인 · 연결 끊김"으로 둔다 (① 횟수는 쓴 것으로 침). 다시 붙으면 ②가 한 번 묻는다.
- 조회 대상은 최근 20개까지만 기억한다.

**화면 (결과 줄)**

```
보냄 ─(3 s ACK 없음)→ 응답 없음 ─┐
  └─ ACK → 받음 ─────────────────┤ 완료 대기 시간 지남
                                 ▼
                         결과 확인 중 (조회 보냄)
          ┌──────────────┬───────┴────────────────┐
   found:true 결과    found:false          답 없음 (3 s = AckTimeoutSec)
   받음·완료·거부        └──────────┬────────────┘
                              결과 미확인 (노랑) + 이유 + 지금 라인 상태
```

- 답이 오면 그 결과로 반영: `DONE` → 완료, `ERR` → 거부(사유), `ACK` → "받음 · 라인 컨트롤러가 아직 처리 중"(노랑)
- **결과 미확인** 이유와 함께 지금 `line/state`를 붙인다
  - 예: "운전 · 결과 미확인: 라인 컨트롤러에 기록 없음(재시작됐을 수 있음) · 지금 라인: 정지 가능"
  - 예: "운전 · 결과 미확인: 조회 응답 없음 · 지금 라인: 운전 중"
- 결과 미확인 뒤에도 늦게 온 `line/cmd/ack`·조회 답은 반영한다 (지금 7-1 규칙과 같음)
- 버튼 잠금은 지금과 같다: "결과 확인 중"부터 더 기다리지 않는 상태로 보고 RUN·DRAIN을 연다

**바꿀 것**
1. `CommandService`
   - "응답 없음" 명령도 완료 대기 시간까지 목록에 남긴다 (지금은 지움)
   - 명령별 조회 횟수(① 썼나, ② 썼나), 조회 답 대기
   - 연결 상태를 보고 ②를 실행 (`LineStore.Connection`: 끊김 → 연결됨)
   - 결과 미확인 문구에 `LineStore`의 지금 운전 상태(`DisplayText.RunText`)를 붙인다
2. `ILineSource.RequestResultAsync(cmdId)` 추가
   - MQTT: `C.CommandResultRequest`를 `line/cmd/result/get`에 QoS 1·Retain 끔
   - 가짜 라인: 자기 처리 기록으로 답함 (`FakeLine`에 cmdId별 마지막 응답 보관)
3. 받기: 구독에 `line/cmd/result` 추가 → `LineMapper`가 `ResultMessage(CommandResult)`로 → `LineStore.ResultReceived`
   - 내 목록에 없는 cmdId는 무시 (다른 WPF가 물은 답일 수 있음)
4. 테스트
   - Mapper: found true/false, status 없음
   - CommandService: 시간 초과 조회 1번, 재연결 조회 1번, 세 번째는 안 물음, 처음 연결은 안 물음, DONE·ERR·ACK 반영, found:false·답 없음 → 결과 미확인 + 라인 상태, 끊긴 채 시간 초과, 모르는 번호 무시, **명령을 다시 보내지 않음**
   - 테스트 안 브로커 + 가짜 R1: ack를 일부러 안 보냄 → 시간 초과 조회 → 완료
5. R1과 실제 확인 (다음 시험)
   - A: R1 재시작 뒤 그 전 명령 → "결과 미확인 · 기록 없음"
   - B: [운전] 직후 WPF 쪽 연결 끊었다 붙이기 → 재연결 조회로 "완료"

- R1이 "통합 단계 범위"라고 했으나 첫 시험이 끝났으므로 지금 한다.

> **진행 (11-17)**: 7-5 구현 완료 — 위 계획대로. 테스트 180개 통과 (진행 기록: `WPF_계획_v0.1.md` 10절). R1 실제 프로그램으로 A·B 확인은 다음 시험.

### 7-6. 문서

- `CLAUDE.md` 2·3·7절: MQTTnet, `run_hmi.bat`, 설정 키
- 계획서 10절 진행 기록
- 인계 문서
- `WPF_데이터목록_v0.2.md` → **v0.3**: 합의된 것 반영, 남은 질문만 남김

## 4. 이번 W-7에서 하지 않는 것

- `line/equip`의 `ready`·`reason`(시작 불가 사유를 미리 보기): R1이 필드를 추가한 뒤
- 팔레트 "예약" 칸·각도 경고: R1·R4 통합 단계
- 기동 중 일시정지의 허용 시점: R1 후속
- MES REST·카메라: W-8 (R6·R3·R4·R5)
- SPC 처리·OEE 기준·MES 조회 키: R6와 맞춤
- `line/equip.state`의 `WARN`은 화면이 이미 노랑으로 그린다 (추가 작업 없음)

## 5. 위험과 대처

| 위험 | 대처 |
|---|---|
| 공통 타입 push가 늦음 | 7-1·7-2를 먼저 끝내 둔다. 7-3은 바꿀 곳이 `LineMapper` 하나라 짧다 |
| 시험 날 브로커에 못 붙음 (네트워크·방화벽) | 7-4 사전 확인. 테스트 안 브로커로 WPF 쪽 동작은 미리 검증해 둔다 |
| R1이 아직 안 보내는 토픽 | 그 칸은 "-"로 둔다(지금 빈 상태 표시와 같음). 오류로 다루지 않는다 |
| MQTTnet 5 API를 잘못 앎 | 구현 때 패키지에 들어 있는 API를 직접 확인하고 테스트 안 브로커로 검증한다 |

## 6. R1에게 물어볼 것

1. ~~`contracts/dotnet` push 시점~~ → **해결** (PR #4, 11-17 병합)
2. ~~명령 번호의 실행 식별자 형식~~ → **해결** (WPF가 정한 문자열 그대로 사용 가능)
3. **비상정지 해제·점검 중 이벤트의 `type` 이름** — R1 구현 때 안내
4. ~~라인 컨트롤러가 살아 있는지 알 방법~~ → **해결**: `line/link` 유지 메시지 + LWT, owner `R1` 줄의 `connected` (결정사항 11-17, WPF 11-18 반영)
   - 남은 확인 ①: "owner R1 줄 = 라인 컨트롤러" 규칙이 고정인지, `line/link`를 늘 전체 목록으로 보내는지 (일부만 보내면 나머지가 "알 수 없음"으로 보임)
   - 남은 확인 ②: **`line/link`를 주기적으로 다시 발행하는지** — R1이 멈췄지만 TCP 연결은 살아 있으면 LWT가 안 나가 ●로 남을 수 있음. 주기 발행이면 `lastSeen`으로 오래됨을 판단할 수 있음 → R1 답을 받은 뒤 구현 (지금은 안 함, 코드에 `TODO(R1: line/link 주기 재발행 여부 확인)`)
5. ~~대기 시간 명령별~~ → PAUSE 60초 초기값 동의. 나머지는 실제 응답 시간으로
6. (통합 단계) 알람 뒤 복귀 경로, `PAUSED`에서 비우기, 이벤트에 검사 결과(`inspection`) 싣기

## 7. 예상 순서

| 단계 | 필요한 것 | 비고 |
|---|---|---|
| 7-1 | 없음 | 바로 시작 가능 |
| 7-2 | 없음 | 바로 시작 가능 |
| 7-3 | R1 `contracts/dotnet` push | |
| 7-4 | 7-3 끝 + R1과 시험 일정 | **완료** · 첫 시험 11-17 팀 브로커에서 3가지 통과 |
| 7-5 | 첫 시험 통과 | **완료** (11-17) · R1 실물 확인은 다음 시험 |
| 생존 표시 | R1 `line/link`·`LineLinkStatus` | **완료** (11-18) |
| 7-6 | 각 단계 끝마다 조금씩 | CLAUDE·계획서·README 정리 11-18, 데이터목록 v0.3은 남음 |
