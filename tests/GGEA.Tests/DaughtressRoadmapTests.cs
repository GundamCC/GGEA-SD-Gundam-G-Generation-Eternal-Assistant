using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

public partial class CharacterRequestPageTests
{
    private static readonly DevelopmentOffer Daughtress = new("test", "2300", "1230001200", "多托列斯",
        "resources/templates/develop/dev_unit/ogk_g2300u01200.png", 1, 0);

    [Theory]
    [InlineData("1230001200", true)]
    [InlineData("1230001300", false)]
    [InlineData("1230005200", false)]
    public void DaughtressChecksModelEvenWhenTheProjectedCellIsOccupied(string id, bool expected)
    {
        // 只换目标格内的机体，位置与参照比例完全相同。改型不能靠共用头盾或投影位置过关。
        var diagram = DevelopmentMaps.Get(Daughtress.SeriesId).Diagrams.Single(d => d.Id == "123001");
        var node = diagram.Nodes!.Single(n => n.UnitId == id);
        var target = diagram.Nodes!.Single(n => n.UnitId == Daughtress.UnitId);
        using var zip = ZipFile.OpenRead(ConfigService.ResolvePath("resources/data/development_landmarks.zip"));
        using var source = zip.GetEntry(node.Sprite + ".webp")!.Open();
        using var bytes = new MemoryStream();
        source.CopyTo(bytes);
        using var native = Cv2.ImDecode(bytes.ToArray(), ImreadModes.Unchanged);
        using var enlarged = native.Resize(default, 1.44, 1.44);
        using var mask = enlarged.ExtractChannel(3);
        using var color = enlarged.CvtColor(ColorConversionCodes.BGRA2BGR);
        using var board = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(80, 65, 18));
        var bounds = new Rect(573 - color.Width / 2, 794 - color.Height / 2, color.Width, color.Height);
        using var region = board[bounds];
        color.CopyTo(region, mask);
        var path = ConfigService.ResolvePath(Daughtress.Template);
        var prepared = RoadmapUnitTemplate.ForAsset(File.ReadAllBytes(path), path);
        var original = board.ToBytes(".png");
        foreach (int width in new[] { 1280, 1600, 1920, 2560 })
        {
            var png = ResolutionReplay.Png(original, width, width * 9 / 16);
            using var canvas = Cv2.ImDecode(png, ImreadModes.Color);
            Assert.Equal(expected, RoadmapUnitTemplate.AcceptsLandmark(target.Sprite, canvas, bounds));
            var hit = new RoadmapUnitRecognizer().MatchOnCanvas(png, prepared, .86,
                new Roi(270, 492, 606, 588), default, true, false, true, true, referenceScale: 1.438);
            Assert.Equal(expected, hit is not null);
            if (hit is null) continue;
            Assert.InRange(hit.CenterX, 570, 576);
            Assert.InRange(hit.CenterY, 791, 797);
        }
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task DaughtressReplaysSidebarDragAndSelectsOnlyTheOrdinaryModel(int width, int height)
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_DAUGHTRESS_ROADMAP_ZIP");
        if (string.IsNullOrWhiteSpace(path)) return;
        using var zip = ZipFile.OpenRead(path);
        byte[] Frame(string name)
        {
            using var source = zip.GetEntry(name)!.Open();
            using var bytes = new MemoryStream();
            source.CopyTo(bytes);
            // 诊断包保存标准空间的原帧。另三档按设备截图路径重新归一化。
            return width == GameResolution.BaseWidth ? bytes.ToArray() : ResolutionReplay.Png(bytes.ToArray(), width, height);
        }
        var entry = Frame("before-click.png");
        var released = Frame("after-click.png");
        var settled = Frame("frame.png");
        // 拖前的可点区域只有改型。即使没有同排参照帮忙纠正，也不能让它以普通型身份进入候选。
        var diagram = DevelopmentMaps.Get(Daughtress.SeriesId).Diagrams.Single(d => d.Id == "123001");
        var target = diagram.Nodes!.Single(n => n.UnitId == Daughtress.UnitId);
        using var locator = new DevelopmentLandmarks(diagram);
        var before = locator.Observe(ImageCodec.DecodePng(entry), target, default);
        Assert.DoesNotContain(before.Candidates, h => h.Node == target && RoadmapViewport.CanSelect(h.Art.CenterX, h.Art.CenterY));
        var request = WorkerRequest();
        // 诊断包止于选点前。用内置素材补充详情页，验证允许打开「全部开发」但没有执行开发。
        var detail = Empty();
        PasteDetailArt(detail, Daughtress.UnitId);
        Paste(detail, request.DevelopAllTemplatePath, 1598, 935);
        var opened = ResolutionReplay.Png(Encode(detail), width, height);
        var adb = new FakeAdbService(entry);
        int reads = 0;
        adb.ScreenshotProvider = () => adb.Taps.Count > 0 ? opened : adb.Swipes.Count == 0 ? entry :
            reads++ == 0 ? released : settled;
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        var saved = new Dictionary<string, byte[]>();
        using var stop = new CancellationTokenSource(DevelopmentSearchBudget.Limit);
        await new DevelopService(auto, log, true).OpenRequestUnitAsync("replay", Daughtress, request,
            ConfigService.ResolvePath(Daughtress.Template), request.DevelopTitleTemplatePath, stop.Token,
            record: (key, png) => saved[key] = png);
        output.WriteLine(string.Join("\n", log.Entries.Select(e => e.Message)));
        var drag = Assert.Single(adb.Swipes);
        Assert.True(drag.X2 > drag.X1);
        var tap = Assert.Single(adb.Taps);
        Assert.InRange(tap.X, 567, 579);
        Assert.InRange(tap.Y, 788, 800);
        Assert.Equal(2, reads);
        Assert.Equal(settled, saved["map-1"]);
        Assert.Equal(opened, saved["detail-1"]);
    }
}
