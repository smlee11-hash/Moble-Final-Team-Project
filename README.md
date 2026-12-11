# Moble-Final-Team-Project

> 상태: 기준 · 담당: R7 이성민 · 최종 수정: 2026-11-17

모블 교육센터 2팀의 최종 프로젝트 저장소입니다. 공식 주제는 **실시간 영상을 분석한 제품 자동 정렬 및 분류 시스템**이며, 인쇄 패턴을 붙인 웨이퍼 모형의 다이별 검사·마킹·분류·적재·반출을 구현합니다.

- 기간: 2026-11-12 ~ 2026-12-17
- 인원: 7명, 팀장 이성민
- 저장소: [smlee11-hash/Moble-Final-Team-Project](https://github.com/smlee11-hash/Moble-Final-Team-Project)
- 현재 준비 단계: WPF·검사·로봇·라인 컨트롤러·MES·AGV 소스가 있습니다. 모의 시험과 일부 단독 시험을 진행했으며 실제 전체 라인 통합 검증은 남아 있습니다. 현재 실행 방법과 구현 범위는 각 프로그램 README를 확인합니다.

> **처음이면:** [결정사항](docs/결정사항.md) → [프로젝트 배경](docs/프로젝트_배경.md) → [시스템 구조·역할 분담 v0.3](docs/시스템구조_역할분담_v0.3.md)
>
> **문서 규칙**
> 1. 한 곳에만: 팀 공용 기준은 `docs/`, 프로그램 전용은 각 폴더 `docs/`. 같은 문서를 복사하지 않고 링크한다.
> 2. 머리 세 줄: 문서 제목 아래에 `상태: 기준|참고|보관 · 담당 · 최종 수정`을 적는다.
> 3. 결정은 [결정사항.md](docs/결정사항.md) 한 파일에 한 줄씩 쌓는다.
> 4. 프로그램 README에는 현재 상태만 적고 날짜별 기록은 같은 프로그램의 `docs/진행기록.md`에 최신 날짜부터 쌓는다.

## 공정 흐름

매거진에서 한 장씩 공급한 원판을 주 벨트가 움직이는 동안 CAM1으로 검사합니다. 게이트를 거쳐 받침에 도착하면 CAM3으로 현재 위치·각도를 확인하고 로봇이 분기합니다.

| 판정 | 이후 동작 |
|---|---|
| OK | 로봇이 방향을 맞춰 A/B 팔레트의 빈칸에 적재하고 CAM3으로 확인합니다. 만재 팔레트는 AGV가 반출하고 빈 팔레트를 보충합니다. |
| NG | 로봇이 정지한 보조 벨트에 놓습니다. 로봇 이탈 후 벨트를 움직이고, CAM2로 정지 위치·자세를 확인한 뒤 플로터가 불량 다이마다 점을 찍고 수거합니다. |
| UNKNOWN | NG 경로로 보내고 마킹 없이 수거·기록합니다. |

검사는 원판 전체의 OK/NG 경로와 다이별 불량 위치를 함께 결정합니다. 규칙 기반 판정이 실제 동작을 결정하고, YOLO는 같은 사진으로 비교 실험합니다. 검사한 원판 내부 좌표와 마킹 시점의 현재 자세는 구분합니다.

## 담당과 폴더

**GitHub 관리·검토·병합은 R7 이성민, 공통 메시지 규격은 R1 우지훈이 맡습니다.** 운영 기준은 [결정사항](docs/결정사항.md)을 확인합니다.

| 역할 | 담당 | 작업 폴더와 범위 |
|---|---|---|
| R1 | 우지훈 | [line_controller/](line_controller/README.md), [contracts/](contracts/README.md): C# 라인 제어, 공통 통신 규격, 통합 |
| R2 | 김승환 | [firmware/arduino/](firmware/arduino/README.md): 공급·벨트·게이트·IR, 기구·배선·아두이노 |
| R3 | 양승희 | [inspection/](inspection/README.md): CAM1 검사, 원판 번호, YOLO 비교 실험 |
| R4 | 김상원 | [robot_teach/](robot_teach/README.md): myCobot, 티칭, CAM3, 팔레트 확인 |
| R5 | 조영준 | [marking/](marking/README.md): CAM2, XY 플로터, 좌표 보정·마킹 확인 |
| R6 | 조민경 | [mes/](mes/README.md), [agv/](agv/README.md): C# ASP.NET Core MES·DB·관리 웹·브로커·AGV |
| R7 | 이성민 | [wpf_hmi/](wpf_hmi/README.md): WPF 운전 화면, 팀 GitHub 관리·검토·병합 |

전체 동작 허가는 R1 라인 컨트롤러 한 곳에서 내립니다. WPF는 장비를 직접 움직이지 않고 컨트롤러에 명령을 요청합니다. 각 담당은 자기 장비의 통신 응답과 단독 동작 확인까지 맡습니다.

## 먼저 읽을 문서

- [결정사항](docs/결정사항.md)
- [프로젝트 배경](docs/프로젝트_배경.md)
- [시스템 구조·역할 분담 v0.3](docs/시스템구조_역할분담_v0.3.md)
- [7단계 신호표 v0.3](docs/7단계_신호표_v0.3.md)
- [7단계 상태기계 v0.1](docs/7단계_상태기계_v0.1.md)
- [WPF 데이터 목록 v0.2](wpf_hmi/docs/WPF_데이터목록_v0.2.md)

`docs/`의 문서는 기존 WPF 자료에서 가져온 설명입니다. 신호표·상태기계에는 제안·잠정·실물 확인 전 항목이 남아 있습니다. 구현된 메시지 이름·내용은 [contracts/](contracts/README.md)와 담당 간 협의가 기준이며, WPF 데이터 목록에는 초안·후속 항목이 남아 있습니다.

## 실행과 현재 준비 상태

| 프로그램 | 현재 저장소 상태 |
|---|---|
| WPF | 가짜 라인과 MQTT 연결 실행, 명령 응답·결과 조회를 지원합니다. MES REST·영상·상단 R1 생존 표시의 후속 연결이 남아 있습니다. [실행·현재 상태](wpf_hmi/README.md) |
| 검사 | CAM1 검사·카메라 시험·합성 영상 실행 코드가 있습니다. 실물 설정과 R1 메시지 연결은 담당 확인이 필요합니다. [실행·현재 상태](inspection/README.md) |
| 로봇·CAM3 | 티칭·단독 시험·PC 통신 시뮬레이터가 있습니다. 최종 설비 좌표와 실제 R1·CAM3·컨베이어 통합 검증은 후속입니다. [실행·현재 상태](robot_teach/README.md) |
| 라인 컨트롤러·공통 규격 | C# 제어 프로그램, USB 시험 경로, MQTT 공용 타입·예제가 있습니다. R4 상태 판단 및 MES 전용 명령 수신 등 후속 구현이 남아 있습니다. [라인 컨트롤러](line_controller/README.md), [공통 규격](contracts/README.md) |
| MES | C# ASP.NET Core(.NET 10) 서버·관리 웹·DB·가짜 라인·시험 코드가 있습니다. 실제 라인·AGV 전체 연동은 후속입니다. [실행·현재 상태](mes/README.md) |
| AGV | 탱크식 H자 경로 주행 본체([AGV v4](agv/v4/README.md))와 MQTT 수신부(`agv/v4/agv_v4_mqtt.py`)가 있습니다. A·B 교체의 단독 실물 주행은 [AGV 기록](agv/README.md)에 확인으로 남아 있고, MQTT 가상 하드웨어 시험은 통과했습니다. 실제 Pi–라인 MQTT 연동과 라인 명령으로 A·B 교체를 끝까지 수행하는 통합 시험은 남아 있습니다. [실행·현재 상태](agv/README.md) |
| 펌웨어·마킹 | 담당 범위를 적은 README가 있고, 이 저장소에 실행 구현 코드는 아직 합류하지 않았습니다. [아두이노](firmware/arduino/README.md), [마킹](marking/README.md) |

**전체 라인의 실행 순서는 미정이며 R1·R6 확인이 필요합니다.** 실제 MQTT 토픽·메시지 형식은 R1, MES 주소·조회 규격은 R6, 영상 전달 방식은 R3·R4·R5와 맞춥니다. 실제 장비 주소·포트·보정값은 각 담당이 확인합니다.

## GitHub 작업 방식

`main`은 팀이 함께 쓰는 기준 코드이고, 각자 아래 개인 브랜치에서 작업합니다. 개인 브랜치 7개를 계속 유지합니다. 팀장은 [GitHub 초기 설정 안내](docs/GitHub_초기설정_팀장용.md)를 참고합니다.

| 담당 | 개인 브랜치 |
|---|---|
| R1 우지훈 | `R1-woojihun` |
| R2 김승환 | `R2-kimseunghwan` |
| R3 양승희 | `R3-yangseunghee` |
| R4 김상원 | `R4-kimsangwon` |
| R5 조영준 | `R5-choyoungjun` |
| R6 조민경 | `R6-chominkyung` |
| R7 이성민 | `R7-leesungmin` |

1. GitHub Desktop에서 자기 브랜치를 고르고, 작업 시작 전 **최신 main을 자기 브랜치에 병합**합니다(Fetch → Branch > Update from main → Push). 열린 PR이 있어도 같습니다. 충돌이 나면 멈추고 R7에게 알립니다.
2. 담당 부분을 수정하고 확인한 뒤 Commit·Push합니다.
3. 팀원이 자기 브랜치 → `main` PR(변경 검토 요청)을 직접 만듭니다. 제목은 **`R? 이름: 한 일`**로 쓰고 [PR 양식](.github/pull_request_template.md)을 채웁니다. **한 사람당 PR 하나만** 열어 두며, 추가 수정은 같은 브랜치에 다시 Commit·Push하면 기존 PR에 붙습니다. PR 주소·확인 결과·남은 문제를 이성민에게 알립니다.
4. **팀원은 Merge 버튼을 누르지 않습니다.** 검토·병합은 R7 이성민만 **매일 오후 5시(한국 시각)**에 합니다. 팀원은 자기 브랜치를 유지한 채 작업 전 `Update from main`으로 최신 main을 받습니다. rebase·강제 푸시·남의 브랜치 커밋·main 직접 Push는 하지 않습니다.

PR을 올리거나 main에 병합하면 GitHub Actions가 바뀐 프로그램의 빌드·테스트를 자동으로 돌려 PR 화면에 통과/실패를 표시합니다(문서만 바뀌면 생략, [워크플로](.github/workflows/)). 빨간 X면 고쳐서 같은 브랜치에 Commit·Push합니다. 모르면 화면을 캡처해 단톡에 올립니다. 초록 체크가 떠도 팀원이 Merge하지 않습니다.

개인 브랜치는 병합 후에도 계속 사용합니다. 병합 방식은 일반 **Merge pull request**로 통일하고 Squash·Rebase merge와 병합 후 개인 브랜치 삭제는 사용하지 않습니다. `main`에서 직접 작업하거나 다른 담당 폴더·공통 규격을 임의로 바꾸지 않습니다.

팀원은 [GitHub Desktop 사용법](docs/Git_사용법_팀원용.md)에 따라 초대 수락·Clone·개인 브랜치 선택·작업 공유·main 동기화를 진행합니다.

- GitHub 공식: [Desktop으로 저장소 복제하기](https://docs.github.com/en/desktop/adding-and-cloning-repositories/cloning-and-forking-repositories-from-github-desktop)
- GitHub 공식: [Desktop에서 브랜치 동기화하기](https://docs.github.com/en/desktop/working-with-your-remote-repository-on-github-or-github-enterprise/syncing-your-branch-in-github-desktop?platform=windows)

## 공유할 파일과 로컬 파일

소스, 설치 목록, 설정 예시, 필요한 작은 기준 이미지·시험 자료·공유 자세 파일은 함께 관리합니다. 가상환경·빌드 결과·로그·자동 캡처·로컬 설정은 `.gitignore`로 제외합니다.

큰 학습 자료·모델·원본 영상은 저장소 루트의 `local_data/`에 보관하면 Git에서 제외됩니다. 이 폴더는 각 PC에서 필요할 때 만들며, 자료 공유 위치는 담당과 정합니다. `.gitignore`는 파일 크기로 거르지 않으므로 커밋 전에 큰 파일이 섞이지 않았는지 따로 확인합니다.

JSON·YAML·이미지·STL은 형식 전체를 제외하지 않습니다. `config/*.example.yaml`과 `appsettings.Local.example.json` 같은 예시는 공유하고, 실제 PC별 설정과 비밀번호·토큰은 올리지 않습니다.

정적·실행 검증 결과는 [코드 이관 확인](docs/_보관/코드이관_검증_20261112.md)을 참고합니다.

WPF 빌드·134개 테스트와 업로드 대상 파일 점검은 [5단계 확인 결과](docs/_보관/5단계_저장소점검_20261112.md)를 참고합니다.
