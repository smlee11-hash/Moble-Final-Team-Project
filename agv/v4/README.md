# v4 차량과 AGV 배차 연동

> 상태: 시험 · 담당: R6 조민경 · 최종 수정: 2026-12-10

이 폴더의 `agv_v4.py`가 v4 주행 본체이고 `agv_v4.html`이 그 화면입니다. 경로·하드웨어 요약은 [AGV README](../README.md)를 봅니다.

## v4 본체 실행

Pi의 `~/agv-v4/`에 `agv_v4.py`·`agv_v4.html`·`agv-v4.service`를 복사합니다. 서버는 `127.0.0.1:8004`에서만 열리므로 노트북에서는 ssh 터널(`ssh -L 8004:127.0.0.1:8004 pi@<Pi 주소>`)로 `http://127.0.0.1:8004`를 엽니다.

사용자 서비스로 한 번 등록하면 부팅 때 자동으로 시작합니다(`Restart=no`라 실패해도 다시 켜지지 않음).

```sh
mkdir -p ~/.config/systemd/user
cp ~/agv-v4/agv-v4.service ~/.config/systemd/user/
systemctl --user daemon-reload
systemctl --user enable --now agv-v4
sudo loginctl enable-linger pi      # 로그인하지 않아도 부팅 때 시작
```

- 상태·재시작: `systemctl --user status agv-v4` · `systemctl --user restart agv-v4` (AGV가 멈춰 있는지 눈으로 확인한 뒤)
- 파일을 바꾼 뒤에는 서비스를 재시작해야 적용됩니다. 주행 값은 화면 '주행 설정'에서 바꾸며 Pi의 `agv_v4_settings.json`에 저장됩니다.
- 주행 기록은 `~/agv-v4/logs/`에 자동 저장됩니다(최근 300개, `settings_history.txt`).
- 하드웨어 없이 화면만: `python3 agv_v4.py --sim --port 8004`

## MQTT 연동 실행

`agv_v4_mqtt.py`를 Pi의 `agv_v4.py` 옆에 둡니다. 기존 화면, 주행 설정, 경로, 포크 제어를 같은 폴더의 `agv_v4.py`·`agv_v4.html`에서 읽습니다. 실행 중인 v4 서비스를 정지하고 **한 프로세스만** 모터에 연결합니다. v4와 같은 Python 환경에 `requirements.txt`의 Paho MQTT를 설치하고, 기존 서비스의 실행 엔트리를 아래와 같이 바꿉니다.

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

`agv_v4_receipts.sqlite3`는 이전 명령 차단과 수신 기록입니다. 서비스 재시작이나 업데이트 때 같은 DB를 유지합니다. v4 수신부의 신규 MQTT 배차는 라인 `RUNNING`에서만 열립니다.

## 교체 도중 AGV 일시정지

1. WPF [AGV 일시정지] 뒤에도 배차 번호와 마지막 단계를 차량 기록에 보존합니다. 도크와 팔레트 예약은 유지합니다. 이 시험판의 [재개]는 중간 구간의 자동 주행을 시작하지 않습니다.
2. 현장에서 원래 교체를 수동으로 마치고, 기존 팔레트가 지정 반출 도크에 있고 예비 빈 팔레트가 원래 작업 도크에 놓였는지 확인합니다. 차량이 공유 구역을 빠져나와 XA 또는 XB에 정차했고 포크가 비었는지 확인합니다.
3. v4 화면의 [AGV 위치]와 [팔레트 상태]에 실물대로 입력합니다. 교체한 쪽의 OUT은 팔레트 있음, S는 팔레트 없음입니다. MES [팔레트 · AGV]에서 작업·팔레트 번호를 대조하고 [수동 교체 완료 확인]을 누릅니다.
4. 같은 작업에 대해 차량이 완료를 확인하면 MES가 두 팔레트와 작업 상태를 갱신하고 기존 `SWAP_DONE`으로 R1에 알립니다. R1은 같은 도크 허가와 작업 번호를 대조한 뒤 예약을 해제합니다. 작업이 완료된 뒤 [재개]는 이후 배차를 엽니다.

확인하지 못한 팔레트나 차량 위치가 하나라도 있으면 완료 확인을 누르지 않습니다. 차량 응답 유실 시 배차는 동일 확인 번호로 기록만 다시 조회합니다. 차량이 최초 확인 요청을 못 받았다면 현장에서 다시 대조한 뒤 버튼을 누를 수 있습니다.

같은 폴더의 `agv_v4.py` 가상 하드웨어로 수신부를 시험하려면 `requirements.txt`를 설치하고 저장소에서 `python -m unittest discover -s agv/v4 -v`를 실행합니다.
