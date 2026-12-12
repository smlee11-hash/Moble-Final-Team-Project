using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WpfHmi.Core.Camera;

namespace WpfHmi.App.ViewModels;

public sealed partial class CameraPreviewViewModel : ObservableObject
{
    private readonly CameraFeed? _cameraFeed;
    private bool _visible;

    public CameraPreviewViewModel(CameraFeed? cameraFeed)
    {
        _cameraFeed = cameraFeed;
        if (_cameraFeed is not null)
        {
            _cameraFeed.Changed += OnCameraChanged;
            _cameraFeed.FrameShown += OnCameraChanged;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraCaption), nameof(CameraTodo), nameof(IsCam1), nameof(IsCam2), nameof(IsCam3))]
    private string _camera = "CAM1";

    public bool IsCam1 => Camera == "CAM1";
    public bool IsCam2 => Camera == "CAM2";
    public bool IsCam3 => Camera == "CAM3";

    /// <summary>카메라 담당 고정 (v0.3 약속 ②): CAM1 R3, CAM2 R5, CAM3 R4.</summary>
    public string CameraCaption => Camera switch
    {
        "CAM1" => "검사 · R3",
        "CAM2" => "마킹 위치 · R5",
        _ => "받침·팔레트 · R4",
    };

    /// <summary>영상이 없을 때 가운데 작은 글 (주소가 없을 때 설정 안내).</summary>
    public string CameraTodo => _cameraFeed?.State is CameraLinkState.Connecting or CameraLinkState.Live or CameraLinkState.Stale
        ? ""
        : $"주소 미정 / 담당 {CameraOwner} 확인 — Camera:{CameraKey}Url";

    private string CameraKey => Camera switch { "CAM1" => "Cam1", "CAM2" => "Cam2", _ => "Cam3" };
    private string CameraOwner => Camera switch { "CAM1" => "R3", "CAM2" => "R5", _ => "R4" };

    /// <summary>오른쪽 아래 상태 ("● 영상 수신" / "영상 끊김 · 마지막 hh:mm:ss" / "영상 연결 전").</summary>
    public string CameraStatus => _cameraFeed?.StatusText is { Length: > 0 } t ? t : "영상 연결 전";

    /// <summary>보일 최신 JPEG (없으면 null → 카메라 모양 + 안내).</summary>
    public byte[]? CameraJpeg => _cameraFeed?.Latest;

    public bool CameraHasVideo => CameraJpeg is not null;
    public bool CameraNoVideo => !CameraHasVideo;

    /// <summary>영상 끊김이면 마지막 장면 위에 노란 띠.</summary>
    public bool CameraStale => _cameraFeed?.State == CameraLinkState.Stale && CameraHasVideo;

    [RelayCommand]
    private void SelectCamera(string cam) => Camera = cam;

    // ---------- 크게 보기 (수동 점검 영상 클릭) ----------
    // 같은 VM·같은 CameraFeed를 셸 창 위 덮개에 그대로 보여 줌 → 새 연결을 열지 않음 (R3·R4·R5 송출은 접속 2명 제한)

    /// <summary>크게 보기 열림. 닫아도 고른 카메라·연결은 그대로.</summary>
    [ObservableProperty] private bool _isEnlarged;

    [RelayCommand]
    private void OpenEnlarged() => IsEnlarged = true;

    /// <summary>[닫기]·Esc. 카메라 화면(운전·수동 점검)을 떠나도 닫음.</summary>
    [RelayCommand]
    private void CloseEnlarged() => IsEnlarged = false;

    partial void OnCameraChanged(string value) => UpdateCameraLink();

    public void SetVisible(bool visible)
    {
        if (_visible == visible) return;
        _visible = visible;
        UpdateCameraLink();
    }

    private void UpdateCameraLink()
    {
        _cameraFeed?.Show(_visible ? Camera : null);
        OnCameraChanged();
    }

    private void OnCameraChanged()
    {
        OnPropertyChanged(nameof(CameraJpeg));
        OnPropertyChanged(nameof(CameraHasVideo));
        OnPropertyChanged(nameof(CameraNoVideo));
        OnPropertyChanged(nameof(CameraStatus));
        OnPropertyChanged(nameof(CameraStale));
        OnPropertyChanged(nameof(CameraTodo));
    }
}
