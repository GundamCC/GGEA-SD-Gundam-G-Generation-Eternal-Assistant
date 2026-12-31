using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>机体获得演出后还有一次领取结果。只在本机读取诊断包，缺失的前后页使用已有素材。</summary>
public sealed class GiftResultReplayTests
{
    private const string ReplayVariable = "GGEA_TEST_GIFT_RESULT_ZIP";
    private const string Collect = "resources/templates/gift/button_collect_all.png";
    private const string Disabled = "resources/templates/gift/button_collect_all_disabled.png";
    private const string Ok = "resources/templates/dialog/button_ok.png";
    private const string Close = "resources/templates/common/close.png";

    private sealed class ReplayTheoryAttribute : TheoryAttribute
    {
        public ReplayTheoryAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ReplayVariable)))
                Skip = $"本机回放需设置 {ReplayVariable}";
        }
    }

    private static byte[] Read(ZipArchive zip, string name, int width)
    {
        using var stream = (zip.GetEntry(name) ?? throw new InvalidDataException(name)).Open();
        using var png = new MemoryStream();
        stream.CopyTo(png);
        return TestImageFactory.ThroughResolution(png.ToArray(), width);
    }

    private static byte[] Frame(int width, string path, int x, int y)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        DismantleEntryTests.Paste(pixels, path, x, y);
        return TestImageFactory.ThroughResolution(ImageCodec.EncodePng(pixels, 1920, 1080), width);
    }

    private static Task<bool> Run(AutomationService automation, TestLog log, int timeoutMs = 10000) =>
        new GiftService(automation, log).CollectGiftsAsync("test", new UiLayout
        {
            Anchors = [new() { Name = "navGift", X = 34, Y = 505, Width = 160, Height = 120 }]
        }, new UiLayout(), ConfigService.ResolvePath(Collect), ConfigService.ResolvePath(Disabled),
            ConfigService.ResolvePath(Ok), ConfigService.ResolvePath(Close), 0, 0, timeoutMs);

    private static void AssertCenter((int X, int Y) tap, int x, int y)
    {
        Assert.InRange(tap.X, x - 3, x + 3);
        Assert.InRange(tap.Y, y - 3, y + 3);
    }

    [ReplayTheory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task Collect_AnimationThenReceipt_UsesEachLiveButtonOnce(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var adb = new FakeAdbService(Frame(width, Collect, 967, 934));
        // 初次确认取自日志坐标。演出只有一帧，点完结果后旧弹窗残留，不得再点。
        adb.EnqueueScreenshots(Frame(width, Ok, 1196, 949), Read(zip, "before-click.png", width),
            Read(zip, "after-click.png", width), Read(zip, "first-failure.png", width),
            Frame(width, "Fixtures/Rewards/gift_empty_footer.png", 0, 880));
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log,
            textOcr: TapToNextOcrSamples.SharedOcr);
        Assert.True(await Run(automation, log));
        Assert.Equal(6, adb.Taps.Count);
        AssertCenter(adb.Taps[0], 114, 565);
        AssertCenter(adb.Taps[1], 1148, 994);
        AssertCenter(adb.Taps[2], 1379, 1011);
        AssertCenter(adb.Taps[3], 959, 1027);
        AssertCenter(adb.Taps[4], 960, 995);
        AssertCenter(adb.Taps[5], 772, 995);
    }

    [ReplayTheory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task AnimationFirst_RejectsUnrelatedOkThenUsesFirstActualReceipt(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var adb = new FakeAdbService(Frame(width, Collect, 967, 934));
        // 这份机体演出右缘高光与低阈值 OK 相似。演出后又插入一次没有结果身份的通用 OK。
        adb.EnqueueScreenshots(Read(zip, "before-click.png", width), Frame(width, Ok, 777, 933),
            Read(zip, "after-click.png", width), Frame(width, "Fixtures/Rewards/gift_empty_footer.png", 0, 880));
        var tapFrames = new List<int>();
        adb.TapFailure = (_, _) => { tapFrames.Add(adb.ScreenshotCount); return null; };
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log,
            textOcr: TapToNextOcrSamples.SharedOcr);
        Assert.True(await Run(automation, log));
        Assert.Equal(new[] { 0, 1, 2, 4, 5 }, tapFrames);
        AssertCenter(adb.Taps[2], 959, 1027);
        AssertCenter(adb.Taps[3], 960, 995);
    }

    [ReplayTheory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task Recovery_ClosesReceiptThenGiftListAndConfirmsHome(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var adb = new FakeAdbService(Read(zip, "frame.png", width));
        var footer = Frame(width, "Fixtures/Rewards/gift_empty_footer.png", 0, 880);
        var home = Frame(width, MainScreenDetector.DefaultOptions.ActivatedTemplatePath, 20, 978);
        adb.EnqueueScreenshots(Read(zip, "final.png", width), footer, footer, home, home);
        var log = new TestLog();
        var nav = new MainScreenNavigator(new MainScreenDetector(adb, new TemplateMatcher(), log), adb, log);
        Assert.True(await nav.RecoverAfterFailureAsync("test", 15000, 0, 165, 1032, default, 1));
        Assert.Equal(3, adb.Taps.Count);
        AssertCenter(adb.Taps[0], 960, 995);
        AssertCenter(adb.Taps[1], 772, 995);
        Assert.Equal((165, 1032), adb.Taps[2]);
        Assert.Equal(6, adb.ScreenshotCount);
    }

    [ReplayTheory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public void ReceiptWithLateButton_WaitsForIdentityAndNeverReusesCoordinates(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var titleOnly = ImageCodec.DecodePng(Read(zip, "after-click.png", width));
        TestImageFactory.PasteBlock(titleOnly.Bgra, 1920, 440, 180, 740, 900, 20);
        var lateButton = ImageCodec.DecodePng(Read(zip, "frame.png", width));
        TestImageFactory.PasteBlock(lateButton.Bgra, 1920, 275, 122, 823, 29, 20);
        var dialog = new GiftResultDialogRecognizer();
        Assert.Null(dialog.ObserveRecovery(lateButton, default));
        Assert.True(dialog.ObserveRecovery(titleOnly, default) is { Button: null });
        Assert.True(dialog.ObserveRecovery(lateButton, default) is { Button: not null });
        Assert.True(dialog.ObserveRecovery(lateButton, default) is { Button: null });
    }

    [ReplayTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadOnlyOrUnrelatedOk_NeverConfirms(bool readOnly)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var adb = new FakeAdbService(readOnly ? Read(zip, "frame.png", 1920) : Frame(1920, Ok, 777, 933));
        var home = Frame(1920, MainScreenDetector.DefaultOptions.ActivatedTemplatePath, 20, 978);
        adb.EnqueueScreenshots(home, home);
        var log = new TestLog();
        var nav = new MainScreenNavigator(new MainScreenDetector(adb, new TemplateMatcher(), log), adb, log);
        if (readOnly)
        {
            Assert.True(await nav.WaitForMainScreenAsync("test", 15000, 1));
            Assert.Empty(adb.Taps);
        }
        else
        {
            Assert.True(await nav.RecoverAfterFailureAsync("test", 15000, 0, 165, 1032, default, 1));
            Assert.Equal((165, 1032), Assert.Single(adb.Taps));
        }
    }

    [ReplayTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StuckOrMissingOk_StopsWithoutRepeatingCollection(bool missing)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var adb = new FakeAdbService(Frame(1920, Collect, 967, 934));
        var panel = ImageCodec.DecodePng(Read(zip, "frame.png", 1920));
        if (missing) TestImageFactory.PasteBlock(panel.Bgra, 1920, 440, 180, 740, 900, 20);
        adb.EnqueueScreenshots(ImageCodec.EncodePng(panel.Bgra, 1920, 1080));
        adb.ReadActiveTick = () => adb.ScreenshotCount * 12000L;
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        Assert.False(await Run(automation, log));
        Assert.Equal(missing ? 2 : 3, adb.Taps.Count);
        Assert.Contains(log.Entries, entry => entry.Message.Contains("仍停留在领取结果弹窗"));
    }
}
