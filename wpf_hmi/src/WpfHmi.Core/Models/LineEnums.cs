namespace WpfHmi.Core.Models;

// Temporary models until R1 Contracts arrive. TODO(R1): replace via mapping layer.

/// <summary>운전 상태 — 7단계_상태기계_v0.1 1절의 7개 모드.</summary>
public enum RunState
{
    Booting,   // 시작 준비
    Running,   // 운전
    Paused,    // 일시정지
    Draining,  // 비우기
    Idle,      // 정지 가능
    Alarm,     // 알람
    EStop,     // 비상정지
}

/// <summary>조작 모드 — 상태기계에는 없음, 화면 설계 ④. TODO(R1): Contracts에 둘지 확정.</summary>
public enum ControlMode
{
    Auto,
    Manual,
}

/// <summary>알람 등급 — 신호표 0절: ■ 알람(새 작업 멈춤), ▲ 경고(기록하고 계속).</summary>
public enum AlarmLevel
{
    Warn,
    Alarm,
}

/// <summary>상태 칩 색 구분 — 평소엔 회색, 이상할 때만 색.</summary>
public enum Tone
{
    Neutral,
    Ok,
    Warn,
    Alarm,
}
