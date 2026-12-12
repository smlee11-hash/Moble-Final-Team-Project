using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WpfHmi.Core.Camera;
using WpfHmi.Core.Mes;

namespace WpfHmi.App.Infrastructure;

/// <summary>H-023: CAM1 판정 사진 읽기. 없거나 깨졌으면 null.</summary>
public interface IInspectionPhotoLoader
{
    Task<ImageSource?> LoadAsync(string inspectionId);
}

/// <summary>
/// 사진 폴더(<see cref="Cam1Photos"/>)에서 &lt;inspectionId&gt;.jpg를 UI 스레드 밖에서 읽는다.
/// BitmapCacheOption.OnLoad로 다 읽은 뒤 파일을 닫음 → R3가 같은 파일을 바꾸거나 지워도 잠기지 않음. Freeze해서 UI 스레드로 넘김.
/// </summary>
public sealed class InspectionPhotoLoader : IInspectionPhotoLoader
{
    private readonly ILogger _log;

    public InspectionPhotoLoader(string? dir, ILogger? log = null)
    {
        Dir = dir;
        _log = log ?? NullLogger.Instance;
    }

    public InspectionPhotoLoader(IOptions<CameraOptions> options, ILogger<InspectionPhotoLoader> log)
        : this(Cam1Photos.ResolveDir(options.Value.Cam1PhotoDir, AppContext.BaseDirectory), log)
        => _log.LogInformation("CAM1 판정 사진 폴더: {Dir}", Dir ?? "(못 찾음)");

    /// <summary>사진 폴더 (못 찾으면 null).</summary>
    public string? Dir { get; }

    public Task<ImageSource?> LoadAsync(string inspectionId)
    {
        var path = Cam1Photos.PathFor(Dir, inspectionId);
        return path is null ? Task.FromResult<ImageSource?>(null) : Task.Run(() => Decode(path, inspectionId));
    }

    private ImageSource? Decode(string path, string inspectionId)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.StreamSource = fs;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or InvalidOperationException
                                      or System.Runtime.InteropServices.COMException or FileFormatException)
        {
            _log.LogWarning("CAM1 판정 사진을 읽지 못함 · {Id} · {Error}", inspectionId, e.Message);
            return null;
        }
    }
}
