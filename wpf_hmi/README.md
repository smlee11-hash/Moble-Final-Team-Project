# WPF 운전 화면

> 상태: 기준 · 담당: R7 이성민 · 최종 수정: 2026-11-17

최근 진행: 2026-11-12 → [docs/진행기록.md](docs/진행기록.md)

- 담당: R7 이성민
- 하는 일: 운전·일시정지·비우기, 검사 결과·원판 이력, 알람, 수동 점검, 통계, 레시피·설비 연결을 표시합니다.
- 현재 상태: W-1~W-6 화면과 W-7 MQTT 연결·명령 응답·놓친 결과 조회를 구현했습니다. 가짜 라인 실행과 R1 MQTT 연결 실행을 지원합니다. MES는 아직 FakeMesClient를 사용하며 실제 REST·영상 연결(W-8)은 후속입니다.
- 주고받는 메시지: R1 [contracts](../contracts/README.md)와 [최종 협의](../docs/협의/2026-11-17_R1_R7_WPF_연동_최종회신.md)가 기준입니다. 나머지 화면 항목은 [데이터 목록](docs/WPF_데이터목록_v0.2.md)의 초안·미정 상태를 구분합니다.

## 가짜 라인 실행

Windows에서 .NET SDK와 .NET 8 Desktop Runtime이 필요합니다. 폴더 안의 `run_hmi_fake.bat`를 실행하면 빌드 후 가짜 라인 화면을 엽니다. 실제 장비는 연결하지 않습니다.

팀 저장소 루트에서 실행하는 경우:

```powershell
.\wpf_hmi\run_hmi_fake.bat
```

빌드·테스트를 따로 확인하는 경우:

```powershell
dotnet build .\wpf_hmi\WpfHmi.sln
dotnet test .\wpf_hmi\WpfHmi.sln
```

## 실제 라인 연결

`run_hmi.bat`는 MQTT로 R1에 연결합니다. 저장소 루트 기준 실행 예시는 다음과 같습니다.

```powershell
.\wpf_hmi\run_hmi.bat
.\wpf_hmi\run_hmi.bat --Line:BrokerHost=127.0.0.1
```

첫 명령은 팀 설정의 브로커를 사용하고, 두 번째는 로컬 시험 브로커 예시입니다. WPF는 장비를 직접 제어하지 않고 R1에 명령을 요청합니다. 응답을 놓치면 기존 명령 번호로 결과를 조회하며 명령을 자동으로 다시 보내지 않습니다.

남은 일은 R1 `line/link`에 따른 상단 생존 표시 연결, 실물 장비를 붙인 응답 시간·결과 조회 검증, MES REST 조회 및 카메라 영상 연결입니다. MES 제공 규격·주소는 미정 / 담당 R6·R7 확인, 영상 전달 방식은 미정 / 담당 R3·R4·R5·R7 확인입니다. [W-7 계획과 후속 항목](docs/WPF_W7_계획.md)을 확인합니다.

PC별 설정은 `src/WpfHmi.App/appsettings.Local.example.json`을 참고해 `appsettings.Local.json`에 작성하며 실제 로컬 파일은 Git에서 제외합니다.

참고: [WPF 인계 문서](docs/WPF_인계_Cowork_2026-11-12.md), [현재 팀 담당·개인 브랜치·병합 규칙](../README.md).
