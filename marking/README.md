# R5 NG 마킹·CAM2

> 상태: 기준 · 담당: R5 조영준 · 최종 수정: 2026-11-18

CAM2에서 원판의 기준 마크 3개로 위치와 방향을 측정한다. 불량 다이의 스티커 기준 좌표를 플로터 작업 좌표로 변환하고, 마킹 전후 영상을 비교해 새 점을 확인한다.

## 실행 방법

Windows, Python 3.12 기준이다. 저장소의 `marking` 폴더에서 `설치_실행.cmd`를 실행하거나 PowerShell에서 아래 명령을 사용한다.

```powershell
py -3.12 -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements.txt
.\.venv\Scripts\python.exe main.py
```

- 카메라만 시험할 때는 **실제 CAM2 + USB 플로터** 모드에서 카메라만 연결한다. 권장 연결 버튼과 **기준 마크 검출 켜기**를 사용한다.
- 장비 없이 마킹할 때는 **가상 장치로 시험**에서 가상 카메라와 가상 플로터를 연결한다. 다이를 선택하고 화면의 단독 시험 안내에 따라 가상 마킹을 실행한다.
- 배치와 좌표 변환을 설명하는 3D 시뮬레이터는 [simulator/index.html](simulator/index.html)에서 열린다.

## R1 명령을 받는 가상 시험

아래는 .NET 8 SDK 이상이 필요하다. 시험 화면은 이 PC의 로컬 브로커에 연결한다. **새 가상 원판에 D2 MARK 보내기**로 자체 시험을 시작하고, **같은 명령 다시 보내기**로 완료 수가 1건에 머무르는지 확인한다.

```powershell
dotnet publish tools/LocalBroker/LocalBroker.csproj -c Release -o build/local-broker
.\.venv\Scripts\python.exe mqtt_virtual.py
```

이미 로컬 시험용 브로커가 실행 중이면 `mqtt_virtual.py --external-broker --port <포트>`로 연결할 수 있다. MQTT 시험과 일반 CAM2 화면은 각각 실행한다. [메시지와 시험 범위](docs/R1_가상연동.md)

## 지금 되는 것

- 실제 CAM2 영상 수신, 기준 마크 검출, 원판 자세·다이·마킹 예정 위치 표시
- 가상 플로터의 점 찍기, 전후 이미지에서 새 점 확인 및 결과 저장
- 로컬 MQTT에서 R1의 `MARK` 수신, 가상 마킹 후 동일한 명령 ID로 결과 회신, 같은 ID의 중복 실행 방지
- Python 단위·가상 시험은 아래 명령으로 실행한다.

```powershell
.\.venv\Scripts\python.exe -m unittest discover -s tests
```

## 남은 일

실물 플로터 명령·원점·카메라 좌표 보정과 정확도를 확인해야 한다. 자동 라인 운전은 R1·R2와 실제 정지, 펜 이탈, 투입 자리와 배출 신호를 맞춘 뒤 검증한다. R1 상태 응답과 MES 로트 레시피의 수신·적용 규칙도 협의 중이다. [진행기록](docs/진행기록.md)
