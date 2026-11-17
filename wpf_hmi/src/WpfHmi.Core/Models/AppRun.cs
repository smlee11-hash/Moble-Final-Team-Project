namespace WpfHmi.Core.Models;

/// <summary>
/// 이번 실행을 구분하는 무작위 4자 (켤 때 한 번 정함).
/// 명령 번호 <c>W{날짜}T{시각}-{Id}-{순번}</c>와 MQTT 클라이언트 ID <c>wpf-hmi-{Id}</c>에 같이 쓴다
/// → 같은 초에 WPF가 여러 대 켜져도 겹치지 않음 (R1 11-16·11-17).
/// </summary>
public static class AppRun
{
    public static string Id { get; } = Random.Shared.Next(0x10000).ToString("x4");
}
