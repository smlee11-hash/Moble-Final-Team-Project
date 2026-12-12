namespace WpfHmi.Core.Mes;

/// <summary>
/// H-023: CAM1 판정 사진 위치. R3가 자동 검사마다 &lt;inspectionId&gt;.jpg를 저장한다 (회신_R3: 기본 = 팀 저장소 루트의 captures\cam1-inspections\).
/// WPF는 같은 현장 PC에서 이 폴더를 읽기만 한다.
/// </summary>
public static class Cam1Photos
{
    /// <summary>R3 기본 폴더 (저장소 루트 기준).</summary>
    public static readonly string DefaultRelativeDir = Path.Combine("captures", "cam1-inspections");

    /// <summary>
    /// 사진 폴더. 설정값(Camera:Cam1PhotoDir)이 있으면 그대로(아직 없어도 — R3가 나중에 만들 수 있음),
    /// 없으면 startDir(실행 폴더)부터 위로 올라가며 captures\cam1-inspections가 있는 곳. 못 찾으면 null.
    /// </summary>
    public static string? ResolveDir(string? configured, string startDir)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured.Trim());
        for (var dir = new DirectoryInfo(startDir); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, DefaultRelativeDir);
            if (Directory.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>검사 ID → 사진 경로. 폴더가 없거나 ID에 경로 문자(\ / .. 등)가 있으면 null.</summary>
    public static string? PathFor(string? dir, string? inspectionId)
    {
        if (dir is null || string.IsNullOrWhiteSpace(inspectionId)) return null;
        var id = inspectionId.Trim();
        if (id.Contains("..") || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.IndexOfAny(['/', '\\', ':']) >= 0) return null;
        return Path.Combine(dir, id + ".jpg");
    }
}
