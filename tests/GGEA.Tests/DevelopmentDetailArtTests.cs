using System.IO;
using System.IO.Compression;
using System.Text.Json;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

public partial class CharacterRequestPageTests
{
    private static void PasteDetailArt(ScreenImage frame, string id, int top = 232)
    {
        using var archive = ZipFile.OpenRead(ConfigService.ResolvePath("resources/data/development_detail_art.zip"));
        using var stream = archive.GetEntry(id + ".webp")!.Open();
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        using var original = Cv2.ImDecode(bytes.ToArray(), ImreadModes.Unchanged);
        using var patch = original.Resize(new Size(688, 292));
        using var mask = patch.ExtractChannel(3);
        using var bg = Mat.FromPixelData(1080, 1920, MatType.CV_8UC4, frame.Bgra);
        using var area = bg[new Rect(90, top, patch.Width, patch.Height)];
        patch.CopyTo(area, mask);
    }

    [Theory]
    [InlineData("133002", "1330001700", "1330004600")] // 短剑L、双联装无后坐力炮
    [InlineData("137001", "1370001300", "1370009500")] // 0高达、实战配置型
    [InlineData("133002", "1330001800", "1330003000")] // 渣古战士、炮击型
    [InlineData("130002", "1300002200", "1300002400")] // 基恩、D装备
    [InlineData("130001", "1300003600", "1304000200")] // 强袭短剑（先锋式）、105短剑
    [InlineData("123001", "1230001200", "1230005200")] // 多托列斯、飞行型
    [InlineData("121001", "1210001300", "1210001700")] // 里奥、肩部加农炮
    [InlineData("150001", "1150000500", "1150000600")] // 梅萨F型裸装、F01型
    public void DetailDistinguishesSimilarUnitsAtBothResolutions(string diagramId, string target, string relative)
    {
        var diagram = DevelopmentMaps.All.Values.SelectMany(w => w.Diagrams).Single(d => d.Id == diagramId);
        Assert.Contains(diagram.Nodes!, n => n.UnitId == relative);
        using var art = DevelopmentDetailArt.For(target)!;
        Assert.Null(art.Score(Empty(), default));
        Assert.Null(DevelopmentDetailArt.For(relative));
        using var archive = ZipFile.OpenRead(ConfigService.ResolvePath("resources/data/development_detail_art.zip"));
        Assert.Equal(DevelopmentDetailArt.Targets.Order(), archive.Entries.Select(e => Path.GetFileNameWithoutExtension(e.Name)).Order());
        foreach (var id in new[] { target, DevelopmentDetailArt.Targets.First(s => s != target) })
        foreach (var width in new[] { 1280, 1920 })
        {
            var screen = Empty();
            PasteDetailArt(screen, id, width == 1280 ? 126 : 261);
            var score = art.Score(ResolutionReplay.Screen(Encode(screen), width, width * 9 / 16), default);
            Assert.NotNull(score);
            Assert.Equal(id == target, score >= DevelopmentDetailArt.MinimumScore);
        }
    }

    private sealed record DetailFrame(string File, string Diagram, string Unit);

    [Theory]
    [InlineData("1330001700", true)]  // 短剑L的直接开发
    [InlineData("1300002200", false)] // 基恩的全部开发
    public async Task DeliveryDetailExcludesWrongUnitBeforeOfferingAnAction(string id, bool direct)
    {
        var request = WorkerRequest();
        var buttons = new DevelopmentDetailButtons(request.ExecuteDevelopTemplatePath, request.DevelopAllTemplatePath);
        using var art = DevelopmentDetailArt.For(id)!;
        ScreenImage Page(string? shown)
        {
            var frame = Empty();
            if (direct) Paste(frame, request.ExecuteDevelopTemplatePath, 968, 934);
            else Paste(frame, request.DevelopAllTemplatePath, 1598, 935);
            if (shown is not null) PasteDetailArt(frame, shown);
            return frame;
        }
        var loading = Page(null);
        var wrong = Page("1330001800");
        var frames = new Queue<ScreenImage>([loading, wrong, wrong]);
        var refused = await buttons.WaitForActionAsync(() => Task.FromResult(frames.Dequeue()), !direct, 3500, default, art);
        Assert.NotNull(refused);
        Assert.True(refused.WrongUnit);
        Assert.Null(refused.Direct);
        Assert.Null(refused.Bulk);
        var right = Page(id);
        var ready = await buttons.WaitForActionAsync(() => Task.FromResult(right), !direct, 0, default, art);
        Assert.NotNull(direct ? ready?.Direct : ready?.Bulk);
    }

