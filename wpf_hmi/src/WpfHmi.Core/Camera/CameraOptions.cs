namespace WpfHmi.Core.Camera;

/// <summary>
/// ① 운전 화면 카메라 영상 (appsettings "Camera"). 각 카메라 프로그램(R3 CAM1·R5 CAM2·R4 CAM3)이 --stream-port로 켠 MJPEG 주소.
/// 주소는 미정 / 현장에서 정함 → appsettings.Local.json(git 제외) 또는 실행 인자 --Camera:Cam1Url=... 비어 있으면 "영상 연결 전".
/// </summary>
public sealed class CameraOptions
{
    public const string Section = "Camera";

    public string Cam1Url { get; set; } = "";
    public string Cam2Url { get; set; } = "";
    public string Cam3Url { get; set; } = "";

    /// <summary>이만큼 새 장면이 없으면 "영상 끊김" 후 다시 연결.</summary>
    public double StaleSec { get; set; } = 3;

    /// <summary>끊긴 뒤 다시 연결할 때까지.</summary>
    public double ReconnectSec { get; set; } = 5;

    /// <summary>
    /// ② 웨이퍼 맵 CAM1 판정 사진 폴더 (H-023, R3가 &lt;inspectionId&gt;.jpg 저장). 선택 — 비면 실행 폴더에서 위로 올라가며
    /// captures\cam1-inspections를 찾음 (<see cref="WpfHmi.Core.Mes.Cam1Photos.ResolveDir"/>).
    /// </summary>
    public string Cam1PhotoDir { get; set; } = "";

    public string UrlFor(string? cam) => cam switch
    {
        "CAM1" => Cam1Url,
        "CAM2" => Cam2Url,
        "CAM3" => Cam3Url,
        _ => "",
    };
}
