# 2팀 GitHub Desktop 사용법 — 처음 쓰는 팀원용

> 상태: 기준 · 담당: R7 이성민 · 최종 수정: 2026-12-03

> 2026-11-17 운영 방식, 2026-12-03 main 받기 방식 변경 반영. Git 명령어 없이 GitHub Desktop으로 작업합니다.
> 팀 저장소: [Moble-Final-Team-Project](https://github.com/smlee11-hash/Moble-Final-Team-Project)
> PR 작성·내 브랜치에 최신 main 받기: **각 팀원** · 문의·검토·main 병합: **팀장 이성민**

**팀원은 자기 이름 브랜치에서 받기 → 코드 수정 → Commit → Push → PR 작성 → 검사 결과 확인 → 팀장에게 알리기까지 합니다.** PR은 내 변경을 main에 합쳐 달라는 요청이며, 만드는 것만으로 코드는 합쳐지지 않습니다. **병합(Merge)은 R7 이성민만 합니다.** 팀장은 변경을 확인해 main에 합치고 공지합니다. 팀원은 작업 시작 전 자기 브랜치에 최신 main을 병합해 받습니다(7절).

## 매일 지킬 것

- **작업 전 main 받기:** 작업 시작 전 자기 브랜치에 최신 main을 병합합니다. **Fetch origin → Branch > Update from main → Push origin** 순서입니다. 열린 PR이 있어도 같습니다. 충돌이 나면 멈추고 R7에게 알립니다.
- **매일 기록:** 내 프로그램 폴더 `docs/진행기록.md` 맨 위에 `## YYYY-MM-DD`로 적습니다. README에는 현재 하는 일·실행 방법·되는 것과 안 되는 것·담당만 둡니다.
- **공통 규격 변경:** `contracts/`를 바꾸면 단톡에 한 줄 공지하고, WPF·MES 등 영향받는 담당이 확인합니다. 해당 PR을 다른 PR보다 먼저 병합합니다.
- **PR은 한 사람당 하나:** 자기 브랜치 → main으로 직접 만듭니다. 제목은 `R? 이름: 한 일`로 쓰고 [PR 양식](../.github/pull_request_template.md)을 채웁니다. 이미 열린 내 PR이 있으면 새로 만들지 않고 같은 브랜치에 다시 Push합니다.
- **Merge 금지:** 팀원은 PR 화면의 Merge 버튼을 누르지 않습니다. 초록 체크가 떠도 병합은 팀장이 합니다.
- **병합 시간:** 매일 **오후 5시(한국 시각)**에 팀장이 모아서 처리합니다. 병합 공지를 받으면 다음 작업 전에 자기 브랜치에서 Update from main을 합니다.
- **자동 검사:** PR의 **병합 준비** 결과에서 변경 범위에 따라 실행한 검사를 확인합니다. 문서만 바뀌면 코드 시험은 생략되고 병합 준비 결과는 표시됩니다.
  실패한 검사나 등록되지 않은 경로가 나오면 내용을 확인합니다. 병합 직전에 결과에 기록된 `main`·PR 커밋과 현재 커밋을 대조합니다. `main`이 바뀌면 최신 병합 시험본으로 새 검사를 실행합니다. 공용 규격과 실물 시험은 담당자가 확인하고 팀장이 일반 Merge 합니다.

운영 결정은 [결정사항](결정사항.md)이 기준입니다. main이 바뀌어도 개인 브랜치는 자동으로 같아지지 않습니다. 각자 작업 전 Update from main으로 받습니다.

## AI로 작업할 때

Claude Code·Codex는 저장소 폴더에서 작업을 시작하면 맨 위 [AGENTS.md](../AGENTS.md)를 자동으로 읽어요. Claude Code는 루트 [CLAUDE.md](../CLAUDE.md)에서 같은 규칙을 불러옵니다. 시작할 때 본인의 **R번호·이름·담당 폴더**를 알려 주세요. 폴더 안에 별도 AGENTS.md·CLAUDE.md가 있으면 그 폴더 작업 때 함께 따릅니다.

**GPT 웹**은 `docs/Git_사용법_팀원용.md`·`docs/결정사항.md`·내 폴더 README를 첨부하고 시작하세요. 이 경우에도 본인의 R번호·이름·담당 폴더와 원하는 작업을 알려 주세요.

## 1. 내 PC와 GitHub는 서로 다른 두 곳입니다

**내 PC에는 실제로 수정하고 실행하는 프로젝트 폴더가 있고, GitHub에는 팀이 인터넷으로 공유하는 저장소가 있습니다.** GitHub Desktop은 두 곳 사이에서 변경 내용을 주고받게 해주는 프로그램입니다.

| 구분 | 어디에 있나? | 무엇을 하나? |
|---|---|---|
| 로컬 저장소 | 내 PC의 프로젝트 폴더와 그 변경 기록 | 코드를 수정·실행하고, 변경 내용을 기록합니다. |
| 원격 저장소 | 위 링크의 GitHub 팀 저장소 | 각 팀원이 올린 변경을 공유합니다. |
| GitHub Desktop | 내 PC에 설치한 프로그램 | 작업할 브랜치를 선택하고, 변경을 기록·받기·올리기 합니다. |

팀원은 처음에 **Clone**으로 GitHub 저장소를 내 PC에 내려받습니다. 이후 실제로 코드를 고칠 곳은 **그때 내려받은 폴더 하나**입니다. 다른 팀원 PC에 있는 파일이 저절로 바뀌거나, 내 수정이 저장만으로 GitHub에 올라가는 것은 아닙니다.

예를 들어 이성민 PC의 작업 폴더는 `C:\Moble_Lee\final_Project\team_repo`입니다. 다른 팀원은 자기 PC에서 Clone한 경로를 사용하면 됩니다. 모두 같은 경로일 필요는 없습니다. 이성민 PC의 `final_Project\wpf_hmi`와 `final_Project\dev`는 이관 전 사본이며, 팀 작업은 `team_repo` 안에서 합니다.

## 2. 폴더는 하나인데, 왜 main과 개인 브랜치를 고르나요?

**브랜치는 같은 프로젝트를 따로 수정할 수 있도록 Git이 관리하는 작업 버전입니다.** 내 PC에도 브랜치가 있고, GitHub에도 브랜치가 있습니다.

- `main`: 팀장이 검토해 합친 팀 공통 버전입니다.
- 내 이름 브랜치: 내 담당 코드를 수정하고 올리는 버전입니다. 예: 양승희는 `R3-yangseunghee`.

**Desktop의 Current branch는 내 PC에서 지금 어느 브랜치로 작업할지 선택하는 버튼입니다.** 우리 저장소에서는 로컬 브랜치와 GitHub의 같은 이름 브랜치가 연결돼 있습니다. 이미 연결된 브랜치 쌍 중 어느 쌍으로 작업할지 고른다고 이해하면 됩니다.

양승희가 사용하는 경우를 예로 들면 다음과 같습니다.

| Current branch에서 선택 | Pull: 어디서 어디로 받나? | Push: 어디서 어디로 올리나? |
|---|---|---|
| `main` | GitHub main → 내 PC main | 내 PC main → GitHub main |
| `R3-yangseunghee` | GitHub R3 → 내 PC R3 | 내 PC R3 → GitHub R3 |

**브랜치를 바꿔도 작업 폴더의 경로와 이름은 그대로입니다. 그 안의 파일들이 선택한 브랜치에 기록된 버전으로 바뀝니다.** 두 브랜치 내용이 같으면 탐색기에서는 차이가 없어 보입니다. 브랜치를 선택하는 것만으로 GitHub가 바뀌지는 않습니다.

예를 들어 main에는 버튼 글자가 `시작`, R3에는 `검사 시작`으로 수정해 Commit한 코드가 있다고 가정하면, main을 선택했을 때는 `시작`인 코드가, R3를 선택했을 때는 `검사 시작`인 코드가 같은 작업 폴더에 나타납니다. 별도의 main 폴더나 R3 폴더를 만드는 방식이 아닙니다.

위 예시는 Commit해 기록한 버전 기준입니다. **아직 Commit하지 않은 수정이 있는 상태에서 브랜치를 바꾸면 수정이 따라가거나 전환이 막힐 수 있으므로, 작업 중에는 브랜치를 바꾸지 않습니다.** 우리 팀원은 처음에 자기 브랜치를 선택한 뒤 그대로 사용합니다.

개인 브랜치에도 **팀 전체 프로그램 폴더가 모두 들어 있습니다.** 예를 들어 R3 브랜치에도 `inspection/`, `robot_teach/`, `wpf_hmi/`가 있습니다. 그중 내 담당 폴더를 주로 수정하는 방식입니다.

## 3. 화면과 버튼은 이렇게 읽으면 됩니다

| 화면·버튼 | 뜻 | 어디에 반영되나? |
|---|---|---|
| Current repository | 지금 관리하는 로컬 저장소 선택 | 어떤 프로젝트 폴더를 다루는지 정합니다. 폴더 위치는 Show in Explorer로 확인합니다. |
| Current branch | 지금 내 PC에서 작업할 브랜치 선택 | 같은 작업 폴더의 파일들이 선택한 브랜치 버전으로 바뀝니다. |
| Changes | 아직 Commit하지 않은 변경 목록 | 파일을 저장하면 수정 내용이 여기에 나타납니다. |
| Summary | 이번 변경의 짧은 설명 | Commit할 때 함께 기록됩니다. 예: `카메라 번호 설정 추가` |
| Commit to 내 브랜치 | 선택한 파일의 변경 내용을 현재 브랜치에 기록 | **내 PC에만 기록**됩니다. GitHub에는 아직 올라가지 않습니다. |
| Push origin | 아직 올리지 않은 Commit을 GitHub에 전송 | **GitHub의 같은 이름 브랜치**에 올라갑니다. `origin`은 연결된 GitHub 팀 저장소의 별칭입니다. |
| Fetch origin | GitHub에 새 변경이 있는지 확인 | GitHub 변경 정보를 확인합니다. 작업 폴더의 코드에 바로 합쳐지지는 않습니다. |
| Pull origin | GitHub의 같은 이름 브랜치에서 새 변경을 받아 합치기 | **내 PC의 현재 브랜치와 작업 파일**에 반영됩니다. |

**내 브랜치에서 Push했다고 main까지 바뀌지는 않습니다.** main 반영은 팀장의 별도 검토·병합 과정입니다. 내 브랜치에서 Pull해도 main을 직접 받는 것이 아니라 GitHub의 내 브랜치를 받습니다. main의 공통 변경은 **Branch > Update from main**으로 내 브랜치에 병합해 받습니다.

## 4. 처음 한 번만 준비하세요

1. [GitHub Desktop](https://desktop.github.com/)을 설치하고 **본인 GitHub 계정**으로 로그인합니다.
2. 이성민에게 받은 저장소 초대에서 **Accept invitation**을 누릅니다. 초대를 수락한 계정과 Desktop 로그인 계정이 같아야 합니다.
3. Desktop의 **File → Clone repository → URL**에서 아래 주소를 입력합니다.

   `https://github.com/smlee11-hash/Moble-Final-Team-Project`

4. **Local path**에 내 PC의 작업 폴더 위치를 정하고 **Clone**을 누릅니다. Desktop의 **Show in Explorer**를 눌러 파일 탐색기에서 실제 위치를 확인합니다. 이후 이 폴더 안의 코드를 수정합니다.
5. 위쪽 **Current branch**를 눌러 아래 표의 **내 이름 브랜치**를 선택합니다. 처음 표시되는 main에서 개발을 시작하지 않습니다.

| 담당 | 선택할 개인 브랜치 | 주로 수정할 폴더 |
|---|---|---|
| R1 우지훈 | `R1-woojihun` | `line_controller/`, `contracts/` |
| R2 김승환 | `R2-kimseunghwan` | `firmware/arduino/` |
| R3 양승희 | `R3-yangseunghee` | `inspection/` |
| R4 김상원 | `R4-kimsangwon` | `robot_teach/` |
| R5 조영준 | `R5-choyoungjun` | `marking/` |
| R6 조민경 | `R6-chominkyung` | `mes/`, `agv/` |
| R7 이성민 | `R7-leesungmin` | `wpf_hmi/` |

내 브랜치가 없으면 **Fetch origin** 후 목록을 다시 확인하고, 계속 없으면 팀장에게 알립니다. 새 개인 브랜치나 개인 Fork를 임의로 만들지 않습니다.

**준비 완료 확인:** Current repository가 팀 저장소이고, Current branch가 내 이름이며, 왼쪽 아래 버튼이 `Commit to 내 이름 브랜치`로 표시되어야 합니다. 변경한 파일이 없으면 가운데 **No local changes**가 표시됩니다.

프로그램 설치·실행 방법은 [전체 README](../README.md)의 담당 폴더 안내를 참고합니다. 가상환경·설치 패키지는 각 PC에서 따로 준비합니다.

## 5. 매일 할 일 — 자기 브랜치에서만 진행

### ① 작업 시작 전에 최신 내용 받기

1. **Current repository**가 팀 저장소인지, **Current branch**가 내 이름인지 확인합니다.
2. **Fetch origin**을 누릅니다.
3. **Pull origin**이 나타나면 눌러 GitHub의 내 브랜치에 올라온 변경을 받습니다. Pull이 나타나지 않고 계속 Fetch로 표시되면 새로 받을 내용이 없는 상태입니다.
4. 받아온 코드가 실행되는지 확인한 뒤 내 작업을 시작합니다.

받기 전에 이미 수정 중인 파일이나 아직 Push하지 않은 Commit이 있으면 임의로 지우지 않습니다. 현재 상태를 팀장에게 알려 작업을 보존한 채 받는 순서를 확인합니다. 충돌 안내가 뜨면 멈추고 화면을 보냅니다.

### ② 내 담당 코드 수정·확인

Clone한 작업 폴더 안의 담당 코드를 수정하고 저장합니다. 실행하거나 테스트해 변경한 기능을 확인합니다. 이때 GitHub의 코드는 아직 바뀌지 않습니다.

### ③ 내 PC에 기록하기 — Commit

1. Desktop의 **Changes**에서 바뀐 파일과 내용을 확인합니다. 내가 의도한 파일만 선택합니다.
2. 왼쪽 아래 **Summary**에 변경 이유를 짧게 씁니다. 예: `카메라 번호 설정 추가`.
3. 버튼 끝이 **내 이름 브랜치**인지 확인하고 **Commit … to 내 브랜치**를 누릅니다. `Commit to main`이면 누르지 말고 팀장에게 알립니다.

Commit하면 선택한 변경이 내 PC의 현재 브랜치에 기록됩니다. 선택하지 않은 변경은 Changes에 남습니다. **No local changes는 Commit 전 변경이 없다는 뜻이며, Push까지 끝났다는 뜻은 아닙니다.**

### ④ GitHub에 올리기 — Push

1. 위쪽 **Push origin**을 누릅니다. 예를 들어 R3에서 누르면 GitHub의 R3 브랜치에 올라갑니다.
2. 오류 없이 끝나고 위쪽 버튼이 **Fetch origin**으로 돌아왔는지 확인합니다.
3. 아래 순서로 **내 브랜치 → main PR**을 직접 만듭니다. 이미 열린 내 PR이 있으면 새로 만들지 않습니다. 같은 브랜치에 Push한 변경은 기존 PR에 자동으로 추가됩니다.

### ⑤ main에 합쳐 달라고 요청하기 — PR

전체 순서는 **Commit → Push origin → Create Pull Request → 브라우저에서 내용 작성 → Create pull request → 검사 결과 확인**입니다.

1. 먼저 GitHub의 **Pull requests** 목록에서 내 브랜치로 열린 PR이 있는지 확인합니다. **한 사람당 PR은 하나만** 열어 둡니다. 이미 있으면 그 PR을 사용합니다.
2. GitHub Desktop에서 **Create Pull Request**를 누릅니다. 버튼이 없으면 메뉴 **Branch → Create pull request**를 사용합니다. **Preview Pull Request**가 보이면 미리보기를 연 뒤 **Create Pull Request**를 누릅니다. 버튼 옆 화살표의 **Create Pull Request**로 바로 브라우저를 열 수도 있습니다.
3. 브라우저에서 **base: main ← compare: 내 이름 브랜치**인지 확인합니다. 예를 들어 양승희는 `base: main ← compare: R3-yangseunghee`입니다. 다른 사람 브랜치나 반대 방향이면 만들지 않습니다.
4. 제목은 **`R? 이름: 한 일`**로 씁니다. 예: `R6 조민경: AGV 회전 반경 실측`.
5. 본문에 들어온 [PR 양식](../.github/pull_request_template.md)의 **한 것 / 아직 안 된 것·남은 일 / 시험 / 확인**을 채웁니다. 해당하는 체크박스만 체크합니다. 내 폴더 밖 파일을 바꿨으면 이유도 적습니다. 양식은 main에 병합된 뒤 새 PR부터 자동으로 들어옵니다. 없으면 링크의 양식을 복사해 씁니다.
6. 브라우저의 **Create pull request**를 눌러 요청을 만듭니다. **팀원은 Merge 버튼을 누르지 않습니다.**
7. 자동 검사 대상인 변경은 몇 분 뒤 PR 화면에서 결과를 확인합니다. 아직 검사 중이면 기다립니다. **빨간 X면 수정 → 같은 브랜치에 Commit → Push**합니다. 기존 PR에 수정이 붙고 검사가 다시 실행됩니다. 모르면 실패 화면을 캡처해 단톡에 올립니다. **문서만 바꾼 PR은 코드 시험 없이 병합 준비 결과가 뜨는 것이 정상**입니다.
8. 팀장에게 **PR 주소·확인한 결과·남은 문제**를 알려줍니다. 병합은 팀장이 **매일 오후 5시(한국 시각)**에 모아서 합니다. 초록 체크만으로 자동 병합되는 것은 아닙니다.

예: “R3 PR 올렸습니다: (PR 주소). 가상 영상 시험과 자동 검사는 통과했고, 실제 카메라는 내일 확인 예정입니다.”

팀장이 수정 요청을 해도 **같은 개인 브랜치에서** 수정 → Commit → Push하고 다시 알립니다. 수정할 때마다 새 PR을 만들지 않습니다. 기존 PR이 병합된 뒤 다음 작업을 제출할 때 새 PR을 만듭니다.

## 6. 내가 올린 코드는 다른 팀원에게 어떻게 전달되나요?

양승희가 검사 코드를 바꿨다고 가정한 전체 과정입니다.

| 순서 | 누가? | 하는 일 | 결과 |
|---|---|---|---|
| 1 | 양승희 | 로컬 R3에서 코드 수정 → Commit → Push | GitHub R3에 수정 내용이 올라옵니다. main과 다른 팀원 PC는 아직 그대로입니다. |
| 2 | 양승희 | GitHub에서 **R3 → main PR** 생성·양식 작성·검사 결과 확인 | main에 합칠 변경을 확인하는 요청이 만들어집니다. 수정은 같은 R3 브랜치에 다시 Push합니다. PR 생성만으로 코드는 합쳐지지 않습니다. |
| 3 | 이성민 | 변경·구조·확인 결과를 검토하고 병합 | GitHub main이 갱신됩니다. 수정이 필요하면 담당자에게 요청합니다. |
| 4 | 이성민 | main 병합 공지 | 팀원에게 main이 바뀌었다고 알립니다. |
| 5 | 각 팀원 | 작업 시작 전 자기 브랜치에서 Fetch → Update from main → Push | 내 PC와 GitHub의 내 브랜치에 갱신된 공통 코드가 들어옵니다. 열린 PR에도 그대로 붙습니다. |

**팀원의 일:** 작업 전 내 브랜치에 최신 main 받기·개발·Commit·Push·PR 작성·검사 결과 확인·결과 알리기.

**팀장의 일:** PR 검토·매일 오후 5시 main 병합·병합 공지·충돌 도움.

Push하면 자동으로 main과 모든 개인 브랜치가 갱신되는 자동화는 없습니다. 각자 작업 전에 main을 받습니다.

## 7. 작업 시작 전 최신 main 받기 (매번)

**main으로 바꿀 필요가 없습니다. 내 이름 브랜치를 그대로 둡니다.** 열린 PR이 있어도 같습니다.

1. 작업 전 **Current branch가 내 이름인지** 확인합니다.
2. **Fetch origin**을 누릅니다. Pull origin이 보이면 먼저 받습니다.
3. 메뉴 **Branch > Update from main**을 누릅니다. 받을 것이 없으면 메뉴가 회색이거나 바뀌는 것이 없습니다.
4. 새 병합 Commit이 생기면 **Push origin**으로 올립니다. 열린 PR이 있으면 그 PR에 main 병합이 함께 붙습니다.
5. 변경된 프로그램을 실행·확인하고 계속 개발합니다.

**충돌이 나면 멈춥니다.** 충돌 파일을 임의로 고르거나 Abort·Discard하지 말고, 현재 브랜치·충돌 파일 목록·화면을 캡처해 R7에게 알립니다. 수정 중인 파일이 있어 Update from main이 안 되면 먼저 내 작업을 Commit한 뒤 다시 합니다.

**팀원은 PR을 직접 만들고, 내 브랜치에 main 받기(`Branch > Update from main`)도 직접 합니다. PR의 Merge 버튼(main 병합)은 팀장만 누릅니다.** Rebase·Force push·남의 브랜치 Commit·main 직접 Push는 하지 않습니다. 개인 브랜치는 병합 후에도 삭제하지 않고 계속 사용합니다.

> 팀장 참고: 개인 브랜치 → main PR은 일반 **Merge pull request**이며 Squash·Rebase merge는 사용하지 않습니다. 팀원 브랜치를 대신 맞출 때도 Reset·Force push로 덮어쓰지 않습니다.

## 8. 실수·오류가 생기면 여기서 멈추세요

| 상황 | 할 일 |
|---|---|
| Current branch가 main인데 파일을 수정함 | Commit·Push·브랜치 전환을 진행하지 말고 팀장에게 알립니다. 수정 파일은 그대로 둡니다. |
| main에 Commit하거나 Push한 것을 뒤늦게 발견함 | 추가 조작을 멈추고 팀장에게 바로 알립니다. 혼자 되돌리거나 기록을 지우지 않습니다. |
| Pull·Push 실패, 충돌, 브랜치 전환 안내 | 현재 브랜치·변경 파일·오류 화면을 팀장에게 보냅니다. |
| Discard changes·Force push·Reset 같은 버튼이 보임 | 문제 해결 목적으로 임의로 누르지 않습니다. 작업이 사라지거나 다른 사람의 기록이 바뀔 수 있습니다. |
| .venv·bin·obj·로그·캡처·실제 설정·비밀번호·토큰이 Changes에 보임 | Commit하지 말고 팀장에게 알립니다. |
| 남의 담당 폴더나 contracts를 수정해야 함 | 해당 담당자와 팀장에게 먼저 협의합니다. |

**2026-11-12 확인 기준, 무료·비공개 팀 저장소는 GitHub 서버에서 main 직접 Push를 막는 보호 기능이 적용돼 있지 않습니다. 각 PC의 main Push 차단 보조 설정도 아직 배포하지 않았습니다.** main을 선택해 올려도 자동으로 막아줄 것이라고 생각하면 안 됩니다. 그래서 작업 시작과 Commit 전에 내 이름 브랜치인지 확인합니다.

큰 학습 자료·모델·원본 영상은 Clone한 저장소 루트의 `local_data/`에 둡니다. 여기는 Git에서 제외되며, 필요한 자료는 따로 공유합니다. 작은 시험 이미지·공유 자세 파일까지 임의로 옮기지는 않습니다. `.gitignore`는 파일 크기로 거르지 않으므로 Changes에 큰 파일이 섞이지 않았는지도 확인합니다.

공식 도움말: [설치](https://docs.github.com/en/desktop/installing-and-authenticating-to-github-desktop/installing-github-desktop) · [Clone](https://docs.github.com/en/desktop/adding-and-cloning-repositories/cloning-and-forking-repositories-from-github-desktop) · [받기·올리기와 브랜치 동기화](https://docs.github.com/en/desktop/working-with-your-remote-repository-on-github-or-github-enterprise/syncing-your-branch-in-github-desktop?platform=windows) · [보호 브랜치 지원 범위](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-protected-branches/about-protected-branches)
