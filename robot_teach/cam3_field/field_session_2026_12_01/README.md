# 12-01-12 · CAM3 A/B 적재 및 R1 연동

> 상태: 참고 · 담당: R4 김상원 · 최종 수정: 2026-12-10

## 하는 일과 현재 상태

12월 10일 [집게 조회 회복·팔레트 모서리 추적 수정과 시험 결과](evidence/GRIPPER_PALLET_FIX_20261210.md)를 로컬 실행본에 반영했다. 정상 집게 응답에는 대기를 추가하지 않으며, 실패한 조회만 제한해서 재시도한다. 팔레트 세 모서리의 일치 계산과 보류 중 회색 표시를 추가했다. 정지 해제 뒤 이전 상태 조회 대기를 폐기하고 새 상태를 확인하도록 보완했다. 해제만으로 자동 운전하지 않으며 실제 집기 중 재발 여부는 추가 시험이 필요하다.

받침에 웨이퍼가 감지되면 고정 PICK으로 집고, 홈이 화면 위쪽을 향하도록 J6를 계산해 다음 빈 칸에 적재한 뒤 CENTER로 복귀한다. 순서는 A1→A4→B1→B4다. 팔레트 위치 변화는 기존 상대 보정과 30mm/30° 추적 조건을 사용한다. R1 기본 설정은 저장된 팔레트 상대 오프셋 기준을 유지하며, 실행 때 현재 위치로 다시 영점화하지 않는다. 시작 전 카메라 고정과 팔레트 추적 상태를 확인한다. 카메라를 옮긴 상태를 자동 재보정하는 기능은 아니다.

저장값 원본은 [data/12-01-12](data/12-01-12/SAVE_MANIFEST.json)이다. 최신 PICK은 `[113.2, -2.02, -105.73, 20.21, 3.51, 62.66]`, PICK ABOVE는 `[115.66, -2.9, -64.51, -22.06, 2.1, 64.68]`이다. A1 PLACE 재티칭, A2~A4 PLACE/ABOVE와 B 전체의 화면 아래 3mm 조정값을 함께 보관한다. 덮어쓰기 전 티칭 원본은 `data/12-01-12/history/`에 있다.

이동 65·놓기 50·픽업 40·집게 40은 SDK 설정값이다. J6는 Pi 보조 코드의 관절 범위 검사를 유지하고, 별도로 있던 ±175° 제한을 없앴다. 확인한 Pi 보조 코드의 J6 범위는 ±180°다. 기본 경로에서 홈 정렬이 가능하면 픽업 자세를 바꾸지 않는다. 180° 대체 픽업 후보 계산은 남아 있으나, 해당 티칭 경로의 별도 빈 집게 확인 기록 없이는 실행하지 않는다.

## 현재 확정값과 시험 범위

12월 3일 새 PICK과 NG PLACE·ABOVE를 12-01-12 및 R1 기본 로딩 파일에 저장했다. A/B 접근·놓기 좌표, 카메라 기준, 30mm/30° 추적 조건과 2.5° 도착 허용값은 유지한다. [현재 저장값과 해시](data/12-01-12/SAVE_MANIFEST.json)가 기준이다.

- [새 PICK A1~B4 시험 발췌](evidence/AB_new_PICK_20261203.jsonl): 여덟 칸 OCCUPIED와 마지막 CENTER/열린 집게 완료를 기록했다. 외부 R1 브로커 대신 시험 신호를 넣고 실제 R1Session·CAM3·Pi를 사용했다.
- [최종 NG 실물 시험](evidence/NG_final_20261203.jsonl): 새 PICK으로 집어 최신 NG PLACE에 내려놓고 CENTER 정지를 확인했으며 작업자가 채택했다. NG 자세를 바꾸기 전의 [B1~B4→NG 시험](evidence/B_NG_20261203.jsonl)은 별도 기록이다.
- 이후 팔레트 재배치 시험에서는 A1 실제 적재 후 점유/모서리 안정 판정이 지연되어 HOLD가 있었다. 사용자 확인만으로 전체 재시험 성공 처리하지 않았다. 카메라와 팔레트 고정 후 반복 정확도와 실제 R1 MQTT 통합 시험은 남아 있다.
- 시험 시작 때 카메라 설정과 조기 비움 기준이 달라 조기 보고는 비활성화되고 기존 CENTER 대기 중 비움 보고가 사용됐다. H-011 조기 보고 실물 승인이나 25/60mm/s 다음 원판 간섭 통과로 기록하지 않는다.

