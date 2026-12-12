using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using WpfHmi.Core.Camera;
using WpfHmi.Core.Sources;

namespace WpfHmi.Tests;

/// <summary>
/// 가짜 MJPEG 서버 (주소마다 따로): 요청이 오면 multipart/x-mixed-replace 응답을 열고, 시험이 Send로 장면을 넣는다.
/// Down = 연결 거부. 끊긴 요청(보는 쪽이 닫음)은 Cancelled에 셈.
/// </summary>
internal sealed class FakeMjpegServer : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Channel<byte[]>> _open = [];
    public List<string> Requests { get; } = [];
    public int Cancelled;
    public bool Down { get; set; }
    public string Boundary { get; set; } = "frame";

    public int Count(string url) { lock (_gate) return Requests.Count(r => r == url); }

    public bool IsOpen(string url) { lock (_gate) return _open.ContainsKey(url); }

    /// <summary>열려 있는 응답에 장면 하나 (Content-Length 포함).</summary>
    public bool Send(string url, byte[] jpeg, bool withLength = true)
    {
        Channel<byte[]>? ch;
        lock (_gate) _open.TryGetValue(url, out ch);
        if (ch is null) return false;
        var head = $"--{Boundary}\r\nContent-Type: image/jpeg\r\n" + (withLength ? $"Content-Length: {jpeg.Length}\r\n" : "") + "\r\n";
        return ch.Writer.TryWrite([.. Encoding.ASCII.GetBytes(head), .. jpeg, .. "\r\n"u8.ToArray()]);
    }

    /// <summary>서버가 응답을 끝냄 (프로그램 꺼짐).</summary>
    public void End(string url)
    {
        lock (_gate)
            if (_open.Remove(url, out var ch)) ch.Writer.TryComplete();
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!.ToString();
        lock (_gate) Requests.Add(url);
        if (Down) throw new HttpRequestException("대상 컴퓨터에서 연결을 거부했으므로 연결하지 못했습니다.");
        var ch = Channel.CreateUnbounded<byte[]>();
        lock (_gate) _open[url] = ch;
        var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new ChannelStream(ch, () => Interlocked.Increment(ref Cancelled), () => { lock (_gate) if (_open.TryGetValue(url, out var c) && c == ch) _open.Remove(url); })) };
        res.Content.Headers.TryAddWithoutValidation("Content-Type", $"multipart/x-mixed-replace; boundary=\"{Boundary}\"");
        return Task.FromResult(res);
    }

    private sealed class ChannelStream(Channel<byte[]> ch, Action onCancel, Action onClose) : Stream
    {
        private byte[] _buf = [];
        private int _pos;
        private bool _closed;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_pos >= _buf.Length)
            {
                try
                {
                    if (!await ch.Reader.WaitToReadAsync(ct)) return 0;
                }
                catch (OperationCanceledException) { onCancel(); throw; }
                _buf = await ch.Reader.ReadAsync(ct);
                _pos = 0;
            }
            var n = Math.Min(buffer.Length, _buf.Length - _pos);
            _buf.AsMemory(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        protected override void Dispose(bool disposing)
        {
            if (!_closed) { _closed = true; onClose(); }
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>UI 스레드 대신: 넣은 일을 쌓아 두었다가 Run으로 한꺼번에 (최신 1장만 반영 확인용).</summary>
internal sealed class QueuedDispatcher : IUiDispatcher
{
    private readonly List<Action> _q = [];
    public int Pending { get { lock (_q) return _q.Count; } }
    public void Post(Action action) { lock (_q) _q.Add(action); }
    public void Run()
    {
        List<Action> now;
        lock (_q) { now = [.. _q]; _q.Clear(); }
        foreach (var a in now) a();
    }
}

public class CameraFeedTests
{
    private const string Cam1 = "http://cam1.test/stream";
    private const string Cam2 = "http://cam2.test/stream";
    private static readonly byte[] JpegA = [0xFF, 0xD8, 1, 2, 3, 0xFF, 0xD9];
    private static readonly byte[] JpegB = [0xFF, 0xD8, 4, 5, 0xFF, 0xD9];

    private static (CameraFeed Feed, FakeMjpegServer Server) Make(IUiDispatcher? ui = null, double staleSec = 3, double reconnectSec = 5,
        string cam1 = Cam1, string cam2 = Cam2)
    {
        var server = new FakeMjpegServer();
        var o = new CameraOptions { Cam1Url = cam1, Cam2Url = cam2, Cam3Url = "", StaleSec = staleSec, ReconnectSec = reconnectSec };
        var feed = new CameraFeed(Options.Create(o), ui ?? new ImmediateDispatcher(), handler: server,
            clock: () => new DateTime(2026, 12, 9, 14, 3, 5));
        return (feed, server);
    }

    private static async Task<bool> Until(Func<bool> ok, double sec = 3)
    {
        var end = DateTime.UtcNow.AddSeconds(sec);
        while (DateTime.UtcNow < end)
        {
            if (ok()) return true;
            await Task.Delay(10);
        }
        return ok();
    }

    // ---------- MJPEG 해석 ----------

    [Fact]
    public async Task 경계로_나눈_장면을_차례로_읽는다_길이가_없어도()
    {
        var body = new MemoryStream();
        void Part(byte[] jpeg, bool len)
        {
            var head = "--frame\r\nContent-Type: image/jpeg\r\n" + (len ? $"Content-Length: {jpeg.Length}\r\n" : "") + "\r\n";
            body.Write(Encoding.ASCII.GetBytes(head));
            body.Write(jpeg);
            body.Write("\r\n"u8);
        }
        Part(JpegA, true);
        Part(JpegB, false);
        Part(JpegA, true);
        body.Write("--frame--\r\n"u8);
        body.Position = 0;
        var got = new List<byte[]>();
        await foreach (var f in MjpegParser.ReadFramesAsync(body, "frame", CancellationToken.None)) got.Add(f);
        Assert.Equal([JpegA, JpegB, JpegA], got);
    }

    [Theory]
    [InlineData("multipart/x-mixed-replace; boundary=frame", "frame")]
    [InlineData("multipart/x-mixed-replace;boundary=\"--myb\"", "myb")]
    [InlineData("image/jpeg", null)]
    public void 경계_이름은_Content_Type에서(string contentType, string? boundary)
        => Assert.Equal(boundary, MjpegParser.Boundary(contentType));

    // ---------- 연결 ----------

    [Fact]
    public void 주소가_비어_있으면_연결하지_않고_영상_연결_전()
    {
        var (feed, server) = Make(cam1: "");
        feed.Show("CAM1");
        Assert.Equal(CameraLinkState.NotConfigured, feed.State);
        Assert.Equal("영상 연결 전", feed.StatusText);
        Assert.Empty(server.Requests);
        feed.Dispose();
    }

    [Fact]
    public async Task 고른_카메라_하나만_받아_최신_장면을_보인다()
    {
        var (feed, server) = Make();
        feed.Show("CAM1");
        Assert.True(await Until(() => server.IsOpen(Cam1)));
        server.Send(Cam1, JpegA);
        server.Send(Cam1, JpegB);
        Assert.True(await Until(() => feed.Latest is { } f && f.SequenceEqual(JpegB)));
        Assert.Equal(CameraLinkState.Live, feed.State);
        Assert.StartsWith("● 영상", feed.StatusText);
        Assert.Equal([Cam1], server.Requests);
        feed.Dispose();
    }

    [Fact]
    public async Task 다른_카메라를_고르면_앞_연결을_끊는다()
    {
        var (feed, server) = Make();
        feed.Show("CAM1");
        Assert.True(await Until(() => server.IsOpen(Cam1)));
        feed.Show("CAM2");
        Assert.True(await Until(() => server.IsOpen(Cam2) && !server.IsOpen(Cam1)));
        Assert.Null(feed.Latest);                                                // 앞 카메라 장면은 지움
        feed.Show(null);                                                         // 화면 꺼짐·다른 탭
        Assert.True(await Until(() => !server.IsOpen(Cam2)));
        Assert.Equal(CameraLinkState.Off, feed.State);
        feed.Dispose();
    }

    [Fact]
    public async Task 새_장면이_없으면_끊김_표시_뒤_자동_재연결()
    {
        var (feed, server) = Make(staleSec: 0.3, reconnectSec: 0.4);
        feed.Show("CAM1");
        Assert.True(await Until(() => server.IsOpen(Cam1)));
        server.Send(Cam1, JpegA);
        Assert.True(await Until(() => feed.State == CameraLinkState.Live));

        Assert.True(await Until(() => feed.State == CameraLinkState.Stale));     // 0.3 s 새 장면 없음
        Assert.Equal("영상 끊김 · 마지막 14:03:05", feed.StatusText);
        Assert.True(feed.Latest is not null);                                    // 마지막 장면은 그대로 보임

        Assert.True(await Until(() => server.Count(Cam1) >= 2 && server.IsOpen(Cam1)));   // 0.4 s 뒤 다시 연결
        server.Send(Cam1, JpegB);
        Assert.True(await Until(() => feed.State == CameraLinkState.Live && feed.Latest!.SequenceEqual(JpegB)));
        feed.Dispose();
    }

    [Fact]
    public async Task 연결이_거부되면_간격을_두고_다시_시도()
    {
        var (feed, server) = Make(staleSec: 0.3, reconnectSec: 0.2);
        server.Down = true;
        feed.Show("CAM1");
        Assert.True(await Until(() => server.Count(Cam1) >= 3, 3));
        Assert.Equal(CameraLinkState.Stale, feed.State);
        Assert.Equal("영상 끊김 · 받은 장면 없음", feed.StatusText);
        server.Down = false;
        Assert.True(await Until(() => server.IsOpen(Cam1)));
        server.Send(Cam1, JpegA);
        Assert.True(await Until(() => feed.State == CameraLinkState.Live));
        feed.Dispose();
    }

    [Fact]
    public async Task 화면에는_최신_한_장만_넘긴다()
    {
        var ui = new QueuedDispatcher();
        var (feed, server) = Make(ui);
        var shown = 0;
        feed.FrameShown += () => shown++;
        feed.Show("CAM1");
        Assert.True(await Until(() => server.IsOpen(Cam1)));
        for (var i = 0; i < 5; i++) server.Send(Cam1, i == 4 ? JpegB : JpegA);
        await Task.Delay(300);
        ui.Run();
        Assert.Equal(1, shown);                                                  // 5장 받았어도 UI에는 1번만 (쌓이지 않음)
        Assert.Equal(JpegB, feed.Latest);
        feed.Dispose();
    }
}

/// <summary>운전과 수동 점검은 고른 카메라 하나를 공유한다.</summary>
public class CameraViewTests
{
    private const string Cam1 = "http://cam1.test/stream";
    private const string Cam2 = "http://cam2.test/stream";
    private const string Cam3 = "http://cam3.test/stream";

    private static (Rig Rig, CameraFeed Feed, FakeMjpegServer Server) Make(string cam3 = "")
    {
        var server = new FakeMjpegServer();
        var options = Options.Create(new CameraOptions { Cam1Url = Cam1, Cam2Url = Cam2, Cam3Url = cam3 });
        var feed = new CameraFeed(options, new ImmediateDispatcher(), handler: server);
        return (new Rig(camera: feed), feed, server);
    }

    private static async Task<bool> Until(Func<bool> ok)
    {
        var end = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < end) { if (ok()) return true; await Task.Delay(10); }
        return ok();
    }

    [Fact]
    public async Task 운전_화면을_열면_CAM1_탭을_고르면_그_카메라만()
    {
        var (rig, feed, server) = Make();
        using var ownedFeed = feed;
        Assert.Null(feed.Current);
        var camera = rig.Shell().CameraPreview;
        Assert.Equal("CAM1", feed.Current);
        Assert.True(await Until(() => server.IsOpen(Cam1)));
        server.Send(Cam1, [0xFF, 0xD8, 9, 0xFF, 0xD9]);
        Assert.True(await Until(() => camera.CameraHasVideo));

        camera.SelectCameraCommand.Execute("CAM2");
        Assert.Equal("CAM2", feed.Current);
        Assert.True(await Until(() => server.IsOpen(Cam2) && !server.IsOpen(Cam1)));
        Assert.False(camera.CameraHasVideo);
    }

    [Fact]
    public async Task 수동_점검에서_카메라를_고르고_운전으로_돌아가도_연결을_유지한다()
    {
        var (rig, feed, server) = Make(Cam3);
        using var ownedFeed = feed;
        var shell = rig.Shell();
        Assert.True(await Until(() => server.IsOpen(Cam1)));
        rig.Manual.IsSelected = true;
        Assert.Equal(rig.Manual, shell.CurrentPage);
        Assert.Equal("CAM1", feed.Current);

        var camera = shell.CameraPreview;
        camera.SelectCameraCommand.Execute("CAM3");
        Assert.True(camera.IsCam3);
        Assert.False(camera.IsCam1);
        Assert.True(await Until(() => server.IsOpen(Cam3) && !server.IsOpen(Cam1)));
        server.Send(Cam3, [0xFF, 0xD8, 3, 0xFF, 0xD9]);
        Assert.True(await Until(() => camera.CameraHasVideo));

        rig.Main.IsSelected = true;
        Assert.Equal("CAM3", feed.Current);
        Assert.True(camera.CameraHasVideo);
        Assert.Equal(1, server.Count(Cam3));
    }

    [Fact]
    public async Task 다른_화면이나_창을_내리면_연결을_끊는다()
    {
        var (rig, feed, server) = Make();
        using var ownedFeed = feed;
        var shell = rig.Shell();
        Assert.True(await Until(() => server.IsOpen(Cam1)));
        rig.AlarmPage.IsSelected = true;
        Assert.Null(feed.Current);
        Assert.True(await Until(() => !server.IsOpen(Cam1)));

        rig.Manual.IsSelected = true;
        Assert.True(await Until(() => server.IsOpen(Cam1)));
        shell.SetWindowShown(false);
        Assert.Null(feed.Current);
        Assert.True(await Until(() => !server.IsOpen(Cam1)));
        shell.SetWindowShown(true);
        Assert.Equal("CAM1", feed.Current);
    }

    [Fact]
    public async Task 크게_보기는_같은_연결을_쓰고_안에서_바꾼_카메라가_닫은_뒤에도_유지된다()
    {
        var (rig, feed, server) = Make(Cam3);
        using var ownedFeed = feed;
        var shell = rig.Shell();
        rig.Manual.IsSelected = true;
        var camera = shell.CameraPreview;
        camera.SelectCameraCommand.Execute("CAM2");
        Assert.True(await Until(() => server.IsOpen(Cam2) && !server.IsOpen(Cam1)));
        server.Send(Cam2, [0xFF, 0xD8, 2, 0xFF, 0xD9]);
        Assert.True(await Until(() => camera.CameraHasVideo));

        Assert.False(camera.IsEnlarged);
        camera.OpenEnlargedCommand.Execute(null);
        Assert.True(camera.IsEnlarged);
        Assert.Equal("CAM2", camera.Camera);                                   // 지금 고른 카메라 그대로
        Assert.True(camera.CameraHasVideo);
        await Task.Delay(100);
        Assert.Equal(1, server.Count(Cam2));                                    // 새 연결 없음

        camera.SelectCameraCommand.Execute("CAM3");                             // 크게 보기 안에서 전환
        Assert.True(await Until(() => server.IsOpen(Cam3) && !server.IsOpen(Cam2)));
        Assert.True(camera.IsEnlarged);

        camera.CloseEnlargedCommand.Execute(null);
        Assert.False(camera.IsEnlarged);
        Assert.Equal("CAM3", camera.Camera);
        Assert.Equal("CAM3", feed.Current);
        await Task.Delay(100);
        Assert.Equal(1, server.Count(Cam3));                                    // 닫아도 다시 붙지 않고 이어짐
        Assert.Equal(1, server.Count(Cam2));
        Assert.InRange(server.Count(Cam1), 0, 1);                              // 처음 운전 화면의 CAM1은 많아야 한 번 (바로 바꾸면 닿기 전에 취소)
        Assert.True(server.IsOpen(Cam3));
    }

    [Fact]
    public void 카메라_화면을_떠나면_크게_보기가_닫힌다()
    {
        var (rig, feed, _) = Make();
        using var ownedFeed = feed;
        var shell = rig.Shell();
        rig.Manual.IsSelected = true;
        shell.CameraPreview.OpenEnlargedCommand.Execute(null);
        rig.AlarmPage.IsSelected = true;
        Assert.False(shell.CameraPreview.IsEnlarged);
    }

    [Fact]
    public void 주소가_없는_카메라는_영상_연결_전()
    {
        var (rig, feed, server) = Make();
        using var ownedFeed = feed;
        var camera = rig.Shell().CameraPreview;
        rig.Manual.IsSelected = true;
        camera.SelectCameraCommand.Execute("CAM3");
        Assert.Equal("영상 연결 전", camera.CameraStatus);
        Assert.Contains("Camera:Cam3Url", camera.CameraTodo);
        Assert.Equal(0, server.Count(Cam3));
    }

    [Fact]
    public void 카메라_설정이_없으면_지금처럼_영상_연결_전()
    {
        var camera = new Rig().Shell().CameraPreview;
        Assert.Equal("영상 연결 전", camera.CameraStatus);
        Assert.False(camera.CameraHasVideo);
    }
}
