# CAM3 현장 자동 적재

> 상태: 참고 · 담당: R4 김상원 · 최종 수정: 2026-12-11

USB CAM3와 myCobot 280-Pi로 픽업 받침의 웨이퍼를 감지해 팔레트 A에 한 장씩 적재하는 단독 시험 프로그램입니다. 픽업은 고정 티칭 자세를 사용하고, 팔레트의 영상 모서리와 칸 중심을 바탕으로 적재 좌표를 보정합니다.

현재 R1 연동 실행본의 [팔레트 인식 지연 수정](field_session_2026_12_01/evidence/PALLET_PERFORMANCE_20261211.md), [C키 속도 10 복귀](field_session_2026_12_01/evidence/LOCAL_C_CENTER_20261211.md), [8083 영상 실행과 Pi 중계](../docs/2026-12-11_CAM3_WPF_영상중계.md)를 참조한다. 티칭값과 자동운전 속도는 12-01-12 기준을 유지한다.

## H-009 복구 협의

현재 실행본의 받침 비움·이전 결과 조회·재접속 범위와 보완이 필요한 부분은 [H-009-R4-1 회신](../../docs/협의/2026-12-01_재시작_없는_운전복구/회신_R4.md)에 정리했다. 이 회신은 기능 추가나 실물 복구 완료 보고가 아니다.


## 12-01-12 최신 A/B 및 R1 연동

[12월 1일 저장본과 실행 코드](field_session_2026_12_01/README.md)는 오늘 다시 티칭한 PICK·PICK ABOVE·A/B와 C/R 키를 사용하는 단독 시험본이다. A/B 8칸 실물 적재를 확인했다. `r1_trial --field-session`의 기본 R1 경로도 이 저장값과 카메라 기준을 사용한다. NG는 집기 ABOVE 뒤 받침 비움을 기다리지 않고 기존 NG 경로로 이동한다.

## 11월 26일 현장 A/B·NG 실행본

[최종 실행 코드·실제 티칭 각도·보정 이력·칸별 실물 시험 기록](field_session_2026_11_26/README.md)을 보관합니다. 현장 티칭과 A/B 각 4칸·NG·J6 홈 방향 정렬을 쓰는 R1 모드를 `r1_trial --field-session`으로 선택할 수 있습니다.

## 최종 티칭으로 R1 연동

저장소 루트에서 필수 패키지를 설치하고 아래 순서로 점검합니다. 접속값은 현장 환경에 맞춥니다.

```powershell
py -3.11 -m pip install -r robot_teach/cam3_field/requirements.txt
py -3.11 -m robot_teach.cam3_field.r1_trial --field-session
$r1Link = @('--mqtt-host', $mqttHost, '--host', $piHost, '--pi-folder', $piFolder, '--serial-device', $serialDevice)
py -3.11 -m robot_teach.cam3_field.r1_trial --field-session --network @r1Link
py -3.11 -m robot_teach.cam3_field.r1_trial --field-session --live @r1Link
```

파일 점검의 `R1_TEACHING`·`R1_CAMERA_REFERENCE`에 `12-01-12` 경로가 나오고, `FILE_CHECK_OK`와 이동 65·픽업 40·놓기 50·집게 40을 확인합니다. USB 카메라 번호가 다르면 해당 번호와 일치하는 A/B 기준 파일 세트에 `--field-config`를 지정하고 세 명령에 같은 `--camera` 값을 사용합니다. `--field-config`는 로컬 `r4_pallets_ab.json` 경로입니다. 최종 경로 기록과 티칭 파일을 같은 세트로 사용합니다.

현장에서 작업 범위, CENTER와 빈 집게를 확인하고 `G`를 누르면 R1 명령을 대기합니다. CAM3는 원판 번호와 A/B 칸 상태를 보고합니다. R1이 `PICK_OK`로 예약한 A1~A4 또는 B1~B4에 적재합니다. 각 축 ±30 mm와 회전 추적 최대 30°는 저장된 현장 설정을 따르며, 최신 영상과 경로 검사가 통과한 경우에만 반영합니다. `targetAngleDeg=0`에 CAM3 화면 위쪽 홈을 목표로 J6를 제어합니다. 놓은 뒤 각도 실측과 회전 중심 보정은 별도 과제여서 `SLOT_VERIFIED.angleResult`는 `UNKNOWN`입니다.

R1 창에서 로봇이 CENTER에 있을 때, 받침대 구멍 두 개가 노란 십자선 가운데 보이는지 확인합니다. 십자선은 [11월 30일 CAM3 구도의 위치](field_session_2026_11_26/runtime/cam3_alignment_marks.json)를 표시합니다.

A/B 직접 이송은 픽업 접근 자세에서 목표 칸의 빈 상태와 보정을 새 영상으로 확인한 뒤 진행합니다. 집게가 받침을 가리므로 이 단계에서 받침 비움은 기다리지 않습니다. CENTER 복귀 후 새 영상의 칸 점유로 `SLOT_VERIFIED`를 보고합니다. 로봇이 대기 자세에서 받침이 비었다고 확인되면 `STATION_EMPTY`를 계속 보고합니다.

