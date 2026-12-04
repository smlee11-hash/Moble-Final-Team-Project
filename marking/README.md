# R5 NG 마킹·CAM2

> 상태: 기준 · 담당: R5 조영준 · 최종 수정: 2026-12-04

CAM2에서 원판의 기준 마크 3개로 위치와 방향을 측정한다. CAM2 단독 모드에서는 영상에서 불량을 검출하고 다이 중심과 마킹 중심의 플로터 G54 X/Y(mm)를 보여 준다. R1 연동 모드에서는 R1이 요청한 다이와 스티커 좌표를 사용한다. 두 모드 모두 마킹 목표를 중심으로 지름 1.5 mm의 원을 그린다. 원 둘레가 보정 영역이나 대상 다이를 벗어나면 이동 전에 중단한다. 원을 그리는 XY 이송은 최대 120 mm/min이며 펜을 올린 이동에는 XY 탭의 속도를 사용한다.

R1 착수 중 받은 `APPLY_RECIPE`의 `CIRCLE` 설정을 적용한 뒤 같은 요청 ID로 `DONE`을 응답하고, `STATE?`에 적용된 로트와 레시피를 보고한다. 원 지름은 R5에서 정하며 `MARK`와 결과 메시지의 형식은 기존 규격을 사용한다. [R1 연동 사용법](docs/CAM2_자동마킹_사용법.md#r1--mqtt로-마킹하기)

R1 자동 운전에서 고정부 SG90은 R2 보드에 연결한다. R1이 R2의 벨트 정지·고정부 닫힘을 확인한 뒤 R5에 `CHECK_DISC_STOP`과 `MARK`를 보내고, R5의 마킹 결과와 펜 복귀를 확인한 뒤 R2에 열기를 지시하는 순서로 연동한다. R1·R2의 닫힘·열림 통신 규격과 실물 연동 확인은 H-013에서 진행한다. CAM2 단독 실물 운전에서는 조작자가 벨트 정지와 원판 고정을 확인한다.

플로터가 대기 위치에 있을 때 기준 마크 3개를 보고 마킹 좌표를 확정한다. 펜 홀더가 기준점을 가리면 확정 좌표를 사용한다. 펜 하강 전 최신 영상, 보정과 플로터 상태를 확인하고, 보이는 기준점에서 원판 이동이 감지되면 중단한다. 대기 위치로 복귀한 뒤 CAM2 영상에서 새 원형 자국을 확인한다.

CAM2 단독과 R1 자동 운전은 보정점 P1~P4 주변의 원본 영상에서 원판을 찾는다. 검출 좌표는 전체 영상 기준으로 환산해 기존 G54 변환에 사용한다. [작업 구역과 자동 마킹 사용법](docs/CAM2_자동마킹_사용법.md)

## CAM2 단독 마킹 기준

- 플로터가 진입하기 전 기준점이 모두 보이는 마지막 유효 영상에서 원판 한 장의 마킹 좌표를 한 번 확정한다. 펜 홀더가 기준점을 가리는 동안 확정한 좌표를 사용한다. 원판을 고정하고 마킹이 끝날 때까지 보조 벨트를 정지 상태로 유지한다. [11월 24일 팀 결정사항](../docs/결정사항.md#11-24-추가-기록)
- 연속 모드는 불량점마다 원을 그린 뒤 펜을 올려 한 번 복귀한다. **계산 좌표 마킹**은 복귀 후 새 원형 자국을 확인하지 못하면 **NG · 마킹 검증 실패**로 표시한다.
- **웨이퍼맵 좌표 계산**을 누르면 CAM2 영상에 예정 원과 중심을 초록색으로 표시한다. [예정 원 확인 방법](docs/CAM2_자동마킹_사용법.md#r1-없이-벨트-위-원판-자동-마킹)
- 장비를 다시 연결하거나 보정 프로필을 불러오면 단독 마킹의 안전 확인란을 다시 체크한다.

## 실행 방법

Windows, Python 3.12 기준이다. 저장소의 `marking` 폴더에서 `설치_실행.cmd`를 실행하거나 PowerShell에서 아래 명령을 사용한다.

```powershell
py -3.12 -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements.txt
.\.venv\Scripts\python.exe cam2\align_test.py
```

1. **실제 장치** 모드에서 CAM2를 연결한다. Windows 장치 관리자에서 확인한 번호를 **플로터 포트**에 입력하고 **플로터 연결**을 누른다. 연결에 성공하면 해당 Windows 계정의 `%LOCALAPPDATA%\CAM2 Auto Marker\plotter_port.txt`에 저장되어 다음 실행에 자동으로 채워진다.
2. 바깥 모서리 4점과 중앙 확인점에 G54 X/Y를 기록한다. 펜 올림·접촉 높이와 대기 XY를 기록하고 **마킹 설정 저장**을 누른다.
3. 다시 실행한 뒤 같은 장치와 원점 기준을 확인하고 **저장한 설정 불러오기**를 누른다. 빈 벨트에서도 불러올 수 있다. 실물 설정 파일은 `%LOCALAPPDATA%\CAM2 Auto Marker\alignment.json`에 저장된다.
4. R1 없이 한 장을 시험하려면 벨트를 멈추고 **CAM2 단독 → 웨이퍼맵 좌표 계산 → 계산 좌표 마킹** 순서로 진행한다. R1 마킹 명령을 받으려면 **R1 · MQTT**에서 팀 브로커에 연결하고 **R1 자동 운전 켜기**를 누른다. [좌표 설정과 모드별 사용법](docs/CAM2_자동마킹_사용법.md)

플로터의 COM 포트가 보이지 않으면 [Windows USB 드라이버 설치](docs/플로터_USB_드라이버.md)를 확인한다.

### 다른 PC에서 마킹 설정 옮기기

1. 대상 PC에서 CAM2 자동 마킹 프로그램을 닫고, 기존 설정 파일이 있으면 백업한다. 원본 PC의 `alignment.json`을 대상 Windows 계정의 `%LOCALAPPDATA%\CAM2 Auto Marker\`에 복사한다. 같은 카메라 설정을 쓰려면 원본의 `camera_settings.json`도 함께 복사한다.
2. 저장한 보정 파일 형식을 지원하는 실행본을 열고 **실제 장치**에서 연결한다. 불러올 때 저장 당시 카메라 번호·영상 설정과 현재 연결 정보, 플로터 COM 포트가 일치해야 한다. 새 PC에서 같은 장치에 다른 번호가 배정돼 불러오기가 거절되면, 해당 장치의 번호와 영상 설정을 확인한다. 조건을 맞출 수 없으면 새 PC의 연결 상태에서 다시 보정해 저장한다.
3. 카메라·플로터 설치 위치와 카메라 초점, 펜 장착 높이와 마킹 표면 높이를 확인한다. 플로터 원점 복귀를 완료하고 G54 오프셋이 저장 당시와 일치하는지 확인한 뒤 **저장한 설정 불러오기**를 누른다. 설치 위치·높이·좌표 기준이 바뀌었다면 영향을 받은 항목을 다시 측정해 저장한다.
4. 표와 펜 높이·대기 위치를 불러온 뒤 중앙 확인점 오차와 펜이 올라간 대기 위치, 이동 경로를 실물에서 확인한다. 빈 벨트에서도 불러올 수 있다. [마킹 설정 재사용](docs/CAM2_자동마킹_사용법.md#프로그램을-껐다-켠-뒤-마킹-설정-재사용)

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
