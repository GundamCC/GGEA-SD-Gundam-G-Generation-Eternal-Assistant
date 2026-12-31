using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>从本机诊断包回放 G 复国 NORMAL 16 通关奖励及关窗后的 HARD 1。截图不随工程分发。</summary>
public sealed partial class SeriesClearReplayTests
{
    private const string ReplayVariable = "GGEA_TEST_SERIES_CLEAR_ZIP";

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

    [ReplayTheory]
    [InlineData(1280, 2, false)]
    [InlineData(1600, 2, false)]
    [InlineData(1920, 2, false)]
    [InlineData(2560, 2, false)]
    [InlineData(1920, 2, true)]
    [InlineData(1920, 1, false)]
    [InlineData(1920, 0, false)]
    public async Task SeriesClear_OnlyCreditsNormal16AfterFreshHard1(int width, int closesOnTap, bool atEntry)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var before = Read(zip, "before-click.png", width);
        var after = Read(zip, "after-click.png", width);
        var failure = Read(zip, "frame.png", width);
        var recovery = Read(zip, "recovery.png", width);
        var hard = Read(zip, "final.png", width);
        var adb = new FakeAdbService(hard);
        var inputs = new List<(int Frame, long Time)>();
        adb.TapFailure = (_, _) => { inputs.Add((adb.ScreenshotCount, Stopwatch.GetTimestamp())); return null; };
        int freshFrames = 0, lingering = 0;
        adb.ScreenshotProvider = () =>
        {
            // 先让入口检查和第一帧节点观察见到选关页，再插入迟到的系列通关层。
            // 遮罩前后即使是同一编号，也必须重新确认。首击生效时提示只出现一帧。
            if (!atEntry && adb.ScreenshotCount <= 2) return hard;
            if (adb.Taps.Count == 0) return before;
            if (closesOnTap > 0 && adb.Taps.Count >= closesOnTap)
            {
                if (closesOnTap == 2 && lingering++ == 0) return recovery;
                freshFrames++;
                return hard;
            }
            return adb.ScreenshotCount switch { 4 => after, 5 => failure, _ => recovery };
        };

        var log = new TestLog();
        var matcher = new TemplateMatcher();
        var ocr = TapToNextOcrSamples.SharedOcr;
        using var automation = new AutomationService(adb, matcher, log, textOcr: ocr);
        using var numbers = new OnnxStageNumberRecognizer(ocr);
        using var nodes = new StageNodeRecognizer(adb, matcher, log,
            ConfigService.ResolvePath(new AppConfig().StageNodeTemplateDirectory), numberRecognizer: numbers);
        var stage = new StageService(automation, new FakeStageWorkRecognizer(), log, nodeRecognizer: nodes);
        var work = new HardStagesService(log).Load(ConfigService.ResolvePath("resources/hard_stages.json"))
            .HardStages.Single(w => w.Work == "Reconguista in G").ForProgress(false);

        // 诊断包始于第 16 战之后。用日志中的普通关顺序提供先前结算，从该处起复用生产读图与队列计数。
        var visits = new List<WorkStagePosition>();
        static StageNodeRecognition Normal(int number) => new(0, 0, WorkStageKind.Normal, number,
            WorkStageNodeState.Incomplete, new(WorkStageKind.Normal, number, number), "普通关卡");
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(Normal(1)), async (entry, ct) =>
        {
            if (visits.Count < 16) return Normal(visits.Count + 1);
            return await stage.ProgressReader.ReadAfterBattleAsync("replay", entry, ct, Normal(16));
        }, (node, _) =>
        {
            Assert.Equal(WorkStageNodeState.Incomplete, node.State);
            Assert.NotNull(node.Position);
            visits.Add(node.Position);
            return Task.FromResult(node.Kind == WorkStageKind.Normal
                ? new AutoProgressBattleResult(true, "已返回选关页")
                : new AutoProgressBattleResult(false, "已接续 HARD 1，回放到此停止"));
        });

        var result = await runner.RunAsync([work], _ => { }, default);
        Assert.False(result.Completed);
        Assert.Equal(0, result.CompletedWorks);
        Assert.Equal(Enumerable.Range(1, 16).Select(n => new WorkStagePosition(WorkStageKind.Normal, n, n)),
            visits.Take(16));
        Assert.False(stage.Context.IsReliable);
        Assert.Empty(adb.Swipes);
        Assert.Equal(closesOnTap == 1 ? 1 : 2, inputs.Count);
        Assert.Equal(atEntry ? 1 : 3, inputs[0].Frame);
        Assert.All(adb.Taps, tap =>
        {
            Assert.InRange(tap.X, 958, 961);
            Assert.InRange(tap.Y, 955, 959);
        });
        if (inputs.Count == 2)
            Assert.True(Stopwatch.GetElapsedTime(inputs[0].Time, inputs[1].Time).TotalMilliseconds >= GameTiming.RecognitionIntervalMs);
        if (closesOnTap == 0)
        {
            Assert.Contains("等待关卡奖励关闭超时", result.Message);
            Assert.Equal(16, visits.Count);
            Assert.Equal(15, result.CompletedStages);
            return;
        }
        Assert.Equal("已接续 HARD 1，回放到此停止", result.Message);
        Assert.True(freshFrames >= 2);
        Assert.Equal(new WorkStagePosition(WorkStageKind.Hard, 1, 17), Assert.Single(visits.Skip(16)));
        Assert.Equal(16, result.CompletedStages);
    }

    [ReplayTheory]
    [InlineData(1920)]
    public async Task SeriesClear_DoesNotTapTitleAloneOrRetryFadingFooter(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var reward = Read(zip, "before-click.png", width);
        var title = ImageCodec.DecodePng(reward);
        TestImageFactory.PasteBlock(title.Bgra, 1920, 1920, 200, 0, 880, 20);
        var footer = ImageCodec.DecodePng(reward);
        TestImageFactory.PasteBlock(footer.Bgra, 1920, 1920, 880, 0, 0, 20);
        var adb = new FakeAdbService(reward);
        var clock = new ManualProgressTime();
        using var global = new GlobalScreenHandler(adb, new TestLog(), null, null, clock, textOcr: TapToNextOcrSamples.SharedOcr);
        var clear = new SeriesClearReward();
        Task<GlobalScreenResult> Observe(ScreenImage frame) => clear.HandleAsync("test", frame, global, default);

        Assert.Equal(GlobalScreenResult.Blocked, await Observe(title));
        Assert.Empty(adb.Taps);
        Assert.Equal(GlobalScreenResult.ActionSent, await Observe(ImageCodec.DecodePng(reward)));
        clock.Advance(5);
        Assert.Equal(GlobalScreenResult.Blocked, await Observe(footer));
        Assert.Single(adb.Taps);
        Assert.Equal(GlobalScreenResult.ActionSent, await Observe(ImageCodec.DecodePng(Read(zip, "after-click.png", width))));
        Assert.Equal(GlobalScreenResult.None, await Observe(ImageCodec.DecodePng(Read(zip, "final.png", width))));
        Assert.Equal(2, adb.Taps.Count);
    }
}
