using System.IO;
using GGEA.App.Automation;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed class UnitInfoTitleTests
{
    private const string Title = "resources/templates/upgrade/title_unit_info.png";
    private const string Source = "GGEA_TEST_UNIT_INFO_FRAME";

    // 外部原帧只读。无原帧时用项目已有标题、等级行和按钮模拟透亮背景，仍须走笔画复核。
    internal static byte[] Frame(int width)
    {
        if (Environment.GetEnvironmentVariable(Source) is { Length: > 0 } path)
            return TestImageFactory.ThroughResolution(File.ReadAllBytes(path), width);
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        DismantleEntryTests.Paste(pixels, Title, 217, 17);
        DismantleEntryTests.Paste(pixels, "resources/templates/stage/history_back.png", 80, 27);
        DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/button_lv_upgrade.png", 1599, 324);
        for (int y = 17; y < 82; y++)
        for (int x = 217; x < 484; x++)
        {
            int i = (1920 * y + x) * 4;
            for (int c = 0; c < 3; c++) pixels[i + c] = Math.Max(pixels[i + c], (byte)140);
        }
        var levels = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Upgrade/unit_levels.png")));
        for (int y = 0; y < 66; y++)
            Buffer.BlockCopy(levels.Bgra, (66 + y) * 180 * 4, pixels, ((306 + y) * 1920 + 1328) * 4, 180 * 4);
        return TestImageFactory.ThroughResolution(ImageCodec.EncodePng(pixels, 1920, 1080), width);
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task UnitInfoReplay_CurrentAndMaximumRequireTheRightButton(int width)
    {
        var png = Frame(width);
        var screen = ImageCodec.DecodePng(png);
        var titles = new TemplateImages(Title);
        var matcher = new TemplateMatcher();
        var real = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Source));
        if (width == 1920)
        {
            Assert.Null(titles.Match(matcher, screen, .85, UnitInfoTitle.Area));
            if (real)
            {
                var t = titles.Primary;
                var old = matcher.MatchCandidate(screen.Bgra, 1920, 1080, t.Bgra, t.Width, t.Height, .85, UnitInfoTitle.Area, default);
                Assert.InRange(old!.Confidence, .8415, .8417);
            }
        }
        var verified = Assert.IsType<TemplateMatchResult>(UnitInfoTitle.Review(titles, screen, .90, default));
        Assert.InRange(verified.X, 216, 218);
        Assert.InRange(verified.Y, 16, 18);
        Assert.True(verified.Confidence >= .90);

        var adb = new FakeAdbService(png);
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, matcher, new TestLog(), textOcr: ocr);
        var upgrade = new UnitUpgradeService(automation, ocr);
        var result = await upgrade.WaitForUnitAsync("test", default);
        Assert.Equal((1, real ? 70 : 60), (result.Current, result.Maximum));
        Assert.InRange(result.Button.CenterX, 1658, 1665);
        Assert.Equal(1, adb.ScreenshotCount);
        Assert.Empty(adb.Taps);
        // 可读的标题和等级不能替代操作按钮。
        for (var y = 292; y < 407; y++) Array.Clear(screen.Bgra, (y * 1920 + 1525) * 4, 310 * 4);
        Assert.Null(upgrade.ReadUnit(screen, default));
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task UnitInfoReplay_HomeChecksNewFrameAndDoesNotRepeatBack(int width)
    {
        var png = Frame(width);
        var unit = ImageCodec.DecodePng(png);
        // 模拟主画面底栏消失时才会走到的左上角返回分支，保留原图供输入前复核。
        var noFooter = (byte[])unit.Bgra.Clone();
        Array.Clear(noFooter, 1920 * 978 * 4, 1920 * 102 * 4);
        var adb = new FakeAdbService(ImageCodec.EncodePng(noFooter, 1920, 1080));
        var observation = await new MainScreenDetector(adb, new TemplateMatcher(), new TestLog())
            .ObserveAsync("test", true, default);
        using var path = new HomeRecoveryPath(null);
        var exit = Assert.IsType<HomeRecoveryPath.Exit>(path.Next(observation, true, null, default));
        Assert.Equal(HomeRecoveryPath.Page.Unit, exit.Page);
        Assert.InRange(exit.Button.CenterX, 118, 126);
        Assert.True(path.StillOnPage(exit, unit, default));
        using var origin = new HomeRecoveryPath(null);
        Assert.Null(origin.Next(observation, true, unit, default));
        path.Sent(exit);
        Assert.Null(path.Next(observation, true, null, default));
        Array.Clear(unit.Bgra, 0, 108 * 1920 * 4);
        Assert.False(path.StillOnPage(exit, unit, default));
    }

    [Theory]
    [InlineData("dim")]
    [InlineData("white")]
    [InlineData("missing-last")]
    [InlineData("upgrade")]
    [InlineData("unit-detail")]
    public void RejectsCoveredOrDifferentTitles(string kind)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        DismantleEntryTests.Paste(pixels, kind switch
        {
            "upgrade" => "resources/templates/upgrade/title_upgrade.png",
            "unit-detail" => "resources/templates/develop/delivery/unit_detail.png",
            _ => Title
        }, 217, 17);
        for (int y = 17; y < 82; y++)
        for (int x = 217; x < 484; x++)
        {
            int i = (y * 1920 + x) * 4;
            if (kind == "dim") for (var c = 0; c < 3; c++) pixels[i + c] /= 2;
            if (kind == "white" || kind == "missing-last" && x > 416) Array.Fill(pixels, (byte)245, i, 3);
        }
        var frame = new ScreenImage { Bgra = pixels, Width = 1920, Height = 1080 };
        var titles = new TemplateImages(Title, includeLowResolution: true);
        Assert.Null(UnitInfoTitle.Match(titles, new(), frame, UnitInfoTitle.Area, .85, default));
    }
}
