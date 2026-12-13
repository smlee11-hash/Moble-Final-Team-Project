# WPF 운전 화면

> 상태: 기준 · 담당: R7 이성민 · 최종 수정: 2026-12-11

날짜별 기록: [docs/진행기록.md](docs/진행기록.md)

## 무엇을 하나

작업자용 운전 화면(HMI)입니다. 운전·일시정지·비우기, 검사 결과·원판 이력, 알람, 수동 점검, 통계, 레시피·설비 연결을 6개 화면으로 보여 줍니다.
WPF는 장비를 직접 움직이지 않습니다. 명령은 MQTT로 R1 라인 컨트롤러에 요청하고, 상태·이벤트는 MQTT로 받습니다.

- 담당: R7 이성민
- 주고받는 메시지: R1 [contracts](../contracts/README.md)와 [MQTT 예제](../contracts/messages/r1-r7-mqtt-examples.json)가 기준입니다. 공통 타입이 아직 없는 항목(원판 위치·카운터·팔레트)만 [데이터 목록 v0.2](docs/WPF_데이터목록_v0.2.md) 이름을 씁니다.

## 실행 방법

Windows에서 .NET SDK와 .NET 8 Desktop Runtime이 필요합니다. 저장소 루트 기준입니다.

```powershell
.\wpf_hmi\run_hmi_fake.bat                                  # 가짜 라인 (장비 없이 화면 확인)
.\wpf_hmi\run_hmi.bat                                       # MQTT로 R1에 연결 (팀 브로커)
.\wpf_hmi\run_hmi.bat --Line:BrokerHost=127.0.0.1           # 이 PC의 시험 브로커
.\wpf_hmi\run_hmi_fake.bat --Mes:Mode=http                  # 지난 기록(②③⑤)을 R6 MES에서 (기본 http://127.0.0.1:5000)
dotnet test .\wpf_hmi\WpfHmi.sln                            # 테스트
```

PC별 설정은 `src/WpfHmi.App/appsettings.Local.example.json`을 참고해 `appsettings.Local.json`에 작성합니다(Git 제외).

### 현장 실행 방법 (실물 시험)

- `.\wpf_hmi\run_hmi_field.bat`으로 실행하면 `appsettings.Field.json`(= `--environment=Field`)을 덮어 씁니다. `run_hmi.bat`·`run_hmi_fake.bat`에는 쓰이지 않습니다.
- 현장 브로커·MES 주소는 `src/WpfHmi.App/appsettings.Local.json`의 `Line:BrokerHost`·`Line:BrokerPort`·`Mes:BaseUrl`에 넣거나, `run_hmi_field.bat --Line:BrokerHost=주소 --Line:BrokerPort=1883 --Mes:BaseUrl=http://주소:5000`처럼 넘깁니다. 자리표시("미정 / 담당 R6 확인")가 남아 있으면 무엇을 채울지 알리고 시작하지 않습니다.
- `Line:StartLotEnabled=true`: MQTT에서도 [착수](START_LOT)를 켭니다. `Line:R1StateV2=true`: R1 신규 상태(운전 보류·재시작 복구·MES 저장 등)를 표시하고, [착수]를 R1 `line/state`의 `startLotAllowed`로 판단합니다.

## 지금 되는 것

