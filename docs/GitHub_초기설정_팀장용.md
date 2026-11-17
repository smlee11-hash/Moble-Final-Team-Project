# GitHub 초기 업로드·설정 — 팀장용

> 상태: 기준 · 담당: R7 이성민 · 최종 수정: 2026-11-12

저장소: [smlee11-hash/Moble-Final-Team-Project](https://github.com/smlee11-hash/Moble-Final-Team-Project)

## 현재 상태

- 연결된 GitHub 앱에서 저장소가 private이고 관리자·쓰기 권한이 있음을 확인했습니다.
- 로컬 코드·문서·테스트 준비는 끝났습니다. 기존 WPF 커밋 이력을 유지합니다.
- 원격 origin을 위 저장소로 연결했습니다. Windows TLS 자격 증명 오류를 피하기 위해 이 저장소에만 OpenSSL TLS 방식을 설정했습니다. 인증서 검증은 끄지 않았습니다.
- Codex 실행 계정에서 Windows 자격 증명 저장소에 접근하지 못해 Git 직접 업로드 인증이 완료되지 않았습니다. 연결 앱의 권한과 로컬 Git 로그인은 별개입니다.
- 이 문서를 작성한 시점에는 실제 코드 push와 GitHub 설정 변경은 미완료입니다. 아래 명령은 준비된 main·개인 브랜치를 한 번에 업로드합니다.

## 1. 일반 PowerShell에서 최초 업로드

관리자 권한이 아닌, 평소 사용하는 Windows 계정의 PowerShell 창에서 실행합니다. 로그인 창이 열리면 smlee11-hash 계정으로 로그인합니다.

```powershell
git -c safe.directory=C:/Moble_Lee/final_Project/team_repo -C "C:\Moble_Lee\final_Project\team_repo" push --atomic --set-upstream origin main R1-woojihun R2-kimseunghwan R3-yangseunghee R4-kimsangwon R5-choyoungjun R6-chominkyung R7-leesungmin
```

이 명령은 기존 커밋 이력을 유지하고 지정한 8개 브랜치만 올립니다. force push는 사용하지 않습니다. safe.directory는 이 명령에서 해당 폴더를 신뢰하도록 지정하며 전역 설정은 바꾸지 않습니다. 오류가 나면 메시지를 이성민의 Codex 작업에 전달해 원인을 확인합니다.

## 2. 병합 방식·개인 브랜치 유지

[Settings → General](https://github.com/smlee11-hash/Moble-Final-Team-Project/settings)의 Pull Requests 항목에서 다음과 같이 설정합니다.

| 설정 | 팀 기준 |
|---|---|
| Allow merge commits | 켬 |
| Allow squash merging | 끔 |
| Allow rebase merging | 끔 |
| Automatically delete head branches | 끔 |

개인 브랜치는 병합 후에도 계속 사용합니다. 위 항목은 설정 방법 안내이며, 현재 자동으로 변경했다고 표시하지 않습니다. 기본 브랜치가 main인지도 확인합니다.

## 3. main 보호

Settings → Branches에서 main 보호 규칙을 설정할 수 있는지 확인합니다. 지원되는 경우 main에 대해 PR을 통한 병합을 요구하고, force push·브랜치 삭제를 허용하지 않습니다. 관리자 적용 여부도 확인합니다. 승인 인원·리뷰어는 팀의 실제 검토 방식에 맞춰 정합니다.

**개인 계정의 무료 private 저장소에서는 보호 브랜치 기능이 지원되지 않습니다.** 현재 계정 플랜은 별도 확인이 필요합니다. 기능이 없다면 private를 유지하면서 팀원은 개인 브랜치만 사용하고 이성민이 PR을 검토·병합하는 운영 규칙을 지킵니다. 이 규칙이 기술적으로 직접 push를 막는 것과 같지는 않습니다. 공개 전환·유료 플랜 변경은 임의로 진행하지 않습니다.

공식 근거: [보호 브랜치 지원 플랜·설정](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-protected-branches/about-protected-branches).

## 4. 팀원 초대 — 이성민이 웹에서 진행

1. 저장소 Settings의 Collaborators에서 Add people을 누릅니다.
2. 각 팀원의 정확한 GitHub 아이디를 확인해 초대합니다. 이름·역할만으로 계정을 추측하지 않습니다.
3. 업로드·개인 브랜치 준비가 확인되면 [팀원용 안내서](Git_사용법_팀원용.md)를 공유합니다.

Codex가 팀원을 초대하거나 별도 메시지를 전송하지는 않았습니다.

## 5. 업로드 후 확인

- 기본 브랜치 main과 사람별 브랜치 7개가 보이는지 확인합니다.
- main에 README·각 프로그램 폴더가 보이고 기존 WPF 커밋도 이력에서 이어지는지 확인합니다.
- main과 개인 브랜치의 시작 커밋이 일치하는지 확인합니다.
- 최초 업로드 후 이 작업은 끝이며, 이후에는 개인 브랜치와 PR로 작업합니다.
