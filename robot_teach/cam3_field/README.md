# CAM3 현장 자동 적재

> 상태: 참고 · 담당: R4 김상원 · 최종 수정: 2026-11-25

USB CAM3와 myCobot 280-Pi로 픽업 받침의 웨이퍼를 감지해 팔레트 A에 한 장씩 적재하는 단독 시험 프로그램입니다. 픽업은 고정 티칭 자세를 사용하고, 팔레트의 영상 모서리와 칸 중심을 바탕으로 적재 좌표를 보정합니다.

## 설치와 모의 시험

저장소 루트에서 실행합니다. 현장 시험 PC는 Windows x64와 Python 3.11을 사용했습니다.

```powershell
py -3.11 -m pip install -r robot_teach/cam3_field/requirements.txt
py -3.11 -m robot_teach.cam3_field.r4_auto_cycle_pallet --demo --sequence
```

`--demo --sequence`는 합성 영상으로 A1~A4 순차 적재, `NEXT` 대기, `PALLET A FULL`을 확인합니다. 장비에 연결하지 않습니다.

## 현장 시험

현장에서 검증한 프로필, 경로 확인 JSON, CAM3 기준 NPZ는 작업자 PC의 `local_data/`에 둡니다. [프로필 양식](r4_feed_profile.example.json)의 `null`은 현장의 실측과 티칭으로 채우는 항목입니다. 원래 시험본에 쓰인 카메라 백엔드와 해상도, ROI, 설치 위치를 확인한 후 사용합니다. 카메라나 작업대가 움직였으면 기준부터 다시 확인합니다.

Pi의 현장 시험 폴더에 `16_box_to_pallet.py`, `13_mock_wafer_pick.py`가 있고 `pymycobot`과 비대화형 SSH가 준비돼 있어야 합니다. CAM3 미리보기는 아래 인자 중 `--live`와 Pi 연결 옵션을 빼고 실행합니다. 실물 시험은 검증된 경로와 현장 감독을 전제로 합니다.

```powershell
$piHost = '현장 SSH 별칭'
$piFolder = 'Pi의 현장 시험 폴더'
$serialDevice = 'Pi의 직렬 장치 경로'
py -3.11 -m robot_teach.cam3_field.r4_auto_cycle_pallet --sequence --live `
  --host $piHost --pi-folder $piFolder --serial-device $serialDevice `
  --camera 1 --backend DSHOW --brightness 85 `
  --profile .\local_data\r4_feed_profile_relative.json `
  --checks .\local_data\r4_feed_clear_checks_cam3.json `
  --references .\local_data\r4_camera_references.npz
```

기준을 새로 등록할 때 `P`로 픽업 받침, `A`로 팔레트 영역을 지정하고 `E`로 빈 팔레트, `1`~`4`로 각 칸이 찼을 때의 기준, `B`로 빈 픽업 받침을 저장합니다. `CENTER`와 빈 집게, 정지한 벨트, 카메라 영역을 현장에서 확인한 후 `G`를 한 번 눌러 첫 장을 대기합니다. 이후 원판을 한 장씩 올리고 `N` 또는 PowerShell의 `NEXT`로 다음 장을 진행합니다. `Q`로 종료합니다.

## 검증 범위

- 노트북 현장 시험에서 실물 A1~A4 순차 적재와 각 사이클의 `CENTER` 복귀, 만재 알림을 확인했습니다.
- 팔레트 보정은 티칭한 자세를 기준으로 하는 상대 보정입니다. 적용 전 CAM3 안정 관측과 좌표·관절 범위를 확인합니다. 툴 TCP 실측, AGV 교환 후 위치 편차 검증, R1·컨베이어·AGV 통합 시험이 남아 있습니다.
- 이 소스의 기준은 11월 25일 현장 ZIP의 `r4_auto_cycle_pallet.py`입니다. 저장소에서 실행할 수 있도록 모듈 경로와 연결 옵션을 정리하고, 사이트 고정 ROI 자동 등록 대신 저장 기준 또는 수동 ROI 등록을 사용합니다.
