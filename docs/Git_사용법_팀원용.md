# 2팀 GitHub Desktop 사용법

> 팀장이 업로드·개인 브랜치 준비를 마치고 초대한 뒤 사용하는 안내서입니다. Git 명령어는 쓰지 않습니다.
> 저장소: [Moble-Final-Team-Project](https://github.com/smlee11-hash/Moble-Final-Team-Project) · 문의·검토·병합 담당: **이성민**

## 1. 처음 한 번만 준비

1. [GitHub Desktop](https://desktop.github.com/)을 설치하고 **본인 GitHub 계정**으로 로그인합니다.
2. 이성민에게 받은 저장소 초대 링크에서 **Accept invitation**을 누릅니다. 저장소가 안 보이면 초대를 수락한 계정인지 확인합니다.
3. Desktop에서 **File → Clone repository → URL**을 고르고 위 저장소 주소를 붙여 넣습니다.
4. **Local Path**에 내 PC의 작업 위치를 정하고 **Clone**을 누릅니다. 이후에는 이 폴더의 코드를 수정합니다. 예전 복사본과 번갈아 작업하지 않습니다.
5. 위쪽 **Current Branch**에서 아래의 **내 브랜치**를 고릅니다. 처음 보이는 `main`에서 작업을 시작하지 않습니다. 내 브랜치가 없으면 Fetch origin 후 확인하고, 계속 없으면 이성민에게 알립니다.

| 담당 | 선택할 브랜치 |
|---|---|
| R1 우지훈 | `R1-woojihun` |
| R2 김승환 | `R2-kimseunghwan` |
| R3 양승희 | `R3-yangseunghee` |
| R4 김상원 | `R4-kimsangwon` |
| R5 조영준 | `R5-choyoungjun` |
| R6 조민경 | `R6-chominkyung` |
| R7 이성민 | `R7-leesungmin` |

프로그램 설치·실행은 [전체 README](../README.md)의 담당 폴더 안내를 봅니다. 가상환경은 각 PC에서 준비합니다.

## 2. 매일 작업하는 순서

`main`은 팀이 함께 쓰는 기준 코드이고, 개인 브랜치는 내가 수정하는 작업 공간입니다.

| 순서 | 할 일 |
|---|---|
| ① 시작 전 | Current Repository가 팀 저장소인지, **Current Branch가 내 이름인지** 확인합니다. |
| ② 최신 내용 받기 | **Fetch origin**을 누릅니다. **Pull origin**이 나타나면 눌러 내 브랜치의 새 변경을 받습니다. |
| ③ 작업·확인 | Clone한 폴더에서 내 담당 부분을 수정·저장하고 실행 또는 테스트로 확인합니다. |
| ④ 내 PC에 기록 | Desktop의 **Changes**에서 올릴 파일을 확인합니다. **Summary**에 짧은 한국어 설명을 쓰고 **Commit … to 내 브랜치**를 누릅니다. 예: `카메라 번호 설정 추가` |
| ⑤ 팀 저장소에 올리기 | **Push origin**을 누릅니다. Commit만 하면 내 PC에만 기록되고, Push까지 해야 팀장이 받을 수 있습니다. |

`main`이 갱신됐다는 공지가 있으면 작업 전 아래 4절도 진행합니다. Pull만으로 다른 브랜치인 `main`의 변경까지 합쳐지는 것은 아닙니다.

## 3. 내 변경을 main에 합쳐 달라고 요청하기

1. Push를 마친 뒤 Desktop에서 **Preview Pull Request**를 누릅니다. 합칠 대상인 **base가 main**인지 확인하고 **Create Pull Request**를 누릅니다.
2. 열린 GitHub 웹페이지에서 **base: main / compare: 내 브랜치**를 확인합니다.
3. 제목과 설명에 **바꾼 것·확인한 결과·남은 문제**를 적고 **Create pull request**를 누릅니다. 이것이 PR, 즉 변경 검토 요청입니다.
4. PR 주소를 이성민에게 알립니다. 팀장이 확인한 뒤 main에 병합합니다. 팀원은 직접 Merge하거나 브랜치를 삭제하지 않습니다.

검토 중 같은 PR을 수정해야 하면 **같은 개인 브랜치**에서 수정·Commit·Push하면 됩니다.

## 4. “main 갱신됐어요” 공지를 받으면

1. **내 개인 브랜치**에서 작업 중인 내용을 확인합니다. 저장·확인 후 Commit할 수 있는 상태로 정리합니다. 수정 중이라 판단하기 어려우면 먼저 문의합니다.
2. **Fetch origin**을 누르고, 내 브랜치에 **Pull origin**이 있으면 먼저 받습니다.
3. 내 브랜치를 선택한 채 **Branch → Update from main**을 누릅니다. 팀 공통 변경을 내 브랜치에 가져오는 작업입니다.
4. 변경 후 실행·테스트로 확인하고, **Push origin**이 나타나면 눌러 반영합니다. 충돌 메시지가 뜨면 멈추고 이성민에게 알립니다.

**개인 브랜치는 병합 후에도 지우지 않고 계속 씁니다.** 새 브랜치를 매번 만들지 않습니다. 팀 병합 방식은 일반 **Merge pull request**이며 Squash·Rebase는 사용하지 않습니다. 메뉴가 안내와 다르면 임의로 다른 합치기 방법을 누르지 말고 문의합니다.

## 5. 하지 말아야 할 것·문제 생겼을 때

- `main`에서 작업하거나 main에 직접 올리지 않습니다. 남의 담당 폴더와 공통 `contracts/`를 바꿔야 하면 먼저 해당 담당·이성민과 협의합니다.
- `.venv`, `bin`, `obj`, 자동 캡처·로그, 실제 로컬 설정·비밀번호·토큰은 올리지 않습니다. 이런 파일이 Changes에 보이면 Commit하지 말고 문의합니다.
- 큰 학습 자료·모델·영상은 저장소 루트의 `local_data/`에 둡니다. 여기는 Git에서 제외됩니다. 필요한 작은 시험 이미지·공유 자세 파일까지 임의로 옮기지는 않습니다.
- 권한 오류가 떠도 개인 Fork를 만들어 따로 진행하지 않습니다. 충돌 때 **Discard changes**, 강제 Push, 브랜치 삭제로 해결하려 하지 않습니다.
- 실수로 main을 수정했거나, 오류·충돌·브랜치 전환 안내가 뜨면 더 진행하지 말고 **현재 브랜치 이름·오류 화면·바꾸던 파일 이름**을 이성민에게 보냅니다. 파일을 지우거나 덮어쓰지 않습니다.

공식 도움말: [설치](https://docs.github.com/en/desktop/installing-and-authenticating-to-github-desktop/installing-github-desktop) · [Clone](https://docs.github.com/en/desktop/adding-and-cloning-repositories/cloning-and-forking-repositories-from-github-desktop) · [최신 변경 받기](https://docs.github.com/en/desktop/working-with-your-remote-repository-on-github-or-github-enterprise/syncing-your-branch-in-github-desktop?platform=windows) · [PR 만들기](https://docs.github.com/en/desktop/working-with-your-remote-repository-on-github-or-github-enterprise/creating-an-issue-or-pull-request-from-github-desktop?platform=windows)
