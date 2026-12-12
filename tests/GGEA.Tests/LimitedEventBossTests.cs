using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>用采集到的卡片和券不足弹窗回放。只允许点击稀有卡略过和取消。</summary>
public sealed class LimitedEventBossTests
{
    private const string Assets = "resources/templates/stage/event/limited_time_event/";
    private static byte[] Frame(params (string Path, int X, int Y)[] parts)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 15);
        foreach (var (path, x, y) in parts)
        {
            var image = ImageCodec.DecodePng(File.ReadAllBytes(ConfigService.ResolvePath(path)));
            for (int row = 0; row < image.Height; row++)
                Buffer.BlockCopy(image.Bgra, row * image.Width * 4, pixels,
                    ((y + row) * 1920 + x) * 4, image.Width * 4);
        }
        return ImageCodec.EncodePng(pixels, 1920, 1080);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LockedBossThenSupplyStayOnStoryWithoutSendingInput(bool missingLink)
    {
        byte[] Load(int n) => File.ReadAllBytes(ConfigService.ResolvePath(missingLink
            ? "Fixtures/Navigation/limited-story-locked-missing-link.png"
            : $"Fixtures/Navigation/limited-story-locked-{n}.png"));
        var first = Load(1);
        // 两个入口分别在自己的唯一一帧识别锁标，均不能发送输入。
        var frames = new Queue<byte[]>(new[] { first, Load(2) });
        var device = new FakeAdbService(first) { ScreenshotProvider = frames.Dequeue };
        var log = new TestLog();
        using var automation = new AutomationService(device, new TemplateMatcher(), log);
        using var ocr = new OnnxTextRecognizer();
        Assert.False(await new LimitedEventBossService(automation, ocr, log, "test").RunAsync(FierceEnemyDifficulty.EXPERT, default));
        Assert.Single(frames);
        Assert.False(await new MedalExchangeService(automation, ocr, log, "test").RunAsync(default));
        Assert.Empty(frames);
        Assert.Empty(device.Taps);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OtherTaskPageDoesNotAuthorizeEntry(bool bossTask)
    {
        var frame = Frame((Assets + (bossTask ? "medal_supply_title.png" : "boss.png"), 218, 10));
        var device = new FakeAdbService(frame);
        var log = new TestLog();
        using var automation = new AutomationService(device, new TemplateMatcher(), log);
        using var ocr = new OnnxTextRecognizer();
        await Assert.ThrowsAsync(bossTask ? typeof(InvalidOperationException) : typeof(MedalRecognitionException), () => bossTask
            ? new LimitedEventBossService(automation, ocr, log, "serial").RunAsync(FierceEnemyDifficulty.EXPERT, default)
            : new MedalExchangeService(automation, ocr, log, "serial").RunAsync(default));
        Assert.Empty(device.Taps);
        Assert.Empty(device.Swipes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RareExpertPrecedesNormalAndClosesInsufficientDialog(bool fromBoss)
    {
        var story = Frame((Assets + "story.png", 210, 3));
        var boss = Frame((Assets + "boss.png", 219, 8), ("Fixtures/Navigation/event-card.png", 975, 120));
        var dialog = Frame(("Fixtures/Navigation/event-dialog.png", 423, 165));
        var log = new TestLog();
        var device = new FakeAdbService(story);
        var transition = Frame();
        int previousStep = -1, samples = 0;
        device.ScreenshotProvider = () =>
        {
            int step = device.Taps.Count;
            if (step != previousStep) { previousStep = step; samples = 0; }
            samples++;
            if (samples == 2 && step == 0) return fromBoss ? boss : story;
            if (samples <= 3) return transition;
            return (step + (fromBoss ? 1 : 0)) switch { 0 => story, 2 => dialog, _ => boss };
        };
        using var automation = new AutomationService(device, new TemplateMatcher(), log);
        using var ocr = new OnnxTextRecognizer();
        await new LimitedEventBossService(automation, ocr, log, "serial").RunAsync(FierceEnemyDifficulty.NORMAL, default);
        Assert.Equal(fromBoss ? 2 : 3, device.Taps.Count);
        Assert.InRange(device.Taps[^2].X, 1390, 1470);
        Assert.InRange(device.Taps[^2].Y, 400, 460);
        Assert.InRange(device.Taps[^1].X, 710, 825);
    }

    /// <summary>常驻最大次数、结算后出现稀有、稀有只执行一次，直到关闭不足弹窗。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachResultRechecksRareAndOnlyRegularSelectsMaximum(bool initiallyOffscreen)
    {
        var story = Frame((Assets + "story.png", 210, 3));
        var regular = Frame((Assets + "boss.png", 219, 8), ("Fixtures/Navigation/event-regular-card.png", 975, 135));
        var cardOnly = Frame(("Fixtures/Navigation/event-regular-card.png", 975, 135));
        var rare = Frame((Assets + "boss.png", 219, 8), ("Fixtures/Navigation/event-card.png", 975, 120));
        var insufficient = Frame(("Fixtures/Navigation/event-dialog.png", 423, 165));
        byte[] Dialog(bool maxSelected) => Frame((Assets + "ticket_dialog.png", 740, 312),
            ("resources/templates/dialog/cancel.png", 588, 790),
            ("resources/templates/dialog/execute.png", 966, 787),
            ("resources/templates/develop/button/set_max_button" + (maxSelected ? "_disabled" : "") + ".png", 1257, 431));
        // 可执行弹窗也会以红字显示扣券后的余额。
        var projected = ImageCodec.DecodePng(Dialog(false));
        for (int y = 620; y < 632; y++)
        for (int x = 1300; x < 1360; x++)
            projected.Bgra[(y * projected.Width + x) * 4 + 2] = 255;
        var initial = ImageCodec.EncodePng(projected.Bgra, projected.Width, projected.Height);
        var maximum = Dialog(true);
        var result = Frame(("resources/templates/stage/skip/skip_result.png", 820, 30),
            ("resources/templates/dialog/button_ok.png", 1491, 927));
        byte[][] screens = [story, regular, initial, maximum, result, rare, maximum, result, regular, insufficient, regular];
        int firstPreview = 0, secondPreview = 0, cardFrames = 0;
        var device = new FakeAdbService(story);
        var listWithoutTarget = Frame((Assets + "boss.png", 219, 8));
        device.ScreenshotProvider = () => initiallyOffscreen && device.Taps.Count == 1 && device.Swipes.Count == 0
            ? listWithoutTarget : device.Taps.Count switch
            {
                1 when initiallyOffscreen && device.Swipes.Count == 1 => cardFrames++ == 0 ? cardOnly : listWithoutTarget,
                4 when firstPreview++ < 3 => rare,
                7 when secondPreview++ < 3 => regular,
                _ => screens[device.Taps.Count]
            };
        using var ocr = new OnnxTextRecognizer();
        var log = new TestLog();
        using var automation = new AutomationService(device, new TemplateMatcher(), log);
        await new LimitedEventBossService(automation, ocr, log, "serial").RunAsync(FierceEnemyDifficulty.EXPERT, default);
        Assert.Equal(initiallyOffscreen ? 1 : 0, device.Swipes.Count);
        Assert.Equal(10, device.Taps.Count);
        Assert.Equal((1674, 989), device.Taps[4]);
        Assert.Equal(device.Taps[4], device.Taps[7]);
        Assert.InRange(device.Taps[2].X, 1280, 1360);
        Assert.InRange(device.Taps[3].X, 1100, 1190);
        Assert.InRange(device.Taps[6].X, 1100, 1190);
        Assert.InRange(device.Taps[9].X, 710, 825);
    }

    [Fact]
    public async Task DroppedRareCardTapRetriesOnlyNavigationAndExecutesOneTicketOnce()
    {
        var rare = Frame((Assets + "boss.png", 219, 8), ("Fixtures/Navigation/event-card.png", 975, 120));
        var ready = Frame((Assets + "ticket_dialog.png", 740, 312),
            ("resources/templates/dialog/cancel.png", 588, 790),
            ("resources/templates/dialog/execute.png", 966, 787),
            ("resources/templates/develop/button/set_max_button_disabled.png", 1257, 431));
        var result = Frame(("resources/templates/stage/skip/skip_result.png", 820, 30),
            ("resources/templates/dialog/button_ok.png", 1491, 927));
        var insufficient = Frame(("Fixtures/Navigation/event-dialog.png", 423, 165));
        var device = new FakeAdbService(rare);
        var previews = 0;
        device.ScreenshotProvider = () => device.Taps.Count switch
        {
            2 => ready,
            3 when ++previews > 2 => result,
            5 => insufficient,
            _ => rare
        };
        var log = new TestLog();
        using var automation = new AutomationService(device, new TemplateMatcher(), log);
        using var ocr = new OnnxTextRecognizer();
        Assert.True(await new LimitedEventBossService(automation, ocr, log, "test").RunAsync(FierceEnemyDifficulty.NORMAL, default));
        Assert.Equal(6, device.Taps.Count);
        Assert.Equal(device.Taps[0], device.Taps[1]);
        Assert.InRange(device.Taps[2].X, 1100, 1190);
        Assert.Equal((1674, 989), device.Taps[3]);
        Assert.InRange(device.Taps[5].X, 710, 825);
    }

    [Fact]
    public async Task BossReturnRetriesDroppedBackOnce()
    {
        var boss = Frame((Assets + "boss.png", 219, 8), ("resources/templates/stage/history_back.png", 20, 8));
        var story = Frame((Assets + "story.png", 210, 3));
        var device = new FakeAdbService(boss);
        device.ScreenshotProvider = () => device.Taps.Count < 2 ? boss : story;
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        await new EventStagesService(automation, "serial").ReturnFromBossAsync(default);
        Assert.Equal(2, device.Taps.Count);
        Assert.Equal(device.Taps[0], device.Taps[1]);
    }

    [Fact]
    public async Task StoryEntryRetriesWhenFirstTapLeavesStoryVisible()
    {
        var story = Frame((Assets + "story.png", 210, 3));
        var boss = Frame((Assets + "boss.png", 219, 8), ("Fixtures/Navigation/event-card.png", 975, 120));
        var dialog = Frame(("Fixtures/Navigation/event-dialog.png", 423, 165));
        var device = new FakeAdbService(story);
        device.ScreenshotProvider = () => device.Taps.Count switch { 0 or 1 => story, 3 => dialog, _ => boss };
        var log = new TestLog();
        using var automation = new AutomationService(device, new TemplateMatcher(), log);
        using var ocr = new OnnxTextRecognizer();
        Assert.True(await new LimitedEventBossService(automation, ocr, log, "serial").RunAsync(FierceEnemyDifficulty.NORMAL, default));
        Assert.Equal(4, device.Taps.Count);
        Assert.Equal((1650, 314), device.Taps[0]);
        Assert.Equal(device.Taps[0], device.Taps[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DifferentPosterWithLockedExpertCardSkipsWithoutInput(bool delayedResult)
    {
        var frame = ImageCodec.DecodePng(Frame(("Fixtures/Navigation/event-regular-card.png", 975, 135)));
        var title = ImageCodec.DecodePng(File.ReadAllBytes(ConfigService.ResolvePath(Assets + "boss.png")));
        for (int y = 0; y < title.Height; y++)
        for (int x = 0; x < title.Width; x++)
        {
            int src = (y * title.Width + x) * 4;
            int dst = ((y + 8) * frame.Width + x + 219) * 4;
            bool white = title.Bgra[src + 3] == 255 && title.Bgra[src] > 195 &&
                title.Bgra[src + 1] > 195 && title.Bgra[src + 2] > 195;
            frame.Bgra[dst] = white ? (byte)255 : (byte)210;
            frame.Bgra[dst + 1] = white ? (byte)255 : (byte)70;
            frame.Bgra[dst + 2] = white ? (byte)255 : (byte)25;
        }
        using var ocr = new OnnxTextRecognizer();
        var difficulty = FierceEnemyDifficulty.EXPERT;
        var label = new FierceEnemyDifficultyRecognizer(ocr, new(1035, 128, 125, 776)).Find(frame, difficulty);
        Assert.NotNull(label);
        DismantleEntryTests.Paste(frame.Bgra, "resources/templates/stage/history_boss_lock.png", 1415, label.Value.Y + 100);
        var list = ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height);
        var result = Frame(("resources/templates/stage/skip/skip_result.png", 820, 30),
            ("resources/templates/dialog/button_ok.png", 1491, 927));
        var device = new FakeAdbService(list);
        var reads = 0;
        device.ScreenshotProvider = () => delayedResult && ++reads > 1 && device.Taps.Count == 0 ? result : list;
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        var service = new LimitedEventBossService(automation, ocr, new TestLog(), "replay");
        Assert.False(await service.RunAsync(difficulty, default));
        Assert.True(service.SkipLockedOnList);
        if (delayedResult) Assert.Equal((1674, 989), Assert.Single(device.Taps));
        else Assert.Empty(device.Taps);
        Assert.Empty(device.Swipes);
    }

    [Fact]
    public void RegularDifficultyIsReadableAtEventCardScale()
    {
        var frame = ImageCodec.DecodePng(Frame(("Fixtures/Navigation/event-card.png", 975, 120)));
        using var ocr = new OnnxTextRecognizer();
        var labels = new FierceEnemyDifficultyRecognizer(ocr, new(1035, 128, 125, 776));
        Assert.NotNull(labels.Find(frame, FierceEnemyDifficulty.EXPERT));
        Assert.Null(labels.Find(frame, FierceEnemyDifficulty.HARD));
    }
}
