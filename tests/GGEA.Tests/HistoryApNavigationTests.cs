using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>历史 AP 只授权已通关的指定 HARD。轨道与详情区的选择可以独立变化。</summary>
public sealed class HistoryApNavigationTests
{
    /// <summary>紧凑卡片总览与缩放后被 COMPLETE 遮挡的细黄弧，均须使用原有素材和同帧编号复核。</summary>
    [Theory]
    [InlineData(1920)]
    [InlineData(1280)]
    public void MuMu_CompactOverviewAndSelectedHardSurviveNormalization(int width)
    {
        var directory = Environment.GetEnvironmentVariable("GGEA_TEST_HISTORY_AP_DIR");
        if (string.IsNullOrWhiteSpace(directory)) return;
        ScreenImage Frame(string name) => ImageCodec.DecodePng(TestImageFactory.ThroughResolution(
            File.ReadAllBytes(Path.Combine(directory, name + ".png")), width));
        var catalog = HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json"));
        var work = catalog.Works.Single(item => item.Id == 7);
        var ocr = TapToNextOcrSamples.SharedOcr;
        using var vision = new HistoryStageVision(catalog, ConfigService.ResolvePath("resources/templates/stage"), ocr);
        var overview = vision.Inspect(Frame("overview"), work.Id, default);
        Assert.Equal(HistoryPageKind.Overview, overview.Page);
        Assert.Equal(work.Id, overview.DetailWorkId);
        if (width == 1920)
            Assert.Equal(new HistoryProgressObservation(HistoryCompletion.Complete, HistoryCompletion.Complete), overview.Progress);
        using var numbers = new OnnxStageNumberRecognizer(ocr);
        using var nodes = new StageNodeRecognizer(new FakeAdbService([]), new TemplateMatcher(), new TestLog(),
            ConfigService.ResolvePath(new AppConfig().StageNodeTemplateDirectory), numberRecognizer: numbers,
            layout: StageNodeLayout.History);
        foreach (var (name, target) in new[] { ("xhard1", 1), ("xhard2", 2), ("xhard3", 3), ("xdone", 1) })
        {
            var screen = Frame(name);
            Assert.Equal(work.Id, vision.ReadTrackWorkId(screen, default));
            var node = nodes.RecognizeSelected(screen, work);
            Assert.True(node is { Kind: WorkStageKind.Hard, Position: not null, HasPassed: true } &&
                        node.Number == target, $"{name}: {node?.Message ?? "未找到选中光圈"}");
            var track = ((IHardStageTrackReader)nodes).ReadHardTrack(screen, work, target, default);
            Assert.Equal(target, track.Selected);
            Assert.NotNull(track.PassedTarget);
        }
        Assert.Null(nodes.RecognizeSelected(Frame("lefttrack"), work));
        Assert.Null(nodes.RecognizeSelected(Frame("righttrack"), work));
    }

