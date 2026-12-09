# 11월 26일 CAM3 A/B·NG 현장 실행본

> 상태: 참고 · 담당: R4 김상원 · 최종 수정: 2026-11-27

현재 노트북에서 확인한 실행 코드·티칭 각도·카메라 기준·칸별 최종 시험 결과입니다. 기존 상위 cam3_field의 R1 연동 코드와 분리해 보관합니다. [작업 보고](../../docs/2026-11-26_R4_CAM3_AB_NG_현장완료보고.md), [최종 각도](FINAL_JOINTS.md)를 먼저 확인합니다.

## 실행

Windows x64 Python 3.11에서 이 폴더로 이동합니다. Pi에는 pymycobot과 numpy가 필요하며 pi_helpers/의 두 파일을 같은 작업 폴더에 설치합니다. SSH 별칭 r4-pi는 각 PC에서 설정합니다. 실제 설치 경로는 --pi-folder로 지정할 수 있습니다.

```powershell
py -3.11 -m pip install -r runtime/requirements.txt
cd runtime
py -3.11 r4_auto_cycle_pallet.py --pallets AB --live --host r4-pi --camera 1 --backend DSHOW --brightness 85
```

WPF 운전 화면에 CAM3 영상을 보내려면 실행 명령(`r1_trial --field-session --live …` 포함) 뒤에 `--stream-port <포트>`를 붙입니다(기본 꺼짐, 포트는 단톡에서 정함, [현장 절차](../../../wpf_hmi/docs/카메라_영상_현장절차.md)). 인코딩은 별도 스레드라 R1_TICK·PALLET_VISION 주기는 그대로입니다(`tests/test_r4_stream.py`).

실행하면 대기 상태이며 자동으로 움직이지 않습니다. A ONLY/B ONLY/A→B를 선택하고 N/NEXT로 한 장씩 실행합니다. Q로 중단합니다. NG는 한 번 눌러 감지부터 배출·복귀까지 수행합니다. RESET은 진행만 초기화하며 저장된 티칭은 유지합니다.

단일 칸 시험은 runtime과 같은 SSH 환경을 준비한 뒤 `py -3.11 tools/show_one_pallet_cycle.py A1`처럼 실행합니다. A1~A4/B1~B4를 지정할 수 있습니다. 빈 대상 칸과 받침의 웨이퍼·홈이 안정적으로 검출되면 실제로 움직이며 CENTER 복귀 후 종료합니다. 티칭값은 현재 설비 전용이므로 다른 설비에서 바로 실행하지 않습니다.

## 현재 범위

8개 칸 최종 실물 사이클과 CENTER 복귀, A/B 모드·NG·저장·상대 팔레트 보정과 J6 홈 방향 정렬을 구현했습니다. 로봇 속도는 이동 65/놓기 50/픽업 40입니다. 영상이 새로 들어오지 않으면 연결 유지 신호도 멈춥니다.

회전 중심/TCP 보정과 임의 홈 각도에서의 적재 정확도는 미완료입니다. 새 통합 연결 유지 루프의 실제 연속 운전과 R1/컨베이어/AGV 전체 통합은 추가 시험 대상입니다. 자세한 오류·한계는 작업 보고에 기록했습니다.

archive/는 날짜별 원본 자료를 묶은 기록이며 실행 입력이 아닙니다. 수정 전 자세를 현재 자세와 혼동하지 않습니다. MANIFEST.json은 각 파일의 출처와 SHA-256을 제공합니다.

## 11월 28일 R1 연동 시험

토요일 실물 한 장 시험은 #65에서 병합한 상위 실행본을 사용합니다. 저장소 루트에서 `python -m robot_teach.cam3_field.r4_auto_cycle_pallet --live`에 현장 Pi 연결·프로필·MQTT 옵션을 지정합니다. 자세한 인자는 [상위 실행 안내](../README.md)의 R1 실물 원판 한 장 시험 절을 따릅니다.

## 공유 이력 정리

압축 내부의 다운로드 URL, 내부 주소와 PC 절대 경로를 치환했습니다. 원본 토큰은 이전 Git 커밋에 남을 수 있으므로 발급 환경의 만료·폐기를 확인해야 합니다. 보관 실행본의 Pi 기본 폴더는 홈 기준 상대 경로이며 현장 폴더는 `--pi-folder`로 지정합니다.