NG 티칭은 별도 콘솔에서 실행한다. `r4_teach_ng_conveyor.py PLACE --profile <프로필> --file <별도 티칭 파일> --open-gripper`로 준비 확인 뒤 정지·대기열 제거·일시정지 해제와 자세 유지 확인을 거쳐 집게를 열고 관절을 푼다. 빈 집게와 정지한 벨트에서 팔·집게를 받치고 손가락을 틈에서 뺀 뒤 SUPPORTED를 입력한다. LOCK 뒤 자세 유지 확인 후 SAVE한다. ABOVE도 같은 방식으로 별도 티칭하며, 공유 값에 자동 덮어쓰지 않는다.

## 설치와 실행

팀 저장소 전체가 필요하다. 기존 [11월 26일 runtime](../field_session_2026_11_26/runtime/)을 함께 사용하며 새로운 패키지 의존성은 없다. PC는 Python 3.11, Pi worker와 티칭 코드는 Python 3.8 구문을 사용한다.

```powershell
py -3.11 -m pip install -r robot_teach/cam3_field/field_session_2026_11_26/runtime/requirements.txt
$piHost = Read-Host 'Pi SSH 별칭 또는 사용자@주소'
$piFolder = Read-Host 'Pi 안의 기존 보조 파일 폴더'
$serialDevice = Read-Host 'Pi의 로봇 직렬 장치 경로'

py -3.11 -u -B robot_teach/cam3_field/field_session_2026_12_01/run_cycle.py `
  --host $piHost --pi-folder $piFolder --serial-device $serialDevice --resume
```

Pi 폴더에는 기존 [pi_helpers](../field_session_2026_11_26/pi_helpers/)의 두 파일과 pymycobot이 준비돼 있어야 한다. SSH 비대화형 연결은 각 PC에서 설정한다. 실제 주소와 직렬 장치 경로는 커밋하지 않고 실행 인자로만 받는다.

공유 카메라 기준은 1920×1080·USB 카메라 번호 0·DSHOW·밝기 85·수동 초점 332로 저장했다. 다른 설치에서 카메라 구도가 다르면 그대로 운전하지 않는다. 카메라 번호·백엔드는 `--camera`·`--backend`로 지정할 수 있으나 저장된 기준 메타데이터와도 일치해야 한다.

## 키

| 키 | 동작 |
|---|---|
| `G` | CENTER·열린 빈 집게와 최신 팔레트 상태를 확인한 뒤 시작 |
| `C` | 인식 가능한 PICK/놓기 자세이면 해당 ABOVE로 먼저 후퇴하고 CENTER로 복귀한 뒤 집게를 완전히 열기. 자동 이송 중에는 차단 |
| `R` | 기존 연결과 카메라를 정리한 뒤 다시 열고 연속된 점유 칸 다음부터 재개. 알 수 없는 칸이나 중간이 빈 점유 배열에서는 대기 |
| `O` (R1 창) | 조기 받침 비움 보고 ON/OFF. 정상 CENTER·열린 빈 집게·최신 상태 확인 후 대기 중일 때만 전환. 이송·복구 중 차단 |
| `Q` / `Esc` | 정지 및 창 종료 |

`--resume`은 A/B의 연속된 점유 칸을 확인하고 다음 빈 칸부터 시작한다. 티칭값을 지우지 않는다. 다음 장을 올리기 전에는 CENTER 복귀를 확인하고 손을 작업 범위 밖으로 뺀다. `C`는 마지막에 집게를 여는 명령이므로 물체가 물려 있을 때는 떨어질 물체를 먼저 처리해야 한다.

영상 취득과 생존 신호는 별도 스레드로 처리한다. 픽업/적재 이동 중에는 팔이 가린 팔레트를 반복 판정하지 않고, 적재 후 CENTER 복귀 이벤트 뒤 새 영상으로 점유를 확인한다. 영상·연결 인터록과 SDK 도착 확인은 유지한다.

실행 로그와 별도 경로 확인 기록은 Git 제외 `local_data/r4_120112/`에 남긴다. 단독 시험본의 로컬 상태를 R1의 예약·명령 완료로 전달하지 않는다. R1 연동은 아래의 별도 실행 경로를 사용한다.

## R1 연동 실행

`r1_trial --field-session`의 기본 설정은 이제 `field_session_2026_11_26/runtime/r4_pallets_ab_120112.json`이다. 이 파일이 이 폴더의 `data/12-01-12` PICK·A/B·카메라 기준과 오늘 시험 기록에 묶인 경로 확인 파일을 읽는다. NG PLACE/ABOVE는 아래 최종 확정값을 기존 runtime에서 읽으며, 구멍 두 개 십자선도 유지한다. 카메라 번호는 선택한 기준 파일에서 읽으며, 읽은 각 티칭·카메라 파일의 전체 경로를 로그에 출력한다.

```powershell
py -3.11 -m robot_teach.cam3_field.r1_trial --field-session