- 화면 6개(운전·웨이퍼 맵/이력·알람·수동 점검·통계/OEE·레시피/설비 연결)와 가짜 라인 시뮬레이션
- MQTT 연결: 끊기면 자동 재연결, "연결 끊김 · 화면 값 오래됨" 표시와 운전 버튼 잠금
- 명령: 번호를 붙여 보내고 받음 → 완료 / 거부(사유) 표시. 대기 시간 ACK 3 s, 완료 RUN·DRAIN·기본 5 s, PAUSE 60 s ([결정사항](../docs/결정사항.md))
- 놓친 결과 조회: 완료 대기 시간이 지나거나 다시 연결되면 같은 번호로 결과만 조회, 확인이 안 되면 "결과 미확인" + 지금 라인 상태. 명령은 다시 보내지 않음
- 위쪽 띠 라인 컨트롤러 ●/○/?: R1 `line/link` 기준. R1 비정상 종료(LWT) 때 다른 장비는 "알 수 없음"
- R1 실제 프로그램과 첫 시험 3가지 통과 (11-17, 팀 브로커): 정상 시작 · 같은 번호 다시 보내기 · 준비 부족 거부
- R6 MES REST로 ② 원판 목록·상세(한 문장 답·재투입 통과·이력)와 ③ 알람 이력 조회 (`Mes:Mode=http`, W-8 8-1). MES가 꺼지면 위쪽 "MES ○"와 "오래됨" 띠, 화면은 마지막 값 유지
- ④ 수동 점검 카드 5개: 공급·주 벨트, 고정부·보조 벨트, 로봇, XY 플로터, 카메라 (12-12 시연용 정리로 CAM1 한 장 시험 버튼·AGV 카드는 뺌. AGV는 운전 탭·공정 칸에서 표시)
- ④ 로봇 [자세 이동]: R4가 허용하는 자세 ID 11개(CENTER, PICK_ABOVE, NG_ABOVE, A1~A4_ABOVE, B1~B4_ABOVE)를 한글 이름으로 보이고 ID로 보냅니다(`Line:RobotPoses`). `appsettings.Local.json`에 예전 `RobotPoses`가 있으면 기본 목록을 덮어쓰니 그 줄을 지우세요.
- ④ 수동 주 벨트 속도: 10~60 mm/s 정수만 [적용] ([결정사항](../docs/결정사항.md) 11-25, `Line:MainBeltSpeedMin/Max`)
- ① 운전 탭의 투입·OK·NG·판정 불가는 R1과 MES의 로트 번호가 일치한 로트 누계. MES가 지연되면 같은 로트의 마지막 누계에 ‘오래됨’을 표시
- ① 팔레트 A/B는 이름·수량과 상태를 두 줄로 표시. 정상 이송과 R4 재연결 중에는 마지막 CAM3 실측을 ‘갱신 대기’로 표시하고, 도크 교체나 R1·MQTT 끊김 때는 미확인으로 표시
- 카메라 영상 (`R7-33`): 운전과 수동 점검에서 CAM1·CAM2·CAM3 중 한 영상의 MJPEG 스트림을 봅니다. 두 탭이 카메라 선택과 연결을 공유합니다. 다른 화면으로 이동하거나 창을 내리면 끊고, 3초 동안 새 장면이 없으면 “영상 끊김”을 표시한 뒤 5초 후 다시 연결합니다. 송출은 각 카메라 프로그램의 `--stream-port`로 켜고, 수신 주소는 `Camera:Cam1Url·Cam2Url·Cam3Url`에 설정합니다. 수동 점검에서는 영상을 누르면 크게 보기(창 대부분, 16:9)가 열리고 안에서도 카메라를 바꿀 수 있으며 [닫기]·Esc로 닫습니다. 같은 연결을 그대로 쓰므로 새 접속을 열지 않습니다.
- R6 MES REST로 ⑥ 레시피 보기 (W-8 8-3, 보기 전용): `/api/recipes` 목록·값(벨트 속도·이상 사이클·최소 불량 면적·open_px·마킹 방식·SPC n, 값별 담당)·칸에 없는 params·이전 버전 비교. "사용 중" = R1 `line/state` recipe·recipeVersion. 레시피 수정·새 버전은 MES 웹 「로트 · 레시피」 ([결정사항](../docs/결정사항.md) 11-18, 12-09 팀장 결정)
- R6 MES REST로 ⑤ 통계·OEE (W-8 8-2): 이번 로트 / 지난 로트, OEE 3요소·불량 종류·다이 위치별·구간 수율·설비 시간(로트 전체)·SPC, 지표(수율·UPH·택트·리드·정지·MTTR·MTBF·마킹 점 다이 안·노치 오차). 계산은 MES

- ② CAM1 판정 사진 (H-023): 고른 통과의 MES 상세 검사 이벤트에서 `inspectionId`를 읽어 R3가 저장한 `<inspectionId>.jpg`를 맵 오른쪽에 표시(각도·검사 ID 함께). 사진이 없거나 깨지면 “저장된 검사 사진 없음”과 검사 ID. 폴더는 `Camera:Cam1PhotoDir`, 비면 실행 폴더에서 위로 올라가며 `captures\cam1-inspections`를 찾음

## 아직 안 되는 것 · 남은 일

- 실물 시험에서 같은 로트의 재시작·새 회차 뒤 MES 누계와 CAM3 이송·복귀·교체 전후의 팔레트 표시 대조
- R1 실물로 놓친 결과 조회 확인 (R1 재시작 뒤 "결과 미확인", 연결 끊었다 붙이기 → "완료")
- RUN·PAUSE 대기 시간은 실물 R2 연결 뒤 다시 잼
- R1이 멈췄지만 연결은 살아 있을 때의 라인 컨트롤러 표시 — `line/link` 주기 재발행 여부 / 담당 R1 확인
- 데이터 목록 v0.3 정리
- ⑥ 레시피: 진짜 MES로 보기 실물 시험 (가짜 MES 시험만 함). 레시피 적용 확인 표시(장비별 실제 적용) `R7-34`
- 원판 보류 상태 표시 방법 / 담당 R1 확인 (보류·해제 버튼은 MES 웹 전용), 작업자 신호 `PALLET_RETURNED` 정리 / 담당 R1 확인 (빈 팔레트 반납은 MES 웹)
- CAM1 판정 사진: 실물 원판 두 번 투입으로 회차별 사진 확인 (R3와 같은 현장 PC 폴더) · H-023
- 엑셀·마킹 점(8-4) — [W-8 계획](docs/WPF_W8_계획.md). 팀 MES 주소는 미정 / 담당 R6 확인
- 카메라 영상: 실물·현장 네트워크 시험, 주소·포트는 미정 / 단톡 ([현장 절차](docs/카메라_영상_현장절차.md))

참고: [W-7 계획](docs/WPF_W7_계획.md), [WPF 세부 규칙](CLAUDE.md), [팀 담당·브랜치·병합 규칙](../README.md).
