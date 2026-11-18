using CommunityToolkit.Mvvm.ComponentModel;

namespace WpfHmi.Core.Mes;

/// <summary>
/// MES 연결 상태 한 곳 (위쪽 띠 "MES ●○", 화면의 "오래됨" 글).
/// 가짜 MES는 늘 연결됨. 진짜 MES는 조회·상태 확인이 성공/실패할 때마다 HttpMesClient가 바꾼다.
/// </summary>
public sealed partial class MesStatus : ObservableObject
{
    public MesStatus(bool isHttp = false, string address = "")
    {
        IsHttp = isHttp;
        Address = address;
        Online = isHttp ? null : true;
    }

    public bool IsHttp { get; }
    public string Address { get; }

    /// <summary>null = 아직 모름(켜고 첫 조회 전), true = 마지막 조회 성공, false = 실패.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StaleText), nameof(IsOnline))]
    private bool? _online;

    /// <summary>마지막으로 성공한 시각.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StaleText))]
    private DateTime? _lastOkAt;

    /// <summary>MES 쪽 경고 (예: MES가 브로커·DB에 못 붙음). 연결은 됨.</summary>
    [ObservableProperty] private string _warning = "";

    public bool IsOnline => Online == true;

    /// <summary>화면 위 "오래됨" 글. 연결돼 있거나 아직 모르면 빈 글.</summary>
    public string StaleText => Online != false ? ""
        : LastOkAt is { } t ? $"MES 연결 안 됨 · 화면 값은 {t:HH:mm:ss} 조회 (오래됨)" : "MES 연결 안 됨 · 아직 받은 기록 없음";

    public void ReportOk(DateTime now)
    {
        LastOkAt = now;
        Online = true;
    }

    public void ReportFail() => Online = false;
}
