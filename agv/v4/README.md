# v4 차량과 AGV 배차 연동

> 상태: 시험 · 담당: R6 조민경 · 최종 수정: 2026-12-09

`agv_v4_mqtt.py`를 Pi의 기존 `agv_v4.py` 옆에 둡니다. 기존 화면, 주행 설정, 경로, 포크 제어를 같은 v4 실행본에서 읽습니다. 실행 중인 v4 서비스를 정지하고 **한 프로세스만** 모터에 연결합니다. v4와 같은 Python 환경에 `requirements.txt`의 Paho MQTT를 설치하고, 기존 서비스의 실행 엔트리를 아래와 같이 바꿉니다.

```sh
python3 agv_v4_mqtt.py --port 8004 --mqtt-host <라인-브로커-주소> --mqtt-port 1883
```

브로커 인증이 필요하면 서비스 환경에 `AGV_MQTT_USER`, `AGV_MQTT_PASSWORD`를 설정합니다. 브로커 주소는 MES·배차·R1이 접속하는 주소와 같습니다. v4 화면은 기존과 같은 로컬 8004 포트를 사용합니다.

MES `appsettings.json`과 배차 `dispatcher.json`에 `Mes:Agv:UseV4Docks=true`를 설정하고, 각각 `Mes:Line:Docks`에 `"OUT1": "OUT"`, `"OUT2": "OUT"`를 추가합니다. A는 OUT1/S1, B는 OUT2/S2를 사용합니다. 배차와 v4 화면의 도크·팔레트 상태를 현장과 맞춥니다. 배차는 반출 자리가 비어 있고 차량이 최신 `IDLE`을 보낼 때만 새 작업을 진행합니다.

## 현장 확인

1. 도크 허가 뒤 차량 송신이 불명확한 상태에서 라인을 정지합니다. AGV 배차 [재개]로 `SWAP_RECEIPT_QUERY`를 보냅니다.
2. 차량 미수신이면 같은 `id`, `jobId`, `dock`, `requestId`, `receiptEpoch`를 담은 `NOT_RECEIVED`와 `fenced: true`를 확인합니다. 차량을 다시 시작해도 이 명령 번호는 출발할 수 없습니다. 기존 R1 허가 번호의 `DOCK_ACCESS_RELEASE_RESULT: DONE`을 확인합니다.
3. 라인 [복구 확인]까지만 했을 때는 새 배차가 없어야 합니다. 별도 [운전]과 CAM3 만재 확인 뒤 R1이 같은 작업을 다시 요청할 때 새 허가 번호와 새 차량 명령 번호로 출발합니다.
4. 차량이 이미 수신했거나 수신 여부를 확정할 수 없으면 도크와 팔레트 예약을 유지합니다. 교체 완료는 빈 팔레트 배치와 차량의 대기 위치 도착까지 확인한 뒤 보고합니다.

`agv_v4_receipts.sqlite3`는 이전 명령 차단과 수신 기록입니다. 서비스 재시작이나 업데이트 때 같은 DB를 유지합니다. 차량 연결이 끊겼거나 WPF AGV 일시정지로 교체 도중 멈춘 건은 위치 미확인으로 보류합니다. 이 시험판은 중단 지점에서의 자동 주행 재개를 지원하지 않으므로 현장에서 실제 위치와 팔레트 상태를 확인해야 합니다. v4 수신부의 신규 MQTT 배차는 라인 `RUNNING`에서만 열립니다. 라인 정지 상태에서의 WPF 수동 교환은 별도 검증이 필요합니다.

보관된 v4 실행본의 가상 하드웨어로 수신부를 시험하려면 해당 폴더를 `PYTHONPATH`에 넣고 저장소에서 `python -m unittest discover -s agv/v4 -v`를 실행합니다.
