using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>强敌来袭与同名特殊模式可同时出现在事件左栏。只用内存回放，诊断包留在本机。</summary>
public sealed class FierceEnemyBannerReplayTests
{
    private const string ReplayVariable = "GGEA_TEST_FIERCE_BANNER_ZIP";

    private sealed class ReplayTheoryAttribute : TheoryAttribute
    {
        public ReplayTheoryAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ReplayVariable)))
                Skip = $"本机回放需设置 {ReplayVariable}";
        }
    }

    private static FierceEnemyAssaultRecognizer Recognizer() =>
        new(ConfigService.ResolvePath(FierceEnemyAssaultService.EntryTemplate));

    private static byte[] Read(ZipArchive zip, string name, int width)
    {
        using var input = (zip.GetEntry(name) ?? throw new InvalidDataException(name)).Open();
        using var png = new MemoryStream();
        input.CopyTo(png);
        return TestImageFactory.ThroughResolution(png.ToArray(), width);
    }

    // 诊断包在点击前已经停止。选中后的卡片取自仓库既有实机裁剪，按钮沿用游戏素材。
    internal static byte[] EventFrame(bool title = true, bool selected = true, bool button = true)
    {
        var left = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "Navigation", "fierce-event-left.png")));
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        for (var y = title ? 0 : 120; y < (selected ? left.Height : 120); y++)
            Buffer.BlockCopy(left.Bgra, y * left.Width * 4, pixels, y * 1920 * 4, left.Width * 4);
        if (button) DismantleEntryTests.Paste(pixels, FierceEnemyAssaultEntryService.ButtonTemplate, 1496, 832);
        return ImageCodec.EncodePng(pixels, 1920, 1080);
    }

    [ReplayTheory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task Montero_TapsTiltedNormalCardThenWaitsForSelectionBeforeEntering(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var first = Read(zip, "frame.png", width);
        var stale = Read(zip, "recovery.png", width);
        var waiting = TestImageFactory.ThroughResolution(EventFrame(button: false), width);
        var ready = TestImageFactory.ThroughResolution(EventFrame(title: false), width);
        // 旧帧中按钮属于大规模攻略战。等左栏真正切到普通强敌，再允许点击只出现一帧的按钮。
        var adb = new FakeAdbService(first);
        adb.EnqueueScreenshots(stale, waiting, ready, waiting);
        var taps = new List<int>();
        adb.TapFailure = (_, _) => { taps.Add(adb.ScreenshotCount); return null; };
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        var selected = await new FierceEnemyAssaultService(automation, log).SelectFromEventAsync("test");
        Assert.True(selected.Success, selected.Message);
        var normal = Assert.Single(adb.Taps);
        Assert.InRange(normal.X, 150, 340);
        Assert.InRange(normal.Y, 145, 245);
        var entry = new FierceEnemyAssaultEntryService(automation, log, new(TapToNextOcrSamples.SharedOcr));
        Assert.True(await entry.EnterAsync("test"));
        Assert.Equal(new[] { 1, 4 }, taps);
        Assert.InRange(adb.Taps[1].X, 1673, 1677);
        Assert.InRange(adb.Taps[1].Y, 889, 893);
    }

    [ReplayTheory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public void SpecialCardWithSelectionArrowIsNeverTheOrdinaryEntry(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var frame = ImageCodec.DecodePng(Read(zip, "frame.png", 1920));
        // 移去第一行普通卡，将原有青色箭头移至第三行特殊模式，保留右侧通用按钮。
        TestImageFactory.PasteBlock(frame.Bgra, 1920, 385, 165, 0, 115, 20);
        for (var y = 0; y < 56; y++)
            Buffer.BlockCopy(frame.Bgra, (660 + y) * 1920 * 4, frame.Bgra, (483 + y) * 1920 * 4, 54 * 4);
        TestImageFactory.PasteBlock(frame.Bgra, 1920, 54, 56, 0, 660, 20);
        var special = ImageCodec.DecodePng(TestImageFactory.ThroughResolution(
            ImageCodec.EncodePng(frame.Bgra, 1920, 1080), width));
        var recognizer = Recognizer();
        Assert.Null(recognizer.Match(special, default));
        Assert.False(recognizer.IsAssaultSelected(special, default));
    }

    [Fact]
    public async Task ArrowOnAnotherRowOrMissingSubtitle_NeverEntersAndHonorsCancellation()
    {
        var card = ImageCodec.DecodePng(EventFrame());
        var recognizer = Recognizer();
        Assert.True(recognizer.IsAssaultSelected(card, default));
        // 只平移选中箭头。原标题、普通强敌卡和右下按钮仍在，不能据此点击。
        for (var y = 0; y < 56; y++)
            Buffer.BlockCopy(card.Bgra, (342 + y) * 1920 * 4, card.Bgra, (497 + y) * 1920 * 4, 52 * 4);
        TestImageFactory.PasteBlock(card.Bgra, 1920, 52, 56, 0, 342, 20);
        Assert.NotNull(recognizer.Match(card, default));
        Assert.False(recognizer.IsAssaultSelected(card, default));
        var adb = new FakeAdbService(ImageCodec.EncodePng(card.Bgra, 1920, 1080));
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        var entry = new FierceEnemyAssaultEntryService(automation, log, new(TapToNextOcrSamples.SharedOcr), timeoutMs: 500);
        Assert.False(await entry.EnterAsync("test"));
        Assert.Empty(adb.Taps);
        Assert.Contains(log.Entries, x => x.Message.Contains("未确认选中箭头指向普通卡"));
        using var cancel = new CancellationTokenSource();
        adb.BeforeScreenshotAsync = (_, _) => { cancel.Cancel(); return Task.CompletedTask; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => entry.EnterAsync("test", cancel.Token));
        Assert.Empty(adb.Taps);

        var noSubtitle = ImageCodec.DecodePng(EventFrame());
        TestImageFactory.PasteBlock(noSubtitle.Bgra, 1920, 184, 18, 161, 372, 30);
        Assert.Null(recognizer.Match(noSubtitle, default));
        Assert.False(recognizer.IsAssaultSelected(noSubtitle, default));
    }

    [Fact]
    public void TwoOrdinaryRows_AreAmbiguousEvenWithOneSelectionArrow()
    {
        var frame = ImageCodec.DecodePng(EventFrame());
        for (var y = 300; y < 416; y++)
            Buffer.BlockCopy(frame.Bgra, (y * 1920 + 55) * 4, frame.Bgra, ((y + 160) * 1920 + 55) * 4, 320 * 4);
        Assert.Null(Recognizer().Match(frame, default));
    }
}
