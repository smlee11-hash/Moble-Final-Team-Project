using System.IO;
using System.Net;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Options;
using WpfHmi.App.Infrastructure;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Mes.Http;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;

namespace WpfHmi.Tests;

/// <summary>
/// H-023: ② 웨이퍼 맵 오른쪽에 CAM1 판정 사진. R3가 자동 검사마다 &lt;inspectionId&gt;.jpg를 저장하고(R3 #179),
/// WPF는 MES 처리 건 상세 timeline의 검사 payload에서 inspectionId를 읽어 그 사진을 보여 준다.
/// </summary>
public class Cam1PhotoTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wpfhmi-cam1-" + Guid.NewGuid().ToString("N"));

    public Cam1PhotoTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    // ---------------- inspectionId 매핑 ----------------

    private static MesTimeline Event(string name, string payload)
        => new("2026-12-12T10:00:00", name, name, "mes", JsonDocument.Parse(payload).RootElement.Clone());

    private static MesDisc Disc(string result = "NG")
        => new(1, 14, 1, 1, result, null, "IN_BIN", "수거함", 2.5, null, null, null, false, "2026-12-12T10:00:00", null, [], [],
            CycleId: "c-014-1");

    [Fact]
    public void 상세_timeline_검사_payload의_inspectionId가_화면_모델로_넘어간다()
    {
        var detail = new MesDiscDetail(true, null, Disc(), "L-1",
            [Event("EXIT_IR", """{"value":1}"""), Event("INSPECTED", """{"result":"NG","inspectionId":"cam1-229078a4-11"}"""),
             Event("IN_BIN", """{"dock":"B"}""")], null);
        Assert.Equal("cam1-229078a4-11", MesMapper.Disc(detail.Disc!, null, detail).InspectionId);
    }

    [Fact]
    public void 검사_이벤트가_여러_번이면_마지막_것_snake_case도_읽고_없으면_null()
    {
        var twice = new MesDiscDetail(true, null, Disc(), "L-1",
            [Event("INSPECTED", """{"inspectionId":"cam1-a-1"}"""), Event("INSPECTED", """{"inspection_id":"cam1-a-2"}""")], null);
        Assert.Equal("cam1-a-2", MesMapper.Disc(twice.Disc!, null, twice).InspectionId);

        var none = new MesDiscDetail(true, null, Disc(), "L-1", [Event("INSPECTED", """{"result":"NG"}""")], null);
        Assert.Null(MesMapper.Disc(none.Disc!, null, none).InspectionId);
        Assert.Null(MesMapper.Disc(Disc(), null).InspectionId);   // 목록 줄(상세 없음)
    }

    [Fact]
    public async Task HttpMesClient_처리_건_상세마다_다른_inspectionId()
    {
        var mes = new StubMes()
            .On("/api/health", "health.json").On("/api/lots", "lots.json")
            .On("/api/discs/5?cycleId=c-005-1", "disc_5_c1.json")
            .On("/api/discs/5?cycleId=c-005-2%2Frun%231", "disc_5_c2.json");
        var client = new HttpMesClient(Options.Create(new MesOptions { Mode = "http" }), new MesStatus(isHttp: true, "http://127.0.0.1:5000"),
            handler: mes, clock: () => new DateTime(2026, 11, 20, 15, 0, 0));
        Assert.Equal("cam1-5a5a5a5a-1", (await client.GetDiscAsync(5, "c-005-1"))!.InspectionId);
        Assert.Equal("cam1-5a5a5a5a-2", (await client.GetDiscAsync(5, "c-005-2/run#1"))!.InspectionId);
    }

    // ---------------- 사진 폴더 ----------------

    [Fact]
    public void 사진_폴더는_설정값이_먼저고_없으면_위로_올라가며_captures_cam1_inspections를_찾는다()
    {
        var photos = Directory.CreateDirectory(Path.Combine(_root, "captures", "cam1-inspections")).FullName;
        var deep = Directory.CreateDirectory(Path.Combine(_root, "wpf_hmi", "src", "bin", "Debug")).FullName;
        Assert.Equal(photos, Cam1Photos.ResolveDir(null, deep));
        Assert.Equal(photos, Cam1Photos.ResolveDir("  ", deep));

        var custom = Path.Combine(_root, "다른곳");
        Assert.Equal(custom, Cam1Photos.ResolveDir(custom, deep));                 // 설정값은 없어도 그대로 (나중에 생길 수 있음)
        Assert.Null(Cam1Photos.ResolveDir(null, Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "wpfhmi-none-" + Guid.NewGuid().ToString("N"))).FullName));
    }

    [Fact]
    public void 검사_ID에_경로_문자가_있으면_사진_경로를_만들지_않는다()
    {
        Assert.Equal(Path.Combine(_root, "cam1-229078a4-11.jpg"), Cam1Photos.PathFor(_root, "cam1-229078a4-11"));
        Assert.Null(Cam1Photos.PathFor(_root, @"..\secret"));
        Assert.Null(Cam1Photos.PathFor(_root, "a/b"));
        Assert.Null(Cam1Photos.PathFor(_root, ""));
        Assert.Null(Cam1Photos.PathFor(null, "cam1-1"));
    }

    // ---------------- 사진 읽기: 있음·없음·깨짐 ----------------

    private static void WriteJpeg(string path, Color color, int w = 64, int h = 48)
    {
        var pixels = new byte[w * h * 4];
        for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = color.B; pixels[i + 1] = color.G; pixels[i + 2] = color.R; pixels[i + 3] = 255; }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
        var enc = new JpegBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    [Fact]
    public async Task 사진이_있으면_읽고_파일을_잠그지_않는다()
    {
        var path = Path.Combine(_root, "cam1-x-1.jpg");
        WriteJpeg(path, Colors.Red);
        var image = await new InspectionPhotoLoader(_root).LoadAsync("cam1-x-1");
        Assert.NotNull(image);
        Assert.True(image!.IsFrozen);                       // 다른 스레드에서 읽고 UI에 넘김
        Assert.Equal(64, ((BitmapSource)image).PixelWidth);
        File.Delete(path);                                  // OnLoad → 읽은 뒤 파일이 잠기지 않음 (R3가 덮어쓸 수 있음)
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task 사진이_없거나_깨졌으면_null()
    {
        var loader = new InspectionPhotoLoader(_root);
        Assert.Null(await loader.LoadAsync("cam1-none-1"));
        File.WriteAllBytes(Path.Combine(_root, "cam1-bad-1.jpg"), [0xFF, 0xD8, 0x00, 0x01, 0x02]);
        Assert.Null(await loader.LoadAsync("cam1-bad-1"));
        Assert.Null(await new InspectionPhotoLoader(null).LoadAsync("cam1-x-1"));   // 폴더 못 찾음
    }

    // ---------------- 화면 ----------------

    /// <summary>검사 ID별로 사진을 돌려주는 가짜. Hold면 Release 전까지 응답을 미룬다.</summary>
    private sealed class FakePhotos : IInspectionPhotoLoader
    {
        public Dictionary<string, ImageSource> Images { get; } = [];
        public Dictionary<string, TaskCompletionSource<ImageSource?>> Held { get; } = [];
        public bool Hold { get; set; }
        public List<string> Asked { get; } = [];

        public Task<ImageSource?> LoadAsync(string inspectionId)
        {
            Asked.Add(inspectionId);
            if (!Hold) return Task.FromResult(Images.GetValueOrDefault(inspectionId));
            var tcs = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Held[inspectionId] = tcs;
            return tcs.Task;
        }

        public void Release(string id) => Held[id].SetResult(Images.GetValueOrDefault(id));
    }

    private static ImageSource Img()
    {
        var b = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, new byte[16], 8);
        b.Freeze();
        return b;
    }

    private static DiscRecord Rec(int no, string key, string? inspectionId, int pass = 1, InspectResult? result = InspectResult.Ng)
        => new(no, DateTime.Today.AddHours(10), result, "D1 끊김", "수거함", false,
            new InspectionRecord(no, DateTime.Today, result ?? InspectResult.Ok, [], 3.5, 0), [], "L-1", "R v1",
            Key: key, Pass: pass, InspectionId: inspectionId,
            Passes: [new DiscPass("c-014-2", 2, InspectResult.Ok, "팔레트", null), new DiscPass("c-014-1", 1, InspectResult.Ng, "수거함", null)]);

    private static async Task<WaferViewModel> Open(IMesClient mes, IInspectionPhotoLoader photos)
    {
        var w = new WaferViewModel(mes, new Rig().Commands, new FakeDialog(true), new ImmediateDispatcher(), photos);
        w.IsSelected = true;
        await w.ReloadAsync();
        return w;
    }

    private static async Task Until(Func<bool> cond, double sec = 3)
    {
        var end = DateTime.UtcNow.AddSeconds(sec);
        while (!cond() && DateTime.UtcNow < end) await Task.Delay(20);
        Assert.True(cond(), "시간 안에 조건이 되지 않음");
    }

    [Fact]
    public async Task 고른_통과의_사진을_보여_주고_안내를_숨기며_각도는_유지()
    {
        var photos = new FakePhotos();
        var img = Img();
        photos.Images["cam1-x-1"] = img;
        var w = await Open(new ListMes(Rec(14, "c-014-1", "cam1-x-1")), photos);
        await Until(() => w.HasPhoto);
        Assert.Same(img, w.Photo);
        Assert.False(w.PhotoMissing);
        Assert.False(w.ShowPhotoGuide);
        Assert.Contains("각도 +3.5°", w.InspectInfo);
    }

    [Fact]
    public async Task 사진이_없으면_저장된_검사_사진_없음과_검사_ID_한_줄()
    {
        var photos = new FakePhotos();
        var w = await Open(new ListMes(Rec(14, "c-014-1", "cam1-x-9")), photos);
        await Until(() => w.PhotoMissing);
        Assert.False(w.HasPhoto);
        Assert.Null(w.Photo);
        Assert.Equal(WaferViewModel.NoPhotoText, "저장된 검사 사진 없음");
        Assert.Equal("검사 ID cam1-x-9", w.PhotoIdText);
        Assert.Contains("각도", w.InspectInfo);
    }

    [Fact]
    public async Task 같은_원판_두_통과는_서로_다른_사진()
    {
        var photos = new FakePhotos();
        ImageSource first = Img(), second = Img();
        photos.Images["cam1-14-1"] = first;
        photos.Images["cam1-14-2"] = second;
        var mes = new ListMes(Rec(14, "c-014-2", "cam1-14-2", pass: 2, result: InspectResult.Ok), Rec(14, "c-014-1", "cam1-14-1"));
        var w = await Open(mes, photos);
        await Until(() => w.Photo == second);

        await w.ShowPassCommand.ExecuteAsync(w.Passes.Single(p => p.Key == "c-014-1"));
        await Until(() => w.Photo == first);
        Assert.Equal("검사 ID cam1-14-1", w.PhotoIdText);

        await w.ShowPassCommand.ExecuteAsync(w.Passes.Single(p => p.Key == "c-014-2"));   // 다시 2번째 통과
        await Until(() => w.Photo == second);
        Assert.Equal("검사 ID cam1-14-2", w.PhotoIdText);

        w.Selected = w.Rows.Single(r => r.Id == "c-014-1");                                  // 목록에서 1번째 통과 줄
        await Until(() => w.Photo == first);
    }

    [Fact]
    public async Task 빠르게_골라도_늦게_읽힌_사진이_덮어쓰지_않는다()
    {
        var photos = new FakePhotos { Hold = true };
        ImageSource a = Img(), b = Img();
        photos.Images["cam1-a"] = a;
        photos.Images["cam1-b"] = b;
        var w = await Open(new ListMes(Rec(1, "k-1", "cam1-a"), Rec(2, "k-2", "cam1-b")), photos);
        await Until(() => photos.Held.ContainsKey("cam1-a"));

        w.Selected = w.Rows.Single(r => r.Id == "k-2");
        await Until(() => photos.Held.ContainsKey("cam1-b"));
        photos.Release("cam1-b");
        await Until(() => w.Photo == b);

        photos.Release("cam1-a");                              // 먼저 고른 원판의 사진이 늦게 도착
        await Task.Delay(100);
        Assert.Same(b, w.Photo);
        Assert.Equal("검사 ID cam1-b", w.PhotoIdText);
    }

    [Fact]
    public async Task 사진_칸_안내에_팀_내부_표기가_없다()
    {
        var w = await Open(new ListMes(Rec(14, "c-014-1", null, result: null)), new FakePhotos());
        foreach (var text in new[] { w.PhotoGuide, w.PhotoTodo, WaferViewModel.PhotoBlockedText, w.ExcelTodo })
        {
            Assert.DoesNotContain("TODO", text);
            Assert.DoesNotContain("R3", text);
            Assert.DoesNotContain("W-8", text);
        }
        Assert.True(w.ShowPhotoGuide);   // 사진 없을 땐 안내
    }
}
