# 공통 메시지 규격

> 상태: 기준 · 담당: R1 우지훈 · 최종 수정: 2026-11-17

최근 진행: 2026-11-17 → [docs/진행기록.md](docs/진행기록.md)

담당은 R1 우지훈입니다. R1과 WPF가 주고받는 MQTT 메시지의 토픽, JSON 본문, 응답 의미를 여기에서 확인합니다.

- [메시지 규격과 MQTTX 시험 방법](messages/README.md)에서 운전 시작, 상태 표시, 명령 결과 조회에 사용하는 형식을 확인합니다.
- [MQTT JSON 예제](messages/r1-r7-mqtt-examples.json)는 MQTTX에서 복사해 쓸 수 있습니다.
- [C# 공유 프로젝트](dotnet/README.md)는 R1과 WPF의 .NET 8 메시지 타입과 JSON 옵션을 제공합니다.

현재 R1·WPF용 공통 타입과 메시지 예제를 제공합니다. R2 USB 시리얼과 R3~R6 장치 메시지는 담당 프로그램과 대조해 추가할 항목입니다. 실제 연결 상태의 화면 반영 여부는 각 프로그램의 현재 상태와 구분합니다.

[7단계 신호표 v0.3](../docs/7단계_신호표_v0.3.md) · [WPF 데이터 목록 v0.2](../wpf_hmi/docs/WPF_데이터목록_v0.2.md) · [R1 개발 기록](../line_controller/README.md)