    /// <summary>MuMu 原图按实际点击推进，覆盖 AP 计划、作品进入、HARD 切换、次数确认和结算后的关卡校验。</summary>
    [Fact]
    public async Task MuMu_ApPlanEntersHistorySelectsXAstRayHardOneAndSettlesOnce()
    {
        var directory = Environment.GetEnvironmentVariable("GGEA_TEST_HISTORY_AP_DIR");
        if (string.IsNullOrWhiteSpace(directory)) return;
        var sequence = new[] { "start", "history", "x", "overview", "xhard3", "xhard1", "xpreview1", "reward", "xdone" };
        var frames = sequence.Select(name => File.ReadAllBytes(Path.Combine(directory, name + ".png"))).ToArray();
        var adb = new FakeAdbService(frames[0]);
        // 入场初期有 3/3 和蓝色略过但尚未绘制 COMPLETE，等通关标志出现后才可以点 HARD 1。
        var entering = File.ReadAllBytes(Path.Combine(directory, "xtrack.png"));
        var trackFrames = 0;
        adb.ScreenshotProvider = () => adb.Taps.Count == 4 && ++trackFrames <= 3 ? entering : frames[adb.Taps.Count];
        var log = new TestLog();
        var matcher = new TemplateMatcher();
        var config = new AppConfig();
        var ocr = TapToNextOcrSamples.SharedOcr;
        using var automation = new AutomationService(adb, matcher, log, textOcr: ocr);
        var catalog = HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json"));
        var work = catalog.Works.Single(item => item.Id == 7);
        var stages = new StageService(automation, new FakeStageWorkRecognizer(), log, new() { PageSettleMs = 0 });
        var skip = new StageSkipService(automation, log, new()
        {
            SkipResultTemplatePath = ConfigService.ResolvePath(config.SkipResultTemplate),
            SkipCountLimitTemplatePath = ConfigService.ResolvePath(config.SkipCountLimitTemplate),
            RecoverUnchangedExecutionDialog = true, SkipDialogWaitMs = 0, SettleAfterOkMs = 0,
            SkipResultTimeoutMs = 2500, LateResultRecoveryTimeoutMs = 0, PostSkipTimeoutMs = 1500
        });
        var download = new DownloadDialogService(automation, matcher, log,
            ConfigService.ResolvePath(config.DownloadTemplate), ConfigService.ResolvePath(config.DownloadCancelTemplate),
            config.DefaultMatchThreshold);
        static Task UnexpectedHome(string serial, CancellationToken ct) =>
            throw new InvalidOperationException("当前位于主要关卡页，无需回主页。");
        var service = new ApConsumptionService(stages, skip, log)
        {
            History = new HistoryApRoute(() => new HistoryHardNavigation(stages, catalog, adb, matcher, ocr,
                download, true, ConfigService.ResolvePath(config.StageNodeTemplateDirectory), UnexpectedHome),
                skip.SkipDailyHistoryAsync, UnexpectedHome)
        };
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath(config.StageLayout));
        var chain = new ApConsumptionTaskChain("replay",
            [new() { WorkId = work.Id, Work = work.Work, HardCount = work.HardCount, IsHistory = true, Hard1 = true }]);
        var result = await service.ExecuteAsync("replay", chain, new(), layout, new(), []);
        Assert.True(result.Success, result.Message);
        Assert.True(chain.IsCompleted);
        Assert.Equal(1, chain.SuccessCount);
        Assert.True(trackFrames > 3);
        Assert.Equal(8, adb.Taps.Count);
        Assert.InRange(adb.Taps[0].X, 400, 575);
        Assert.InRange(adb.Taps[1].Y, 765, 874);
        Assert.InRange(adb.Taps[2].X, 1490, 1870);
        Assert.Equal(HistoryProgressDecision.StageButton, adb.Taps[3]);
        Assert.InRange(adb.Taps[4].X, 400, 420);
        Assert.InRange(adb.Taps[4].Y, 386, 406);
        Assert.InRange(adb.Taps[5].X, 1669, 1679);
        Assert.InRange(adb.Taps[5].Y, 705, 715);
        Assert.InRange(adb.Taps[6].X, 1020, 1040);
        Assert.Equal((1676, 988), adb.Taps[7]);
        Assert.Empty(adb.Swipes);
    }

    [Theory]
    [InlineData("history-progress-nodes.png", 7, 396, 456)]
    [InlineData("history-08th-hard3-nodes.png", 8, 456, 396)]
    public void RealTracks_ReadEachPassedHardIndependentOfFinalSelection(string fixture, int normal,
        int oddY, int evenY)
    {
        var screen = HistoryPipelineTests.Frame((fixture, 0, 290));
        using var numbers = new OnnxStageNumberRecognizer(TapToNextOcrSamples.SharedOcr);
        using var nodes = new StageNodeRecognizer(new FakeAdbService([]), new TemplateMatcher(), new TestLog(),
            ConfigService.ResolvePath(new AppConfig().StageNodeTemplateDirectory), numberRecognizer: numbers,
            layout: StageNodeLayout.History);
        var work = new HardStageEntry { NormalCount = normal, HardCount = 3 };
        for (var target = 1; target <= 3; target++)
        {
            var track = ((IHardStageTrackReader)nodes).ReadHardTrack(screen, work, target, default);
            Assert.Equal(3, track.Selected);
            Assert.Equal(1, track.First);
            Assert.Equal(3, track.Last);
            Assert.False(track.NormalOnly || track.Locked);
            var point = Assert.IsType<Roi>(track.PassedTarget);
            Assert.InRange(Math.Abs(point.CenterX - (220 + 190 * target)), 0, 10);
            Assert.InRange(Math.Abs(point.CenterY - (target == 2 ? evenY : oddY)), 0, 10);
        }
    }

    [Fact]
    public async Task WrongWorkWithSameHardNumbers_DoesNotAuthorizeSelectionOrUseMainContext()
    {
        var frame = HistoryPipelineTests.Frame(("history-progress-nodes.png", 0, 290));
        var adb = new FakeAdbService(ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height));
        var log = new TestLog();
        var matcher = new TemplateMatcher();
        var catalog = HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json"));
        using var automation = new AutomationService(adb, matcher, log);
        using var vision = new HistoryStageVision(catalog, ConfigService.ResolvePath("resources/templates/stage"));
        using var numbers = new OnnxStageNumberRecognizer(TapToNextOcrSamples.SharedOcr);
        using var nodes = new StageNodeRecognizer(adb, matcher, log, ConfigService.ResolvePath(new AppConfig().StageNodeTemplateDirectory),
            numberRecognizer: numbers, layout: StageNodeLayout.History);
        var stages = new StageService(automation, new FakeStageWorkRecognizer(), log);
        stages.Context.SetWorkStageList("test", StageMapMode.Main, 2, 1);
        // 作品 2 与 7 的主 Logo 相似，只有副标题不同。截图没有页首标题，仍须明确拒绝错误作品。
        var work = catalog.Works.Single(item => item.Id == 2);
        Assert.Equal(7, vision.ReadTrackWorkId(frame, default));
        var result = await stages.SelectOnHardTrackAsync("test", new(), work, 1, nodes, default, vision);
        Assert.Equal(StageNavigationFailure.InvalidContext, result.Failure);
        Assert.Empty(adb.Taps);
        Assert.Empty(adb.Swipes);
    }

    /// <summary>可选 MuMu 原帧。双 100% 总览仍能进关，只有一帧可以点选 HARD 1；执行之前再核对新帧。</summary>
    [Fact]
    public async Task MuMu_CompletedOverviewAndDownload_NormalToHardAndReadOnlySettlement()
    {
        var directory = Environment.GetEnvironmentVariable("GGEA_TEST_HISTORY_AP_DIR");
        if (string.IsNullOrWhiteSpace(directory)) return;
        byte[] Png(string name) => File.ReadAllBytes(Path.Combine(directory, name + ".png"));
        ScreenImage Frame(string name) => ImageCodec.DecodePng(Png(name));
        var adb = new FakeAdbService([]);
        var matcher = new TemplateMatcher();
        var log = new TestLog();
        var ocr = TapToNextOcrSamples.SharedOcr;
        using var automation = new AutomationService(adb, matcher, log, textOcr: ocr);
        var stages = new StageService(automation, new FakeStageWorkRecognizer(), log,
            new StageNavigationOptions { PageSettleMs = 0, TitleWaitTimeoutMs = 5000, TitlePollIntervalMs = 1 });
        var config = new AppConfig();
        var catalog = HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json"));
        var download = new DownloadDialogService(automation, matcher, log,
            ConfigService.ResolvePath(config.DownloadTemplate), ConfigService.ResolvePath(config.DownloadCancelTemplate),
            config.DefaultMatchThreshold);
        using var history = new HistoryHardNavigation(stages, catalog, adb, matcher, ocr, download, true,
            ConfigService.ResolvePath(config.StageNodeTemplateDirectory), (_, _) => throw new InvalidOperationException());
        Assert.False((await history.OpenAsync("test", new(), new(), 11, default)).Success);
        Assert.Empty(adb.Taps);
        var downloadButton = Assert.IsType<TemplateMatchResult>(download.Recognize(Frame("track")).Download);
        adb.ScreenshotProvider = () => Png(adb.Taps.Count switch { 0 => "overview", 1 => "track", _ => "xtrack" });
        stages.Context.SetWorkStageList("test", StageMapMode.Main, 7, 1);
        var opened = await history.OpenAsync("test", new(), new(), 7, default);
        Assert.True(opened.Success, opened.Message);
        Assert.False(stages.Context.IsReliable);
        Assert.Equal(new[] { HistoryProgressDecision.StageButton, (downloadButton.CenterX, downloadButton.CenterY) }, adb.Taps);
        var first = true;
        adb.ScreenshotProvider = () =>
        {
            if (!first) return Png("xhard3");
            first = false;
            return Png("xtrack");
        };
        var initial = await history.SelectAsync(3, default);
        Assert.True(initial.Success, initial.Message);
        Assert.Equal(2, adb.Taps.Count);

        // 从只见普通关的视口拖到末段。目标只在点击前一帧出现，遮掉页首标题后仍应按当帧编号选中。
        var right = Frame("righttrack");
        Array.Clear(right.Bgra, 0, 120 * right.Width * 4);
        var opportunities = 0;
        adb.ScreenshotProvider = () => adb.Swipes.Count == 0 ? Png("normal1") :
            adb.Taps.Count == 3 ? Png("xhard1") :
            ++opportunities == 1 ? ImageCodec.EncodePng(right.Bgra, right.Width, right.Height) : Png("normal1");
        var selected = await history.SelectAsync(1, default);
        Assert.True(selected.Success, selected.Message);
        Assert.Single(adb.Swipes);
        Assert.Equal(1, opportunities);
        Assert.Equal(3, adb.Taps.Count);
        Assert.InRange(adb.Taps[2].X, 400, 420);
        Assert.InRange(adb.Taps[2].Y, 386, 406);
        var captures = adb.ScreenshotCount;
        Assert.True(history.IsExpectedHard(Frame("xhard1"), default));
        foreach (var wrong in new[] { "normal1", "xnormal", "xhard2", "xhard3", "lefttrack" })
            Assert.False(history.IsExpectedHard(Frame(wrong), default));
        Assert.Equal(captures, adb.ScreenshotCount);

        adb.ScreenshotProvider = () => Png("xdone");
        Assert.True((await history.ConfirmAsync(1, default)).Success);
        adb.ReadActiveTick = () => adb.ScreenshotCount * 16000L;
        adb.ScreenshotProvider = () => Png("xnormal");
        Assert.False((await history.ConfirmAsync(1, default)).Success);
        Assert.False(history.IsExpectedHard(Frame("xhard1"), default));
        Assert.Equal(3, adb.Taps.Count);
        Assert.Single(adb.Swipes);
    }
}
