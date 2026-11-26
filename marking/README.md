# R5 NG 마킹·CAM2

> 상태: 기준 · 담당: R5 조영준 · 최종 수정: 2026-11-26

CAM2에서 원판의 기준 마크 3개로 위치와 방향을 측정한다. CAM2 단독 모드에서는 영상에서 불량을 검출하고 다이 중심과 마킹점의 플로터 G54 X/Y(mm)를 보여 준다. R1 연동 모드에서는 R1이 요청한 다이와 스티커 좌표를 사용한다. 점을 찍은 뒤 펜을 올려 대기 위치로 돌아와 CAM2 영상에서 새 점을 확인한다.

R1 착수 중 받은 `APPLY_RECIPE`의 `DOT` 설정을 적용한 뒤 같은 요청 ID로 `DONE`을 응답하고, `STATE?`에 적용된 로트와 레시피를 보고한다. [R1 연동 사용법](docs/CAM2_자동마킹_사용법.md#r1--mqtt로-마킹하기)

## CAM2 단독 마킹 기준

- 플로터가 진입하기 전 기준점이 모두 보이는 마지막 유효 영상에서 원판 한 장의 마킹 좌표를 한 번 확정한다. 펜 홀더가 기준점을 가리는 동안 확정한 좌표를 사용한다. 원판을 고정하고 마킹이 끝날 때까지 보조 벨트를 정지 상태로 유지한다. [11월 24일 팀 결정사항](../docs/결정사항.md#11-24-추가-기록)
- 연속 모드는 불량점을 순서대로 찍은 뒤 펜을 올려 한 번 복귀하고 CAM2로 새 점들을 확인한다. **계산 좌표 마킹**은 복귀 후 새 점이 없거나 목표를 벗어나면 **NG · 마킹 검증 실패**로 표시한다.
- 장비를 다시 연결하거나 보정 프로필을 불러오면 단독 마킹의 안전 확인란을 다시 체크한다.

## 실행 방법

Windows, Python 3.12 기준이다. 저장소의 `marking` 폴더에서 `설치_실행.cmd`를 실행하거나 PowerShell에서 아래 명령을 사용한다.

```powershell
py -3.12 -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements.txt
.\.venv\Scripts\python.exe cam2\align_test.py
```

1. **실제 장치** 모드에서 CAM2를 연결하고 해당 PC의 플로터 포트를 입력한다.
2. 바깥 모서리 4점과 중앙 확인점에 G54 X/Y를 기록한다. 펜 올림·접촉 높이와 대기 XY를 기록하고 **마킹 설정 저장**을 누른다.
3. 다시 실행한 뒤 같은 장치와 원점 기준을 확인하고 **저장한 설정 불러오기**를 누른다. 빈 벨트에서도 불러올 수 있다. 실물 설정 파일은 `%LOCALAPPDATA%\CAM2 Auto Marker\alignment.json`에 저장된다.
4. R1 없이 한 장을 시험하려면 벨트를 멈추고 **CAM2 단독 → 웨이퍼맵 좌표 계산 → 계산 좌표 마킹** 순서로 진행한다. R1 마킹 명령을 받으려면 **R1 · MQTT**에서 팀 브로커에 연결하고 **R1 자동 운전 켜기**를 누른다. [좌표 설정과 모드별 사용법](docs/CAM2_자동마킹_사용법.md)

플로터의 COM 포트가 보이지 않으면 [Windows USB 드라이버 설치](docs/플로터_USB_드라이버.md)를 확인한다.

### Windows 실행 파일 빌드

`marking`에서 다음 명령을 실행하면 `dist\CAM2_XY_Alignment\CAM2_XY_Alignment.exe`가 만들어진다. 배포할 때는 같은 폴더의 실행 파일과 라이브러리를 함께 전달한다.

```powershell
.\.venv\Scripts\python.exe -m pip install -r build_requirements.txt
.\.venv\Scripts\python.exe build_windows.py
```

### 가상 시험과 기존 도구

`marking`에서 단위 시험과 새 CAM2 프로그램의 가상 시험을 실행한다. 로컬 MQTT 시험에는 .NET 8 SDK가 필요하다.

```powershell
.\.venv\Scripts\python.exe -m unittest discover -s tests
.\.venv\Scripts\python.exe cam2\align_test.py --self-test tmp/cam2-test
dotnet publish tools/LocalBroker/LocalBroker.csproj -c Release -o build/local-broker
.\.venv\Scripts\python.exe cam2\align_test.py --r1-self-test tmp/cam2-r1-test build/local-broker/LocalBroker.exe
```

기존 R5 Station 화면은 `python main.py`로 실행하고, 기존 가상 MQTT 데모는 `python mqtt_virtual.py`로 실행한다. 3D 배치 시뮬레이터는 [simulator/index.html](simulator/index.html)에서 연다. [이전 R1 가상연동 시험](docs/R1_가상연동.md)

## 남은 일

벨트 위 실물 시험에서 불량 다이 두 개를 연속으로 마킹하고 펜이 대기 위치로 복귀하는지, 작업 내내 보조 벨트가 정지 상태를 유지하는지 확인한다.

실물 R1과 플로터를 함께 연결해 레시피 적용 응답, 정지 판단과 점 위치의 정확도를 검증해야 한다. 전체 라인 운전에는 투입 위치 비움, 수거 통과, 벨트 전체 비움 확인이 남아 있다. [진행기록](docs/진행기록.md)
