# 플로터 USB 드라이버 설치

> 상태: 참고 · 담당: R5 조영준 · 최종 수정: 2026-11-23

Windows에서 플로터를 USB로 연결했을 때 장치 관리자의 **포트(COM 및 LPT)**에 Silicon Labs CP210x 장치와 COM 번호가 보이면 그 번호를 CAM2 프로그램의 플로터 포트에 입력한다.

COM 포트가 나오지 않는 경우에는 아래 순서로 설치한다.

1. Silicon Labs 페이지의 **Downloads**에서 **CP210x Universal Windows Driver**를 다운로드한다. [Silicon Labs 공식 다운로드](https://www.silabs.com/software-and-tools/usb-to-uart-bridge-vcp-drivers?tab=downloads)
2. ZIP의 압축을 푼다. 탐색기에서 `silabser.inf`를 마우스 오른쪽 버튼으로 눌러 **설치**를 선택한다. Windows 11에서 설치 메뉴가 접혀 있으면 **더 많은 옵션 표시**를 누른다.
3. 플로터를 데이터 전송이 가능한 USB-C 케이블로 연결한다. 장치 관리자의 **포트(COM 및 LPT)**에서 Silicon Labs CP210x 장치 옆에 표시되는 COM 번호를 확인한다.
4. CAM2에서 **실제 장치**를 선택하고 확인한 번호를 입력한 뒤 **플로터 연결**을 누른다.