`PICK_NG`는 기존 NG 티칭 경로를 사용하며, Pi가 집기와 PICK ABOVE 도착을 확인하면 받침 비움 대기 없이 이송합니다. 집게 개방 확인 후 `RELEASED`, NG ABOVE 도착 확인 후 `CLEAR_AUX`, CENTER 복귀·정지 확인 후 `DONE`을 같은 cmdId로 보냅니다. 이탈 후에도 복귀 중에는 busy와 작업 ID를 유지합니다. [발행 시점 변경과 확인 범위](field_session_2026_12_01/evidence/NG_CLEAR_AUX_ABOVE_20261210.md)를 참조합니다. 두 경로 모두 받침의 원판 번호가 도착 기록과 일치해야 시작합니다. 최신 티칭으로 단독 A/B 8칸 적재를 확인했으며, R1에 연결한 새 구성의 실물·NG 재시험은 남아 있습니다.

### 실패한 팔레트 이송 복구

`PICK_OK`가 실패하면 저장소의 `local_data/r4_slot_recovery/`에 해당 요청 ID와 목표 칸이 남습니다. R1은 계속 실행합니다. 현장 조치 후 R4 창을 같은 저장소·카메라 설정·브로커로 다시 켜고, CENTER와 열린 빈 집게를 확인한 뒤 `G`를 누릅니다. CAM3가 목표 칸 전체의 빈 모습을 연속 세 프레임 확인하면 원래 ID로 `SLOT_VERIFIED: EMPTY`를 보고합니다. 그 뒤 WPF의 **[원판 뺌]**으로 복구를 요청합니다.

칸이 가려지거나 팔레트 추적과 기준 영상이 맞지 않으면 비움 보고를 보류합니다. 이미 비움으로 보고했다가 가려지면 같은 ID로 `UNKNOWN`을 보고합니다. 기준 파일 `r4_recovery_empty_pockets.npz`에는 11월 30일에 찍은 빈 A/B 팔레트 영상에서 각 칸과 테두리를 잘라낸 자료만 포함합니다. 다른 카메라 기준을 쓰는 경우 복구용 빈 칸 기준도 맞아야 합니다.

아래의 기존 A1 한 장 시험 절차는 상위 #65를 사용하는 `r1_trial` 기본 모드입니다.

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

## R1 실물 원판 한 장 시험

위의 실물 실행 명령에서 `--sequence`를 빼고 `--mqtt-host $mqttHost --mqtt-port $mqttPort`를 추가합니다. `$mqttHost`, `$mqttPort`에는 R1과 같은 브로커 값을 넣습니다. PC에 올바른 Pi 경로와 현장 프로필, CAM3 기준을 먼저 준비합니다. 기본 원판 지름은 팀 모형의 40 mm이며, `--sticker-config`는 CAM1과 같은 스티커 판독 설정을 사용합니다.

현장에서 `CENTER`와 집게 비움을 확인한 뒤 `G`를 누르면 Pi의 대기 상태를 확인하고 R1 요청을 기다립니다. 이 모드에서는 `G`나 `N`으로 이송을 시작하지 않고, 검증한 원판의 `arrivalId`와 A1의 빈 상태가 일치하는 `PICK_OK`가 있어야 움직입니다.

- `STATION_ARRIVED`는 CAM3에서 원판 중심이 0.3초 이상 안정된 뒤 한 번 보냅니다. 같은 스티커 번호를 반복해 읽고 `discNo`에 넣습니다. 번호가 불명확하면 `null`을 보고하므로 R1의 번호 대조를 통과하지 않습니다.
- `STATION_EMPTY`는 최신 연속 영상에서 받침 전체의 비움이 확인될 때만 보냅니다. 가림, 영상 끊김, 로봇 이동 중에는 비움을 확정하지 않습니다. 팔레트는 네 모서리를 모두 확인하고, 모서리가 가려지면 `SLOT_STATE`를 `UNKNOWN`으로 보고합니다.
- `STATE?`는 새 로봇 피드백에 근거해 `healthy`·`ready`·`busy`·`atStandby`·`activeCmdId`로 답합니다. `PICK_OK` 수신 후 같은 `cmdId`로 `ACK`, 대기 자세 복귀 후 `DONE`, 그 뒤 새 CAM3 영상으로 A1 점유를 확인한 후 `SLOT_VERIFIED`를 발행합니다. 이 시험은 티칭한 A1 방향을 사용하며 별도 방향 판정은 `UNKNOWN`으로 보냅니다.

R1 명령과 메시지 순서는 장비 없는 시험으로 검증합니다. 실물 CAM3 번호 판독, MQTT 왕복과 원판 한 장 통과는 현장에서 R1 로그와 함께 확인합니다.


## H-006 · 다른 PC에서 11월 28일 R1 한 장 시험 준비

Git에서 받은 저장소 안에 티칭 각도·카메라 기준이 포함되어 있습니다. 같은 현장 설치를 사용한다면 새 PC라는 이유로 다시 티칭하지 않습니다. 저장소 위치는 새 PC의 경로이고, `--pi-folder`는 로봇 Pi 안의 기존 폴더입니다. SSH 별칭은 PC별 설정이므로 새 PC에도 준비하거나 직접 접속 주소를 지정합니다. PC 전용 주소와 인증 설정은 커밋하지 않습니다.

