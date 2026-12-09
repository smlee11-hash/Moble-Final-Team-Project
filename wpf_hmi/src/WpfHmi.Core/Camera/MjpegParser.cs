using System.Runtime.CompilerServices;
using System.Text;

namespace WpfHmi.Core.Camera;

/// <summary>
/// MJPEG(HTTP multipart/x-mixed-replace) 해석. 장면 = "--경계" + 머리말 + 빈 줄 + JPEG.
/// Content-Length가 있으면 그만큼 읽고, 없으면 다음 경계까지 (R3·R4·R5 mjpeg_stream.py는 늘 길이를 붙임).
/// </summary>
public static class MjpegParser
{
    /// <summary>한 장 최대 크기 (넘으면 깨진 흐름으로 보고 끊음).</summary>
    public const int MaxFrameBytes = 8 * 1024 * 1024;

    /// <summary>Content-Type의 boundary 값 (따옴표·앞 "--" 뺌). 없으면 null.</summary>
    public static string? Boundary(string? contentType)
    {
        if (contentType is null) return null;
        foreach (var part in contentType.Split(';'))
        {
            var kv = part.Trim();
            if (!kv.StartsWith("boundary=", StringComparison.OrdinalIgnoreCase)) continue;
            var b = kv["boundary=".Length..].Trim().Trim('"');
            if (b.StartsWith("--", StringComparison.Ordinal)) b = b[2..];
            return b.Length > 0 ? b : null;
        }
        return null;
    }

    public static async IAsyncEnumerable<byte[]> ReadFramesAsync(Stream stream, string boundary, [EnumeratorCancellation] CancellationToken ct)
    {
        var reader = new Reader(stream);
        var marker = Encoding.ASCII.GetBytes("--" + boundary);
        var needSkip = true;                 // 처음과 길이로 읽은 뒤에는 다음 경계까지 건너뜀 (장면은 먼저 넘김 → 한 장 늦지 않게)
        while (true)
        {
            if (needSkip && !await reader.SkipPastAsync(marker, ct)) yield break;
            // 경계 뒤: "--"면 끝, 아니면 줄 끝까지
            var rest = await reader.ReadLineAsync(ct);
            if (rest is null || rest.StartsWith("--", StringComparison.Ordinal)) yield break;
            int? length = null;
            while (true)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null) yield break;
                if (line.Length == 0) break;
                var colon = line.IndexOf(':');
                if (colon > 0 && line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(line[(colon + 1)..].Trim(), out var n) && n is >= 0 and <= MaxFrameBytes)
                    length = n;
            }
            byte[]? frame;
            if (length is int len)
            {
                frame = await reader.ReadExactAsync(len, ct);
                needSkip = true;
            }
            else
            {
                frame = await reader.ReadUntilAsync(marker, ct);
                if (frame is not null) frame = TrimCrLf(frame);
                needSkip = false;
            }
            if (frame is null) yield break;
            yield return frame;
        }
    }

    private static byte[] TrimCrLf(byte[] b)
    {
        var end = b.Length;
        while (end > 0 && b[end - 1] is (byte)'\r' or (byte)'\n') end--;
        return end == b.Length ? b : b[..end];
    }

    /// <summary>버퍼 있는 읽기 (줄·정확한 길이·표시까지).</summary>
    private sealed class Reader(Stream s)
    {
        private readonly byte[] _buf = new byte[64 * 1024];
        private int _pos, _len;

        private async Task<bool> FillAsync(CancellationToken ct)
        {
            if (_pos < _len) return true;
            _pos = 0;
            _len = await s.ReadAsync(_buf, ct);
            return _len > 0;
        }

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            var sb = new StringBuilder();
            while (true)
            {
                if (!await FillAsync(ct)) return sb.Length > 0 ? sb.ToString() : null;
                var c = _buf[_pos++];
                if (c == '\n') return sb.ToString().TrimEnd('\r');
                if (sb.Length > 4096) throw new InvalidDataException("MJPEG 머리말이 너무 김");
                sb.Append((char)c);
            }
        }

        public async Task<byte[]?> ReadExactAsync(int n, CancellationToken ct)
        {
            var result = new byte[n];
            var got = 0;
            while (got < n)
            {
                if (!await FillAsync(ct)) return null;
                var take = Math.Min(n - got, _len - _pos);
                Buffer.BlockCopy(_buf, _pos, result, got, take);
                _pos += take;
                got += take;
            }
            return result;
        }

        /// <summary>표시 앞까지의 바이트 (표시는 먹음). 흐름이 끝나면 null.</summary>
        public async Task<byte[]?> ReadUntilAsync(byte[] marker, CancellationToken ct)
        {
            var acc = new MemoryStream();
            var matched = 0;
            while (true)
            {
                if (!await FillAsync(ct)) return null;
                var c = _buf[_pos++];
                if (c == marker[matched])
                {
                    if (++matched == marker.Length) return acc.ToArray();
                    continue;
                }
                if (matched > 0)
                {
                    acc.Write(marker, 0, matched);
                    matched = c == marker[0] ? 1 : 0;
                    if (matched == 1) continue;
                }
                acc.WriteByte(c);
                if (acc.Length > MaxFrameBytes) throw new InvalidDataException("MJPEG 장면이 너무 큼");
            }
        }

        public async Task<bool> SkipPastAsync(byte[] marker, CancellationToken ct)
        {
            var matched = 0;
            long skipped = 0;
            while (true)
            {
                if (!await FillAsync(ct)) return false;
                var c = _buf[_pos++];
                matched = c == marker[matched] ? matched + 1 : c == marker[0] ? 1 : 0;
                if (matched == marker.Length) return true;
                if (++skipped > MaxFrameBytes) throw new InvalidDataException("MJPEG 경계가 없음");
            }
        }
    }
}
