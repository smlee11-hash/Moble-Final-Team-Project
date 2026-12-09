using System.Globalization;
using System.Windows;
using System.Windows.Data;
using WpfHmi.Core.Models;

namespace WpfHmi.App.Shell;

/// <summary>Tone → 브러시. 칩·칸 바탕·테두리마다 쓰는 색 키가 다르다. 평소엔 회색, 이상할 때만 색.</summary>
/// <summary>카메라 JPEG 바이트 → 화면 그림 (UI 스레드, 최신 1장만 오므로 매번 새로). 깨진 장면은 null(안 보임).</summary>
public sealed class JpegImageConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
    {
        if (value is not byte[] { Length: > 0 } bytes) return null;
        try
        {
            var image = new System.Windows.Media.Imaging.BitmapImage();
            using var ms = new System.IO.MemoryStream(bytes);
            image.BeginInit();
            image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            image.StreamSource = ms;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or System.IO.IOException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class ToneBrushConverter : IValueConverter
{
    /// <summary>"chip" = 위쪽 띠 칩, "bg" = 흐름 칸·알람 요약 바탕, "border" = 테두리.</summary>
    public string Part { get; set; } = "chip";

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var tone = value is Tone t ? t : Tone.Neutral;
        var key = (Part, tone) switch
        {
            ("chip", Tone.Ok) => "B.Ok",
            ("chip", Tone.Warn) => "B.Warn",
            ("chip", Tone.Alarm) => "B.Ng",
            ("chip", _) => "B.Chip",
            ("bg", Tone.Warn) => "B.WarnBg",
            ("bg", Tone.Alarm) => "B.AlarmBg",
            ("bg", _) => "B.Panel",
            ("border", Tone.Warn) => "B.Warn",
            ("border", Tone.Alarm) => "B.Ng",
            ("border", _) => "B.Border",
            ("fg", Tone.Ok) => "B.Ok",
            ("fg", Tone.Warn) => "B.WarnText",
            ("fg", Tone.Alarm) => "B.Ng",
            ("fg", _) => "B.Text",
            ("cellbg", Tone.Ok) => "B.OkBg",
            ("cellbg", Tone.Alarm) => "B.NgBg",
            ("cellbg", _) => "B.Panel",
            ("cellborder", Tone.Ok) => "B.Ok",
            ("cellborder", Tone.Alarm) => "B.Ng",
            ("cellborder", _) => "B.Border",
            _ => "B.Panel",
        };
        return Application.Current.FindResource(key);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>검사 결과 → 원판 동그라미 테두리 (검사 전 검정 · OK 초록 · NG 주황빨강 · 판정 불가 회색).</summary>
public sealed class ResultBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => Application.Current.FindResource(value switch
        {
            InspectResult.Ok => "B.Ok",
            InspectResult.Ng => "B.Ng",
            InspectResult.Unknown => "B.Off",
            _ => "B.Text",
        });

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>검사 결과 → 원판 동그라미 안쪽 색 (검사 전 흰색 · OK 연초록 · NG 연주황 · 판정 불가 연회색).</summary>
public sealed class ResultFillConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => Application.Current.FindResource(value switch
        {
            InspectResult.Ok => "B.OkBg",
            InspectResult.Ng => "B.NgBg",
            InspectResult.Unknown => "B.Menu",
            _ => "B.White",
        });

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>검사 결과 → 원판 아래 짧은 글자 (색만으로 구분하지 않게).</summary>
public sealed class ResultShortTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value switch
        {
            InspectResult.Ok => "OK",
            InspectResult.Ng => "NG",
            InspectResult.Unknown => "불가",
            _ => "",
        };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>숫자 → Grid 칸 비율(★). 막대를 도형으로 나눌 때.</summary>
public sealed class StarConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => new GridLength(Math.Max(value is double d ? d : 0, 0.0001), GridUnitType.Star);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>값이 있으면 보임 (빈 문자열·null이면 숨김).</summary>
public sealed class NotEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is null || value is string s && s.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>연결 여부 → "●"/"○".</summary>
public sealed class ConnectedToDotConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? "●" : "○";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>연결 여부 → 글자색 (연결 = 밝은 글자, 끊김 = 회색).</summary>
public sealed class ConnectedToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => Application.Current.FindResource(value is true ? "B.TopBarText" : "B.Off");

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
