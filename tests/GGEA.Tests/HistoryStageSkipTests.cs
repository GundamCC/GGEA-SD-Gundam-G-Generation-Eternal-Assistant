using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed class HistoryStageSkipTests
{
    private static string Resource(string file) => ConfigService.ResolvePath("resources/templates/stage/skip/" + file + ".png");
    private static string Fixture(string file) => Path.Combine(AppContext.BaseDirectory, "Fixtures", file + ".png");
    private static byte[] Png(ScreenImage frame) => ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height);

    private static void Paste(ScreenImage frame, string file, int x, int y)
    {
        var image = ImageCodec.DecodePng(File.ReadAllBytes(file));
        for (var row = 0; row < image.Height; row++)
            Buffer.BlockCopy(image.Bgra, row * image.Width * 4, frame.Bgra,
                ((y + row) * frame.Width + x) * 4, image.Width * 4);
    }

    // 入场后标题已淡出。左侧为 X Astray 实际轨道，右侧复用已有体力、次数和按钮截图。
    private static ScreenImage Stage(bool limited = false)
    {
        var frame = ImageCodec.DecodePng(File.ReadAllBytes(Fixture("ApConsumption/ld-zz-hard3-ready")));
        TestImageFactory.PasteBlock(frame.Bgra, frame.Width, 1020, 980, 0, 0, 20);
        Paste(frame, Fixture("Navigation/history-progress-nodes"), 0, 290);
        if (limited)
        {
            TestImageFactory.PasteBlock(frame.Bgra, frame.Width, 260, 120, 1545, 630, 20);
            Paste(frame, Resource("count_limit"), 1590, 680);
        }
        return frame;
    }

    private static async Task<(StageSkipResult Result, FakeAdbService Adb)> Skip(int target, params byte[][] frames)
    {
        var adb = new FakeAdbService(frames[0]);
        var entryFrames = 0;
        if (frames.Length == 1) adb.ReadActiveTick = () => adb.ScreenshotCount * 16000L;
        adb.ScreenshotProvider = () =>
        {
            if (adb.Taps.Count > 0 || frames.Length == 1) return frames[Math.Min(adb.Taps.Count, frames.Length - 1)];
            // 先经过空白过渡帧，下一帧的按钮只出现一次，识别后需立即点选。
            return ++entryFrames switch
            {
                1 => ImageCodec.EncodePng(TestImageFactory.CreateBgra(1920, 1080, 0), 1920, 1080),
                2 => frames[0],
                _ => throw new InvalidOperationException("可点的略过按钮只出现一次。")
            };
        };
        var log = new TestLog();
        var matcher = new TemplateMatcher();
        var ocr = TapToNextOcrSamples.SharedOcr;
        using var automation = new AutomationService(adb, matcher, log, textOcr: ocr);
        var catalog = HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json"));
        var work = catalog.Works.Single(w => w.Id == 7);
        using var vision = new HistoryStageVision(catalog, ConfigService.ResolvePath("resources/templates/stage"), ocr);
        using var numbers = new OnnxStageNumberRecognizer(ocr);
        using var nodes = new StageNodeRecognizer(adb, matcher, log, ConfigService.ResolvePath(new AppConfig().StageNodeTemplateDirectory),
            numberRecognizer: numbers, layout: StageNodeLayout.History);
        bool Expected(ScreenImage frame, CancellationToken ct) =>
            vision.ReadTrackWorkId(frame, ct) == work.Id && nodes.RecognizeSelected(frame, work, ct) is
                { Kind: WorkStageKind.Hard, Position: not null, Number: int number, HasPassed: true } && number == target;
        var service = new StageSkipService(automation, log, new()
        {
            SkipResultTemplatePath = Resource("skip_result"),
            SkipCountLimitTemplatePath = Resource("count_limit"),
            RecoverUnchangedExecutionDialog = true, SkipDialogWaitMs = 0, SettleAfterOkMs = 0,
            SkipResultTimeoutMs = 2500, LateResultRecoveryTimeoutMs = 0, PostSkipTimeoutMs = 1500
        });
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        return (await service.SkipDailyHistoryAsync("replay", layout, Expected, default), adb);
    }

    [Theory]
    [InlineData("main")]
    [InlineData("other-node")]
    [InlineData("disabled")]
    [InlineData("limit")]
    [InlineData("unknown-ap")]
    [InlineData("low-ap")]
    public async Task DoesNotTapWithoutEligibleHistoryHard(string reason)
    {
        var frame = reason == "main"
            ? ImageCodec.DecodePng(File.ReadAllBytes(Fixture("ApConsumption/ld-zz-hard3-ready")))
            : Stage(reason == "limit");
        if (reason == "disabled") TestImageFactory.PasteBlock(frame.Bgra, frame.Width, 255, 72, 1547, 674, 20);
        if (reason == "unknown-ap") TestImageFactory.PasteBlock(frame.Bgra, frame.Width, 126, 32, 1711, 31, 20);
        if (reason == "low-ap") Paste(frame, Fixture("ApConsumption/ap-7-of-157"), 1711, 31);
        var (result, adb) = await Skip(reason == "other-node" ? 1 : 3, Png(frame));
        Assert.False(result.Success);
        Assert.Equal(reason == "low-ap", result.IsApInsufficient);
        Assert.Equal(reason is "limit" or "low-ap", result.IsUnavailable);
        Assert.Equal(reason == "unknown-ap", result.DailyApBudgetUnreadable);
        Assert.Empty(adb.Taps);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DefaultThreeRequiresSettlementAndExhaustedCounter(bool exhausted)
    {
        var reward = TestImageFactory.StageFrame(Resource("skip_result"), 820, 30);
        var preview = new ScreenImage { Width = 1920, Height = 1080, Bgra = TestImageFactory.CreateBgra(1920, 1080, 0) };
        Paste(preview, Fixture("ApConsumption/ld-zz-preview-3"), 560, 205);
        var (result, adb) = await Skip(3, Png(Stage()), Png(preview), reward, Png(Stage(exhausted)));
        Assert.Equal(exhausted, result.Success);
        Assert.Equal(!exhausted, result.AwaitingStageConfirmation);
        Assert.Equal(3, result.ExecutedCount);
        Assert.Equal(3, adb.Taps.Count);
        Assert.Equal((1676, 988), adb.Taps[^1]);
    }

    [Theory]
    [InlineData(1920)]
    [InlineData(1280)]
    public async Task MuMuXAstrayPartialBatchChecksActualBalanceAndNextPreview(int width)
    {
        var directory = Environment.GetEnvironmentVariable("GGEA_TEST_HISTORY_AP_DIR");
        if (string.IsNullOrWhiteSpace(directory)) return;
        byte[] Read(string name) => TestImageFactory.ThroughResolution(File.ReadAllBytes(Path.Combine(directory, name + ".png")), width);
        var (result, adb) = await Skip(1, Read("xhard1"), Read("xpreview1"), Read("reward"), Read("xdone"));
        Assert.True(result.Success, result.Message);
        Assert.Equal(1, result.ExecutedCount);
        Assert.Equal(157, result.RemainingAp);
        Assert.Equal(3, adb.Taps.Count);
        Assert.InRange(adb.Taps[0].X, 1669, 1679);
        Assert.InRange(adb.Taps[0].Y, 705, 715);
        Assert.InRange(adb.Taps[1].X, 1020, 1040);
        Assert.Equal((1676, 988), adb.Taps[2]);
        var numbers = new StageSkipBudget(TapToNextOcrSamples.SharedOcr, ConfigService.Resources);
        foreach (var (name, count, balance) in new[] { ("xpreview", 3, 167), ("xleft", 2, 157) })
        {
            var frame = ImageCodec.DecodePng(Read(name));
            Assert.Equal(count, numbers.Selected(frame, default));
            Assert.Equal(balance, numbers.OriginalAp(frame, default));
            Assert.Equal(137, numbers.ProjectedAp(frame, default));
        }
    }
}