현장 PC의 Python 3.11 환경에서, 저장소 루트 기준으로 준비합니다.

```powershell
py -3.11 -m pip install -r robot_teach/cam3_field/requirements.txt
py -3.11 -m robot_teach.cam3_field.r1_trial
```

두 번째 명령은 장비를 열지 않고 프로필·경로 확인 해시, NPZ의 카메라 번호·백엔드·해상도, 네 모서리와 네 칸의 등록, 상대 보정의 기준점 일치를 검사합니다. 기본 파일은 `runtime/r4_feed_profile_fixed_pick.json`, `r4_feed_clear_checks_fixed_pick.json`, `r4_camera_references.npz`입니다. 보관된 이 조합의 이동 70·픽업 40·근접 10·집게 40은 SDK 설정값이며, 오늘 첫 로봇 속도 확정이나 현재 설치의 경로 확인을 대신하지 않습니다. 인증 해시를 새로 만들어 검사를 우회하지 않습니다.

현장 공유 주소와 Pi 접속값은 아래 변수에만 입력합니다.

```powershell
$mqttHost = Read-Host '현장 브로커 주소'
$piHost = Read-Host '이 PC의 Pi SSH 별칭 또는 사용자@주소'
$piFolder = Read-Host 'Pi 안의 기존 시험 폴더'
$serialDevice = Read-Host 'Pi의 로봇 직렬 장치 경로'

py -3.11 -m robot_teach.cam3_field.r1_trial --network `
  --mqtt-host $mqttHost --mqtt-port 1883 `
  --host $piHost --pi-folder $piFolder --serial-device $serialDevice
```

`--network`는 브로커 TCP 연결, 비대화형 SSH, Pi Python·pymycobot·보조 파일·직렬 장치 존재를 읽기 전용으로 확인합니다. 카메라·MQTT 클라이언트·로봇 직렬 포트를 열지 않습니다. TCP 성공은 실제 R1 메시지 왕복 성공과 구분합니다.

현장 책임자와 속도·현재 설치·CENTER·집게 비움·A1 비움을 확인한 뒤 실행합니다.

```powershell
py -3.11 -m robot_teach.cam3_field.r1_trial --live `
  --mqtt-host $mqttHost --mqtt-port 1883 `
  --host $piHost --pi-folder $piFolder --serial-device $serialDevice
```

이 명령은 #65의 상위 `robot_teach.cam3_field.r4_auto_cycle_pallet`을 R1 모드로 실행합니다. #70의 A/B·NG 단독 프로그램을 실행하지 않습니다. `--sequence`를 넣지 않습니다. 화면과 현장을 확인하고 `G`를 누른 뒤 R1의 A1·각도 0 요청을 기다립니다.

- 기본 `_fixed_pick`에는 `palletCorrection.plane`이 들어 있어 live에서 별도 `--pallet-plane` 파일을 읽지 않습니다. 외부 평면 옵션은 미리보기용입니다. 기본 `r4_feed_profile.json`은 고정 경로이고 팔레트 위치 보정이 없습니다. `_cam3` 짝은 현재 인증이 맞지 않아 사용하지 않습니다.
- 카메라 번호가 달라지면 `--camera`로 지정할 수 있지만 저장 NPZ의 번호·백엔드가 다르면 사전 검사에서 중단합니다. 동일 USB 카메라인지와 설치 위치를 확인한 후 해당 PC의 카메라 기준을 준비합니다. 번호만 바꿔 좌표를 자동 보정하지 않습니다.
- 최종 통과는 현장 R1과 `STATION_EMPTY`·A1 `SLOT_STATE`·`STATE?` 확인, 번호가 맞는 `STATION_ARRIVED`, 동일 cmdId의 `ACK → DONE → SLOT_VERIFIED` 왕복입니다. 방향 결과는 `UNKNOWN`입니다.
- 시험 순서·결과 기록은 [요청 PR #75](https://github.com/smlee11-hash/Moble-Final-Team-Project/pull/75)의 H-006-R4-1을 따릅니다. 실제 R1 한 장 통합 시험 결과는 현장에서 R7이 모읍니다.

## 검증 범위

- 노트북 현장 시험에서 실물 A1~A4 순차 적재와 각 사이클의 `CENTER` 복귀, 만재 알림을 확인했습니다.
- 팔레트 보정은 티칭한 자세를 기준으로 하는 상대 보정입니다. 적용 전 CAM3 안정 관측과 좌표·관절 범위를 확인합니다. 툴 TCP 실측, AGV 교환 후 위치 편차 검증, R1·컨베이어·AGV 통합 시험이 남아 있습니다.
- 이 소스의 기준은 11월 25일 현장 ZIP의 `r4_auto_cycle_pallet.py`입니다. 저장소에서 실행할 수 있도록 모듈 경로와 연결 옵션을 정리하고, 사이트 고정 ROI 자동 등록 대신 저장 기준 또는 수동 ROI 등록을 사용합니다.
