# R5 NG 마킹·CAM2

> 상태: 기준 · 담당: R5 조영준 · 최종 수정: 2026-11-23

CAM2에서 원판의 기준 마크 3개로 위치와 방향을 측정한다. R1이 보낸 불량 다이의 스티커 좌표를 플로터 G54 X/Y로 변환해 점을 찍는다. 펜을 올려 대기 위치로 이동한 뒤 CAM2 영상에서 새 점을 확인한다.

## 실행 방법

Windows, Python 3.12 기준이다. 저장소의 `marking` 폴더에서 `설치_실행.cmd`를 실행하거나 PowerShell에서 아래 명령을 사용한다.

```powershell
py -3.12 -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements.txt
.\.venv\Scripts\python.exe cam2\align_test.py
```

1. **실제 장치** 모드에서 CAM2를 연결하고 해당 PC의 플로터 포트를 입력한다.
2. 바깥 모서리 4점과 중앙 확인점에 G54 X/Y를 기록한다. 펜 올림·접촉 높이와 대기 XY를 기록하고 **마킹 설정 저장**을 누른다.
3. 다시 실행한 뒤 같은 장치와 원점 기준을 확인하고 **저장한 설정 불러오기**를 누른다. 실물 설정 파일은 `%LOCALAPPDATA%\CAM2 Auto Marker\alignment.json`에 저장된다.
4. 펜이 떠 있고 이동 경로가 비었는지 확인한 뒤 **R1 · MQTT** 탭에서 팀 브로커에 연결하고 **R1 자동 운전 켜기**를 누른다. 같은 원판의 정지를 CAM2가 확인한 뒤 R1의 마킹 요청을 처리한다. [좌표 설정과 R1 운전 안내](docs/CAM2_자동마킹_사용법.md)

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
dotnet publish tools/LocalBroker/LocalBroker.csproj -c Release -o build/local-broker
.\.venv\Scripts\python.exe cam2\align_test.py --r1-self-test tmp/cam2-r1-test build/local-broker/LocalBroker.exe
```

기존 R5 Station 화면은 `python main.py`로 실행하고, 기존 가상 MQTT 데모는 `python mqtt_virtual.py`로 실행한다. 3D 배치 시뮬레이터는 [simulator/index.html](simulator/index.html)에서 연다. [이전 R1 가상연동 시험](docs/R1_가상연동.md)

## 남은 일

실물 R1과 플로터를 함께 연결해 정지 판단과 점 위치의 정확도를 검증해야 한다. 전체 라인 운전에는 투입 위치 비움, 수거 통과, 벨트 전체 비움 확인과 로트 레시피 수신·적용 연동이 남아 있다. [진행기록](docs/진행기록.md)
