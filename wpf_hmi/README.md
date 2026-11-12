# WPF 운전 화면

- 담당: R7 이성민
- 하는 일: 운전·일시정지·비우기, 검사 결과·원판 이력, 알람, 수동 점검, 통계, 레시피·설비 연결을 표시합니다.
- 현재 상태: 기존 W-1~W-6 소스를 이관했습니다. 가짜 라인·가짜 MES를 사용하며 실제 통신·영상 연결은 후속 작업입니다.
- 주고받는 메시지: 미정입니다. R1 [contracts](../contracts/README.md)가 기준이며 [데이터 목록](docs/WPF_데이터목록_v0.2.md)은 초안입니다.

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

원본 내부 구조와 빌드 설정을 유지했습니다. 새 위치에서 빌드와 테스트 134개가 통과했습니다. NU1900 경고로 온라인 패키지 취약성 조회는 미완료이며 [5단계 점검 결과](../docs/5단계_저장소점검_20261112.md)에 기록했습니다.

## 실제 라인 연결

MQTT 토픽·C# 공통 메시지는 R1, MES 조회 규격·주소는 R6, 영상 전달 방식은 R3·R4·R5 확인 후 구현합니다. WPF가 장비를 직접 제어하지 않습니다.

PC별 설정은 `src/WpfHmi.App/appsettings.Local.example.json`을 참고해 `appsettings.Local.json`에 작성하며 실제 로컬 파일은 Git에서 제외합니다.

참고: [WPF 인계 문서](docs/WPF_인계_Cowork_2026-11-12.md), [현재 팀 담당·개인 브랜치·병합 규칙](../README.md).