# 현장 접속값을 입력한 뒤 같은 설정으로 점검 → 실행
$mqttHost = Read-Host '현장 브로커 주소'
$r1Link = @('--mqtt-host', $mqttHost, '--host', $piHost, '--pi-folder', $piFolder, '--serial-device', $serialDevice)
py -3.11 -m robot_teach.cam3_field.r1_trial --field-session --network @r1Link
py -3.11 -m robot_teach.cam3_field.r1_trial --field-session --live @r1Link
```

단독 CAM3 창이 열려 있으면 Q로 종료한 뒤 R1 창을 연다. 같은 기본값으로 실행하는 `run_r1.py`도 제공한다. R1 창의 `G`는 수신 준비, `C`는 인식된 ABOVE를 거쳐 CENTER 복귀 후 집게 열림, `R`은 R1 연결 재준비다. C/R은 진행 중인 이송을 끊어 새 이송을 만들지 않는다. R은 기존 실패 요청·중복 응답 기록을 유지하고 새 번호의 R1 요청을 기다린다. R4가 임의로 다음 칸을 예약하거나 실패 작업을 다시 실행하지 않는다.

NG는 Pi가 집기와 PICK ABOVE 도착을 확인하면 받침 비움을 5초 기다리지 않고 `ng_place`를 한 번 보낸다. 그리퍼를 연 뒤 `RELEASED`, 저장된 NG ABOVE에 실제 도착한 뒤 `CLEAR_AUX`, CENTER 복귀·정지 확인 뒤 `DONE`을 기존 작업 번호로 보낸다. CLEAR_AUX 후에도 복귀 중에는 busy와 작업 ID를 유지한다. [이탈 자세 확인·구현·시험 범위](evidence/NG_CLEAR_AUX_ABOVE_20261210.md)를 참조한다. 실제 받침 비움의 `STATION_EMPTY` 보고는 최신 영상 판정을 유지하므로, 가렸다고 비었다고 보내지 않는다.

오늘 실물 시험 시작 시 팔레트 위치의 상대 오프셋을 R1 설정에 고정 저장했다. R1을 다시 켜도 이 기준을 재등록하지 않고, 이후 팔레트 이동·회전 차이를 계산한다. 이동 중 가려진 팔레트 반복 판정을 쉬고 CENTER 복귀 후 새 영상에서 적재를 확인한다. NG 새 흐름과 C/R의 R1 메시지 순서는 가짜 R1·Pi로 검사했고, 이 변경 후 실물 R1 통합 재시험은 아직 하지 않았다.

## NG 티칭 최종 확정

NG의 최종 PLACE·ABOVE는 [저장 묶음](data/12-01-12/r4_ng_conveyor_teaching.json)에 보관한다. R1의 실제 로딩 파일은 [기존 runtime의 NG 파일](../field_session_2026_11_26/runtime/r4_ng_conveyor_teaching.json)이며 두 파일의 내용은 같다. [매니페스트](data/12-01-12/SAVE_MANIFEST.json)의 NG 항목과 해시로 대조할 수 있다. `r1_trial --field-session --live`를 새로 실행하면 이 NG 값을 읽는다.

단독 실물 시험에서 고정 PICK으로 한 장을 집어 NG에 놓고 CENTER 복귀·정지를 확인했으며, 작업자가 원래 위치를 최종 선택했다. 이동 65·내려놓기 50·픽업/집게 40을 사용했다. [최종 원시 이벤트 로그](evidence/NG_original_20261202_175749.jsonl)와 [작업자 확인](evidence/operator_confirmation_NG_20261202.json)을 보관한다. 이 시험에는 실제 R1 MQTT 신호 수신의 검증이 포함되지 않는다.

A/B 놓기·접근 좌표와 카메라 기준은 유지하고, PICK·NG는 12월 3일 확정값으로 갱신했다. 새 팔레트 티칭·PLACE 높이 조정·NG 미세 이동 시험값은 적용하지 않았다. 변경 전 NG 값은 `data/12-01-12/history/before_NG_reteach_20261201/`에 보관한다.

## 이송 중 받침 비움 판정 · H-011 현장 수정

**조기 받침 비움 보고는 기본 OFF**다. 기본 실행에서는 기존 CENTER 복귀 후 비움 보고를 유지한다. R1 창에서 정상 CENTER·열린 빈 집게가 확인된 대기 상태에 `O`를 누르면 ON/OFF를 전환하고 화면의 `O: early tray EMPTY ON/OFF`로 현재 선택을 표시한다. 이송·복구·상태 미확인 중에는 전환하지 않으며 키는 로봇 이동을 보내지 않는다. 프로그램을 기본 명령으로 다시 실행하면 OFF로 시작한다. 시험 목적의 `--field-session --early-station-empty` 실행 인자로도 명시적으로 켤 수 있다. 카메라 기준 파일이 없거나 번호·백엔드·해상도·PICK ROI가 다르면 켜지지 않는다. 초점·하드웨어 밝기 속성값 차이는 진단만 남기고 O를 허용하며 실제 영상 비움 검사는 유지한다.

조기 보고를 명시적으로 켠 R1 실행본은 픽업/적재 중에도 받침 ROI만 별도로 판정한다. Pi의 파지·들어 올림 이벤트 이후에 촬영한 새 영상 3장에서 받침 전체가 빈 기준과 일치하면 기존 STATION_EMPTY를 약 2초 간격으로 보고한다. 가림·새 원판·오래된 영상이면 비움 보고만 보류하고 정상 이송은 계속한다. busy/activeCmdId 및 기존 RELEASED/CLEAR_AUX/DONE 순서는 유지한다. 다음 원판의 번호·도착 보고는 기존 CENTER 대기 상태에서 확인하며, 비움 보고를 이송 완료로 취급하지 않는다.

runtime/r4_station_clearance.npz는 팔에 가리지 않은 빈 받침 기준이다. 카메라 번호·백엔드·해상도·PICK ROI는 저장 기준과 일치해야 한다. 수동 초점·하드웨어 밝기 속성값 차이만으로 O를 막지는 않는다. 구조 기준이 다르거나 기준 파일이 없으면 기존 CENTER 대기 중 비움 보고를 유지한다. 화면 소프트웨어 밝기와 카메라 하드웨어 밝기는 서로 다르다. 시작 로그의 R1_STATION_CLEARANCE(기준 유효 여부)와 R1_EARLY_STATION_EMPTY(ON/OFF)를 함께 확인한다. 다음 한 장 운전 시험은 기본 OFF로 진행한다.

오늘 NG 기록 영상 재생에서는 CENTER 약 7.36초 전 비움 확인 후 반복 보고 후보가 나왔고, 복귀 중 다시 가리면 보류했다. A1 기록 영상에서는 복귀 전 비움 보고 후보가 없었다. 새 코드의 실제 MQTT 발행·다음 원판 25/60mm/s 진입 간섭과 다른 적재 칸은 아직 실물 연동 확인 전이다. H-011 보고 코드는 티칭·속도·도착 허용값을 바꾸지 않는다. 현재 PICK·NG 저장값은 별도 재티칭으로 갱신했다.

## 티칭

`teach_pick.py`는 PICK/PICK_ABOVE, `teach_pallet.py`는 A1~A4 PLACE/ABOVE를 Pi에서 별도 저장하는 보조 스크립트다. Pi 폴더에 복사해 `python3 -B -u teach_pick.py PICK --serial-device <현장 장치 경로> --file <티칭 JSON>`처럼 실행한다. 빈 집게·정지한 벨트에서 팔을 받치고 `SUPPORTED → LOCK → SAVE → REPLACE` 순서로 진행한다. 새 티칭은 자동으로 공유 프로필에 덮어쓰지 않는다. 측정값과 경로를 확인한 뒤 별도 반영한다.

## 확인한 것과 남은 일

- 실물: 최신 PICK 빈 집게 속도 40 왕복, CENTER 정지, C 복귀·집게 열림. A1~A4·B1은 완료·점유 이벤트를 확인했고 B2~B4는 사용자 실물 확인을 받아 **A/B 8칸 적재 확인 완료**로 기록했다. 근거는 [성공 단계 발췌](evidence/)와 [사용자 확인](evidence/operator_confirmation_B2_B4.json)이다. 발췌 파일은 전체 원시 로그가 아니다.
- 계산/가짜 장치: 360개 홈 각도×8칸, 회복 경로 선택·J6 유지·CENTER 도착 후 집게 열림, 알 수 없는 자세의 복귀 차단을 확인했다. 이는 실제 모든 홈 각도에서의 간섭 시험을 뜻하지 않는다.
- 남은 일: 위치·홈 각도 오차의 정량 측정, 회전 중심 보정, 팔레트 재배치 후 정확도 반복 확인, R 재개 동작의 실물 반복 확인, 최신 프로필로 실제 R1·MQTT·로봇을 함께 구동하는 통합 시험. 기존 11월 경로 확인 파일은 유지하고, 오늘 실행/점유 이벤트와 사용자 확인에 근거한 새 경로 확인 파일을 별도로 추가했다. NG는 기존 실행본에 보존돼 있으며 이번 A/B 단독 창에는 추가하지 않았다.

현장 실물 기록은 오늘 작업 스크립트의 결과이며, 공유용 상대 경로·접속 인자 포장 후에는 장비 없는 검사만 재실행했다.

## 장비 없는 검사

```powershell
py -3.11 -m unittest discover -s robot_teach/cam3_field/field_session_2026_12_01/tests -v
py -3.11 robot_teach/cam3_field/field_session_2026_12_01/run_cycle.py --help
```

## 실패 복구 결과와 진단

같은 실패 이송의 비움은 새 빈 칸 영상 3장을 확인한 뒤 EMPTY를 한 번만 보고한다. 저장된 emptySeen 표식은 재실행 뒤 자동 반복을 막고 옛 PICK_OK 재이송도 차단한다. 가림 때 UNKNOWN을 같은 복구 ID로 반복 보내지 않으며 실시간 SLOT_STATE와 STATION_EMPTY는 별개로 유지한다.

R1 시작 출력 R4_DIAGNOSTICS에 실행별 local_data/r4_diagnostics/JSONL 경로가 표시된다. 상태 응답·번호 매칭 거절·250ms 이상 비전 처리 지연·오류 종료를 기록한다. 기록은 실행당 10MB로 제한되고 저장 실패가 이송 판단을 바꾸지 않는다. [R4-08·R4-09 원인 점검과 남은 시험](../../docs/2026-12-04_R4-08_R4-09_점검.md)을 참고한다. 당시 오후 원본 로그 대조와 실제 R1/WPF·OK/NG 3장 시험은 아직 완료하지 않았다.

## R4-08 상태 통신과 집기 전 재확인

R1 최종 실행본의 STATE? 응답은 영상·로봇 IO와 분리한다. 원본 프레임/제어 루프가 1초 넘게 갱신되지 않거나 카메라/비전 오류가 나면 healthy:false·ready:false와 reason을 응답하고 새 이송을 시작하지 않는다. 카메라 오류로 프로그램과 MQTT를 즉시 닫지 않으며, 프레임이 복구돼도 자동으로 재운전하지 않는다. MQTT는 1~5초 간격으로 자동 재접속하고 현재 STATE를 다시 발행한다. 연결 변경 후 현장을 확인하고 R로 재준비한다.

STATION_ARRIVED는 최신 프레임에서 안정된 번호·중심이 확인되면 보낸다. 홈 각도가 미판독이어도 도착을 막지 않으며 기존 angleDeg는 null일 수 있다. 같은 arrivalId의 PICK 요청 직전 일시 미판독이면 ACK 후 최대 1초 동안 새 영상으로 재확인한다. 공통 조건은 최신 영상·같은 번호·중심이며 PICK_OK만 홈 각도를 추가로 요구한다. PICK_NG는 각도를 요구하지 않는다. 기존 CENTER/목표 조건까지 통과하면 한 번 집고, 실패 시 로봇 이동 없이 ERR로 끝낸다. 대기 중 busy/activeCmdId는 요청을 유지하고 C/R/O는 차단한다.

[당시 로그 유무·수정 경로·재현 시험·실물 확인 범위](../../docs/2026-12-04_R4-08_R4-09_점검.md)가 기준이다. LWT는 합의 전이라 추가하지 않았다. R1은 기존 STATE 필드를 계속 읽을 수 있고 새 reason을 화면에 표시할지는 별도 확인 사항이다.


## R1 재시작 뒤 옛 팔레트 복구 기록 현장 대처

복구 기록은 메모리만이 아니라 **실행 저장소 루트/local_data/r4_slot_recovery/<SHA256>.json**에 저장한다. `RecoveryStore.for_line`이 A/B config의 절대 경로·브로커 호스트(소문자)·정수 포트의 JSON을 SHA256으로 묶어 파일을 선택한다. JSON은 schema/cmdId/slot/emptySeen을 담는다. R4 재시작으로 없어지지 않으며 emptySeen=false인 옛 A1 기록은 새 PICK_NG도 거절한다. 아래는 자동 삭제가 아닌 현장 담당자의 수동 보관 절차다. 티칭 파일은 건드리지 않는다.

1. R1 운전을 중지하고 R4 프로그램도 종료한다. 벨트를 정지하고 로봇·원판을 안전하게 정리한다. 옛 이송의 실제 원판 위치와 대상 칸을 확인하고, R1/WPF/MES의 옛 예약·제거 처리가 끝났는지 담당자와 확인한다. 미확인 상태에서는 기록을 옮기지 않는다.
2. 실제 R4를 실행한 **동일 저장소 루트**의 PowerShell에서 아래를 실행한다. 실행 때 출력된 R1_CONFIG 및 동일 브로커·포트를 입력한다. 다른 사본의 local_data나 전체 폴더를 지우지 않는다.

```powershell
$runtimePath = (Resolve-Path 'robot_teach/cam3_field/field_session_2026_11_26/runtime').Path
$configPath = (Resolve-Path (Read-Host '실행 때 출력된 R1_CONFIG 전체 경로')).Path
$brokerHost = Read-Host '실행 때 사용한 MQTT 호스트'
$brokerPort = [int](Read-Host '실행 때 사용한 MQTT 포트')
$recordPath = & py -3.11 -c "import sys;sys.path.insert(0,sys.argv[1]);from r4_slot_recovery import RecoveryStore;print(RecoveryStore.for_line(sys.argv[2],sys.argv[3],int(sys.argv[4])).path)" $runtimePath $configPath $brokerHost $brokerPort
if ($LASTEXITCODE -ne 0) { throw '복구 경로 계산 실패. 중단' }
$recordPath = [IO.Path]::GetFullPath($recordPath.Trim())
$recordRoot = [IO.Path]::GetFullPath((Join-Path (Get-Location).Path 'local_data/r4_slot_recovery'))
if ([IO.Path]::GetDirectoryName($recordPath) -ne $recordRoot) { throw '실행 저장소가 다름. 중단' }
if (-not (Test-Path -LiteralPath $recordPath -PathType Leaf)) { throw '해당 연결의 복구 기록 없음. 중단' }
$recordText = Get-Content -LiteralPath $recordPath -Raw -Encoding UTF8
$recordText
$oldRecord = $recordText | ConvertFrom-Json
if ($oldRecord.schema -ne 1 -or [string]::IsNullOrWhiteSpace($oldRecord.cmdId)) { throw '기록 형식 확인 필요. 중단' }
$confirmation = Read-Host '현물·R1 옛 이송 정리 확인 후 위 cmdId를 그대로 입력 (취소는 Enter)'
if ($confirmation -cne $oldRecord.cmdId) { throw '확인 불일치. 기록 유지' }
$archivePath = Join-Path $recordRoot ('archive/' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
New-Item -ItemType Directory -Path $archivePath -ErrorAction Stop | Out-Null
Move-Item -LiteralPath $recordPath -Destination $archivePath -ErrorAction Stop
Write-Host "수동 보관 완료: $archivePath"
```

3. 이동된 JSON을 보존한다. 이 작업은 R1에 EMPTY나 DONE을 보내지 않는다. 현물과 R1의 옛 이송 정리를 재확인한 뒤 R4를 실행하고 CENTER·열린 빈 집게·현재 받침/팔레트 상태를 확인해 G로 준비한다. 같은 옛 PICK을 다시 보내지 않는다. 해결되지 않으면 보관 파일을 임의로 복원하거나 신규 이송하지 말고 담당자에게 확인한다.

정식 옛 이송 종료/조회 경로는 **R1 R1-22(#119)와 협의 필요**다. 이번 수정에서는 자동 삭제·새 메시지·예약 해제 동작을 추가하지 않았다. 위 현장 보관 명령은 실물 상태에 영향을 줄 수 있어 이번 모의 시험에서 실행하지 않았다.

## 이전 이송 결과 조회

RESULT?의 응답·원장 위치·재시작 처리와 시험 범위는 [RESULT 조회 안내](../../docs/2026-12-05_RESULT_조회.md)를 따른다. 기존 실패 복구 파일·티칭은 유지한다.
