# 공통 메시지 규격

담당은 R1 우지훈입니다. R1과 WPF가 주고받는 MQTT 메시지의 토픽, JSON 본문, 응답 의미를 여기에서 확인합니다.

- [메시지 규격과 MQTTX 시험 방법](messages/README.md)에서 운전 시작, 상태 표시, 명령 결과 조회에 사용하는 형식을 확인합니다.
- [MQTT JSON 예제](messages/r1-r7-mqtt-examples.json)는 MQTTX에서 복사해 쓸 수 있습니다.
- [C# 공유 프로젝트](dotnet/README.md)는 R1과 WPF의 .NET 8 메시지 타입과 JSON 옵션을 제공합니다.

2026-11-17 기준 R1의 운전 시작 응답과 연결 상태 발행을 검증했습니다. 팀 브로커에서 확인한 항목과 R7 화면에 연결할 항목은 [R1 개발 기록](../line_controller/README.md#2026-11-17-wpf-v02-연동)에 있습니다. R2 USB 시리얼과 R3~R6 장비 메시지는 담당 프로그램과 대조한 뒤 이 폴더에 추가합니다.

[7단계 신호표 v0.3](../docs/7단계_신호표_v0.3.md) · [WPF 데이터 목록 v0.2](../wpf_hmi/docs/WPF_데이터목록_v0.2.md) · [R1 개발 기록](../line_controller/README.md)