    [Fact]
    public void SavedDeviceDetailAndIndependentStudyFramesIdentifyTheShownUnit()
    {
        string? path = Environment.GetEnvironmentVariable("GGEA_TEST_DEVELOPMENT_DETAIL_FRAMES");
        if (string.IsNullOrEmpty(path)) return;
        var frames = JsonSerializer.Deserialize<DetailFrame[]>(File.ReadAllBytes(path))!;
        Assert.NotEmpty(frames);
        var targets = DevelopmentDetailArt.Targets.ToDictionary(id => id, id => DevelopmentDetailArt.For(id)!);
        try
        {
            foreach (var sample in frames)
            {
                var raw = File.ReadAllBytes(sample.File);
                var screen = ImageCodec.DecodePng(GameResolution.ReadPng(raw).Normalize(raw));
                foreach (var (target, art) in targets)
                {
                    var score = art.Score(screen, default);
                    Assert.True(score.HasValue && (score >= DevelopmentDetailArt.MinimumScore) == (target == sample.Unit),
                        $"{sample.File}: {target} = {score}");
                }
            }
        }
        finally { foreach (var art in targets.Values) art.Dispose(); }
    }

#if DEBUG
    // 雷电原帧只露出一台相似渣古。目标立绘低分后取消，用同分图候选共有的方向回到正确机体。
    [Fact]
    public async Task RecordedAmbiguousZakuUsesDetailIdentityToNavigateBackToTheTarget()
    {
        var directory = Environment.GetEnvironmentVariable("GGEA_TEST_ZAKU_DETAIL_REPLAY");
        if (string.IsNullOrEmpty(directory)) return;
        byte[] Frame(string name) => File.ReadAllBytes(Path.Combine(directory, name + ".png"));
        var entry = Frame("ambiguous");
        var decoy = Frame("decoy-detail");
        var landed = Frame("target-map");
        var detail = Frame("target-detail");
        var offer = DevelopmentRequestIndex.PreviewCases(7).First(c => c.Target.UnitId == "1330001800").Target;
        var request = WorkerRequest() with { TitleWaitMs = 3500, DevelopWaitTimeoutMs = 3500 };
        var adb = new FakeAdbService(entry);
        int stale = 0;
        adb.ScreenshotProvider = () => adb.Taps.Count switch
        {
            0 => entry, 1 => decoy, 2 => adb.Swipes.Count == 0 || stale++ == 0 ? entry : landed, _ => detail
        };
        using var auto = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        var saved = new Dictionary<string, byte[]>();
        using var stop = new CancellationTokenSource(DevelopmentSearchBudget.Limit);
        await new DevelopService(auto, new TestLog(), true).OpenRequestUnitAsync("replay", offer, request,
            ConfigService.ResolvePath(offer.Template), request.DevelopTitleTemplatePath, stop.Token,
            record: (key, png) => saved[key] = png);
        Assert.Equal(3, adb.Taps.Count);
        Assert.InRange(adb.Taps[0].X, 1480, 1510);
        Assert.InRange(adb.Taps[1].X, 665, 900);
        Assert.InRange(adb.Taps[1].Y, 920, 1060);
        Assert.InRange(adb.Taps[2].X, 490, 520);
        var swipe = Assert.Single(adb.Swipes);
        Assert.InRange(swipe.X2 - swipe.X1, 150, 520);
        Assert.Equal(swipe.Y1, swipe.Y2);
        Assert.Equal(decoy, saved["detail-1"]);
        Assert.Equal(detail, saved["detail-2"]);
    }
#endif
}
