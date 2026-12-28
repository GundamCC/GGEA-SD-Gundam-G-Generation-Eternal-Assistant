using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>只读本地诊断包及原生历史列表截图，不将账号画面带入源码或发布包。</summary>
public sealed class HistoryRecognitionReplayTests
{
    private static HistoryStageVision CreateVision() => new(
        HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json")),
        ConfigService.ResolvePath("resources/templates/stage"));

    private static ScreenImage Read(ZipArchive report, string frame, int width = 1920, int height = 1080)
    {
        using var stream = report.GetEntry(frame + ".png")!.Open();
        using var data = new MemoryStream();
        stream.CopyTo(data);
        // 诊断包保存归一化原帧。只有显式指定其他尺寸时才模拟额外一次设备缩放。
        var png = data.ToArray();
        return width == GameResolution.BaseWidth && height == GameResolution.BaseHeight
            ? ImageCodec.DecodePng(png) : ResolutionReplay.Screen(png, width, height);
    }

    /// <summary>本机 720p 现场原图。先回放实际选中与 NEXT，再遮挡局部模拟换关动画，验证不会点已选中的第 4 关。</summary>
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task IglooNormalFour_ResumesAfterThreeWithoutRetapping(int width, int height)
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_IGLOO_NORMAL4");
        if (string.IsNullOrWhiteSpace(path)) return;
        var raw = File.ReadAllBytes(path);
        var source = GameResolution.ReadPng(raw);
        Assert.Equal(new GameResolution(1280, 720), source);
        var png = width == source.Width ? source.Normalize(raw) : ResolutionReplay.Png(raw, width, height);
        var frame = ImageCodec.DecodePng(png);
        var catalog = HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json"));
        var series = catalog.Works.Single(w => w.Id == 11);
        var track = series.ForHistoryTab(false);
        var log = new TestLog();
        var adb = new FakeAdbService(png);
        var matcher = new TemplateMatcher();
        using var automation = new AutomationService(adb, matcher, log);
        using var vision = CreateVision();
        var navigation = new HistoryProgressNavigator(automation, vision, catalog, series, "test", log,
            _ => throw new InvalidOperationException("不应离开当前轨道"));
        navigation.Require(frame, HistoryPageKind.StageNodes, default);
        using var numbers = new OnnxStageNumberRecognizer(TapToNextOcrSamples.SharedOcr);
        using var nodes = new StageNodeRecognizer(adb, matcher, log,
            ConfigService.ResolvePath(new AppConfig().StageNodeTemplateDirectory),
            numberRecognizer: numbers, layout: StageNodeLayout.History);
        nodes.ValidateForProgress();
        var history = new HistoryStageNodeRecognizer(automation, nodes, navigation);
        var reader = new StageProgressReader(automation, history, log, new StageNavigationOptions(),
            (_, _) => Task.CompletedTask);
        var target = new WorkStagePosition(WorkStageKind.Normal, 4, 4);
        var next = Assert.IsType<StageNextNodeRecognition>(history.RecognizeNext(frame, track));
        Assert.Equal(target, next.Position);
        Assert.True(next.AlreadySelected);
        var three = new StageNodeRecognition(320, 602, WorkStageKind.Normal, 3, WorkStageNodeState.Incomplete,
            new(WorkStageKind.Normal, 3, 3), "NORMAL 3");
        var actual = await reader.ReadAfterBattleAsync("test", track, default, three);
        Assert.Equal(target, actual.Position);
        Assert.Equal(WorkStageNodeState.Incomplete, actual.State);
        Assert.Equal(2, adb.ScreenshotCount);

        // 仅遮住标题与 NEXT。保留左下作品、编号、光圈和原始 NEW 字形。
        TestImageFactory.PasteBlock(frame.Bgra, 1920, 650, 110, 0, 0, 0);
        var markerOnlyOnce = ImageCodec.EncodePng(frame.Bgra, 1920, 1080);
        TestImageFactory.PasteBlock(frame.Bgra, 1920, 155, 120, 430, 237, 0);
        var selected = ImageCodec.EncodePng(frame.Bgra, 1920, 1080);
        Assert.Null(nodes.RecognizeNext(frame, track));
        // 前两次读到编号但台座未显示。NEXT 只在第三帧出现，随后独立复核选中项。
        TestImageFactory.PasteBlock(frame.Bgra, 1920, 76, 42, 472, 551, 0);
        var hidden = ImageCodec.EncodePng(frame.Bgra, 1920, 1080);
        Assert.Equal(WorkStageNodeState.Unknown, nodes.RecognizeSelected(frame, track)?.State);
        var frames = new Queue<byte[]>([hidden, hidden, markerOnlyOnce, selected, selected]);
        adb.ScreenshotProvider = () => frames.Dequeue();
        var recovered = await reader.ReadAfterBattleAsync("test", track, default, three);
        Assert.Equal(target, recovered.Position);
        Assert.Equal(WorkStageNodeState.Incomplete, recovered.State);
        Assert.False(recovered.SelectedByNext);
        Assert.Empty(frames);
        Assert.Empty(adb.Taps);
        Assert.Empty(adb.Swipes);
    }

    /// <summary>模拟 NORMAL 7 已结算，先返回旧锁定页，再用诊断包中的两帧接管 ANOTHER 1。</summary>
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task IglooAutoSwitch_CreditsSevenAndEntersAnotherOneWithoutInput(int width, int height)
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_IGLOO_ANOTHER_ZIP");
        if (string.IsNullOrWhiteSpace(path)) return;
        using var report = ZipFile.OpenRead(path);
        var first = Read(report, "frame", width, height);
        var second = Read(report, "recovery", width, height);
        var locked = ResolutionReplay.Png(File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/igtab.png")), width, height);
        var catalog = HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json"));
        var series = catalog.Works.Single(w => w.Id == 11);
        var log = new TestLog();
        var adb = new FakeAdbService(locked);
        var matcher = new TemplateMatcher();
        using var automation = new AutomationService(adb, matcher, log);
        using var vision = CreateVision();
        var navigation = new HistoryProgressNavigator(automation, vision, catalog, series, "test", log,
            _ => throw new InvalidOperationException("不得重进作品"));
        using var numbers = new OnnxStageNumberRecognizer(TapToNextOcrSamples.SharedOcr);
        using var nodes = new StageNodeRecognizer(adb, matcher, log, ConfigService.ResolvePath(new AppConfig().StageNodeTemplateDirectory),
            numberRecognizer: numbers, layout: StageNodeLayout.History);
        var history = new HistoryStageNodeRecognizer(automation, nodes, navigation);
        var reader = new StageProgressReader(automation, history, log, new(), (_, _) => Task.CompletedTask);
        var normal = series.ForHistoryTab(false);
        var another = series.ForHistoryTab(true);
        Assert.Null(history.RecognizeNext(first, normal));
        Assert.True(history.RecognizeNext(first, another)?.AlreadySelected);

        // 进入后标题淡出，NEXT 仅出现一次。两次节点复核使用亮度不同的真实台座。
        TestImageFactory.PasteBlock(first.Bgra, 1920, 650, 110, 0, 0, 0);
        TestImageFactory.PasteBlock(second.Bgra, 1920, 650, 110, 0, 0, 0);
        var singleNext = ImageCodec.EncodePng(first.Bgra, 1920, 1080);
        foreach (var image in new[] { first, second })
            TestImageFactory.PasteBlock(image.Bgra, 1920, 160, 105, 150, 216, 0);
        var dim = ImageCodec.EncodePng(first.Bgra, 1920, 1080);
        var bright = ImageCodec.EncodePng(second.Bgra, 1920, 1080);
        var frames = new Queue<byte[]>([locked, locked, singleNext, bright, dim, bright]);
        adb.ScreenshotProvider = () => frames.Dequeue();
        var seven = new StageNodeRecognition(400, 565, WorkStageKind.Normal, 7, WorkStageNodeState.Incomplete,
            new(WorkStageKind.Normal, 7, 7), "NORMAL 7");
        var battles = new List<(HistoryTrack, int?)>();
        var result = await navigation.RunIglooTracksAsync(async (track, isAnother, token) =>
        {
            if (!isAnother)
            {
                var runner = new AutoProgressRunner((_, _) => Task.FromResult(seven),
                    (work, ct) => reader.ReadAfterBattleAsync("test", work, ct, seven), (node, _) =>
                    {
                        battles.Add((track.Track, node.Number));
                        Assert.Equal(seven, node);
                        return Task.FromResult(new AutoProgressBattleResult(true, "NORMAL 7 结算"));
                    });
                return await runner.RunAsync([track], _ => { }, token);
            }
            var session = new StageProgressSession("test", reader, (_, _) => Task.CompletedTask, (node, _) =>
            {
                battles.Add((track.Track, node.Number));
                Assert.Equal(WorkStageNodeState.Incomplete, node.State);
                Assert.Equal(new WorkStagePosition(WorkStageKind.Normal, 1, 1), node.Position);
                return Task.FromResult(new AutoProgressBattleResult(false, "已到 ANOTHER 1 出击入口"));
            });
            return await session.RunAsync([track], _ => { }, token);
        }, default);
        Assert.Equal("已到 ANOTHER 1 出击入口", result.Message);
        Assert.Equal((false, 0, 1), (result.Completed, result.CompletedWorks, result.CompletedStages));
        Assert.Equal(new (HistoryTrack, int?)[] { (HistoryTrack.Normal, 7), (HistoryTrack.Another, 1) }, battles);
        Assert.Empty(frames);
        Assert.Empty(adb.Taps);
        Assert.Empty(adb.Swipes);
    }

    /// <summary>重新进入已解锁的 ANOTHER。NEW 可能全程不出现，也可能在选中复核期间消失。</summary>
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task IglooResumeAnother_WithoutNewUsesSelectedRedBaseAndNeverRetaps(int width, int height)
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_IGLOO_ANOTHER_NO_NEW_ZIP");
        if (string.IsNullOrWhiteSpace(path)) return;
        using var report = ZipFile.OpenRead(path);
        var frame = Read(report, "frame", width, height);
        var recovery = Read(report, "recovery", width, height);
        var catalog = HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json"));
        var series = catalog.Works.Single(w => w.Id == 11);
        var track = series.ForHistoryTab(true);
        var log = new TestLog();
        var adb = new FakeAdbService([]);
        var matcher = new TemplateMatcher();
        using var automation = new AutomationService(adb, matcher, log);
        using var vision = CreateVision();
        var navigation = new HistoryProgressNavigator(automation, vision, catalog, series, "test", log,
            _ => throw new InvalidOperationException("不应重新导航"));
        using var numbers = new OnnxStageNumberRecognizer(TapToNextOcrSamples.SharedOcr);
        using var nodes = new StageNodeRecognizer(adb, matcher, log, ConfigService.ResolvePath(new AppConfig().StageNodeTemplateDirectory),
            numberRecognizer: numbers, layout: StageNodeLayout.History);
        var history = new HistoryStageNodeRecognizer(automation, nodes, navigation);
        var reader = new StageProgressReader(automation, history, log, new(), (_, _) => Task.CompletedTask);
        var one = new WorkStagePosition(WorkStageKind.Normal, 1, 1);
        static byte[] Encode(ScreenImage image) => ImageCodec.EncodePng(image.Bgra, image.Width, image.Height);
        var original = Encode(frame);
        var frames = new Queue<byte[]>([original, original, Encode(recovery)]);
        adb.ScreenshotProvider = () => frames.Dequeue();
        var launches = 0;
        var result = await navigation.RunIglooTracksAsync((active, another, token) =>
        {
            Assert.True(another);
            var session = new StageProgressSession("test", reader, (_, _) => Task.CompletedTask, (node, _) =>
            {
                Assert.Equal(one, node.Position);
                Assert.Equal(WorkStageNodeState.Incomplete, node.State);
                launches++;
                return Task.FromResult(new AutoProgressBattleResult(false, "模拟出击入口"));
            });
            return session.RunAsync([active], _ => { }, token);
        }, default);
        Assert.Equal("模拟出击入口", result.Message);
        Assert.Equal(1, launches);
        Assert.Empty(frames);

        // 两个独立黄环在同一帧出现时，即使 NEXT 唯一也不应给出点击坐标。
        var conflict = Read(report, "frame", width, height);
        for (int y = 520; y < 600; y++)
            Buffer.BlockCopy(frame.Bgra, (y * 1920 + 104) * 4, conflict.Bgra, (y * 1920 + 484) * 4, 240 * 4);
        Assert.NotNull(nodes.RecognizeNext(conflict, track));
        Assert.Null(history.RecognizeNext(conflict, track));

        // 台座先被遮挡，NEXT 只在第三帧出现。标题及 NEXT 消失后复核真实选择，不能再次点击。
        TestImageFactory.PasteBlock(frame.Bgra, 1920, 650, 110, 0, 0, 0);
        Assert.True(history.RecognizeNext(frame, track)?.AlreadySelected);
        var marker = Encode(frame);
        TestImageFactory.PasteBlock(frame.Bgra, 1920, 160, 105, 150, 216, 0);
        var selected = Encode(frame);
        TestImageFactory.PasteBlock(frame.Bgra, 1920, 128, 170, 160, 480, 0);
        var hidden = Encode(frame);
        frames = new Queue<byte[]>([hidden, hidden, marker, selected, selected]);
        var confirmed = await reader.ReadCurrentWorkForProgressAsync("test", track, default);
        Assert.Equal(one, confirmed.Position);
        Assert.Equal(WorkStageNodeState.Incomplete, confirmed.State);
        Assert.Empty(frames);

        var withNew = Environment.GetEnvironmentVariable("GGEA_TEST_IGLOO_ANOTHER_ZIP");
        if (!string.IsNullOrWhiteSpace(withNew))
        {
            using var previous = ZipFile.OpenRead(withNew);
            frames = new Queue<byte[]>([Encode(Read(previous, "frame", width, height)), original]);
            var transition = await reader.ReadCurrentWorkForProgressAsync("test", track, default);
            Assert.Equal(one, transition.Position);
            Assert.Equal(WorkStageNodeState.Incomplete, transition.State);
            Assert.Empty(frames);
        }
        Assert.Empty(adb.Taps);
        Assert.Empty(adb.Swipes);
    }

    /// <summary>MS IGLOO 的左侧事件关卡为 0%，右侧评测实验为 100%。从真实列表进入后不能误报完成。</summary>
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task IglooOverview_RecognizesLeftProgressAfterEnteringOnce(int width, int height)
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_IGLOO_OVERVIEW_ZIP");
        if (string.IsNullOrWhiteSpace(path)) return;
        using var report = ZipFile.OpenRead(path);
        using var vision = CreateVision();
        var catalog = HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json"));
        var work = catalog.Works.Single(w => w.Id == 11);
        var list = vision.Inspect(Read(report, "before-click", width, height), work.Id, default);
        Assert.Equal(HistoryPageKind.List, list.Page);
        Assert.Equal(work.Id, list.SelectedWorkId);
        var pages = new Queue<HistoryStageObservation>();
        foreach (var name in new[] { "after-click", "frame", "recovery" })
        {
            var screen = Read(report, name, width, height);
            var page = vision.Inspect(screen, work.Id, default);
            Assert.Equal(HistoryPageKind.Overview, page.Page);
            Assert.True(page.HistoryTitle);
            Assert.Equal(work.Id, page.DetailWorkId);
            Assert.Equal(new HistoryProgressObservation(HistoryCompletion.Incomplete, HistoryCompletion.Unknown), page.Progress);
            Assert.Equal(HistoryProgressStep.Stage, HistoryProgressDecision.Decide(page.Progress));
            pages.Enqueue(page);
        }

        var taps = new List<(int X, int Y)>();
        var navigation = new HistoryStageNavigationService((_, _) => Task.FromResult(taps.Count == 0 ? list : pages.Dequeue()),
            (x, y, _) => { taps.Add((x, y)); return Task.CompletedTask; },
            (_, _) => throw new InvalidOperationException("已选中作品，不应滚动列表。"), new TestLog(), (_, _) => Task.CompletedTask);
        var result = await navigation.OpenAsync(work, catalog.Works.Count);
        Assert.True(result.Success, result.Message);
        Assert.Equal((1675, 894), Assert.Single(taps));
        Assert.True(pages.Count <= 1);
    }

    /// <summary>末屏只有 5 到 1。0083 必须找回，其他目标不在本屏时不能把相似作品当成可点候选。</summary>
    [Theory]
    [InlineData(1, 10, 9)]
    [InlineData(2, 4, 3)]
    [InlineData(3, 6, 5)]
    [InlineData(4, 7, 5)]
    public void ObservedList_OnlySelectsVisibleWork(int number, int target, int selected)
    {
        var prefix = Environment.GetEnvironmentVariable("GGEA_TEST_HISTORY_REPORT_PREFIX");
        if (string.IsNullOrWhiteSpace(prefix)) return;
        using var report = ZipFile.OpenRead($"{prefix}-{number}.zip");
        using var vision = CreateVision();
        foreach (var name in new[] { "before-click", "first-failure", "recovery" })
        {
            var page = vision.Inspect(Read(report, name), target, default);
            Assert.Equal(HistoryPageKind.List, page.Page);
            Assert.Equal(selected, page.SelectedWorkId);
            Assert.NotNull(page.Go);
            if (target == 4)
            {
                var card = Assert.IsType<Roi>(page.Candidate);
                Assert.InRange(card.CenterX, 190, 325);
                Assert.InRange(card.CenterY, 335, 430);
            }
            else Assert.Null(page.Candidate);
        }
    }

    /// <summary>两台设备分别保留了底屏和中间滚动帧。拼接可见范围只验证搜索至选卡，不伪造后续进场。</summary>
    [Theory]
    [InlineData(6, 1280)]
    [InlineData(6, 1920)]
    [InlineData(2, 1280)]
    [InlineData(2, 1920)]
    public async Task LiveList_UsesVisibleRowsAndOnlyTapsLocatedLogo(int target, int width)
    {
        var prefix = Environment.GetEnvironmentVariable("GGEA_TEST_HISTORY_720P_PREFIX");
        var movingReport = Environment.GetEnvironmentVariable("GGEA_TEST_HISTORY_MOVING_REPORT");
        if (string.IsNullOrWhiteSpace(prefix) || string.IsNullOrWhiteSpace(movingReport)) return;
        using var bottom = ZipFile.OpenRead($"{prefix}-1.zip");
        using var scroll = ZipFile.OpenRead(movingReport);
        using var vision = CreateVision();
        HistoryStageObservation Inspect(string name)
        {
            var screen = Read(scroll, name);
            if (width == 1280)
                screen = ResolutionReplay.Screen(ImageCodec.EncodePng(screen.Bgra, screen.Width, screen.Height), 1280, 720);
            return vision.Inspect(screen, target, default);
        }
        // 底屏来自 720P 设备，已归一化。中间帧来自 1080P 设备，按目标尺寸经过真实归一化。
        var lower = vision.Inspect(Read(bottom, "first-failure"), target, default);
        var moving = Inspect("after-click");
        var middle = Inspect("first-failure");
        var stopped = Inspect("recovery");
        var frames = new Queue<HistoryStageObservation>();
        if (target == 6)
        {
            Assert.Null(lower.Candidate);
            Assert.True(lower.ListGuide is { TargetY: < 120 });
            Assert.InRange(Assert.IsType<Roi>(moving.Candidate).CenterY, 675, 695);
            Assert.InRange(Assert.IsType<Roi>(middle.Candidate).CenterY, 640, 660);
            foreach (var item in new[] { lower, lower, moving, middle, stopped }) frames.Enqueue(item);
        }
        else
        {
            var upper = Inspect("before-click");
            foreach (var item in new[] { upper, moving, middle, stopped })
            {
                Assert.Null(item.Candidate); // 不能选择另一部 X Astray。
                Assert.True(item.ListGuide is { TargetY: > 970 });
            }
            Assert.InRange(Assert.IsType<Roi>(lower.Candidate).CenterY, 688, 706);
            foreach (var item in new[] { upper, upper, moving, middle, stopped, stopped, lower, lower })
                frames.Enqueue(item);
        }

        var gestures = new List<HistoryListScroll>();
        var taps = new List<(int X, int Y)>();
        using var stop = new CancellationTokenSource();
        var service = new HistoryStageNavigationService((_, _) => Task.FromResult(frames.Dequeue()),
            (x, y, _) => { taps.Add((x, y)); stop.Cancel(); return Task.CompletedTask; },
            (move, _) => { gestures.Add(move); return Task.CompletedTask; },
            new TestLog(), (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.OpenAsync(new HardStageEntry { Id = target, Work = "Replay" }, 11, stop.Token));
        Assert.Empty(frames);
        Assert.Equal(target == 6 ? 1 : 2, gestures.Count);
        Assert.All(gestures, move => Assert.Equal(target == 2, move.Down));
        var hit = Assert.IsType<Roi>((target == 6 ? stopped : lower).Candidate);
        Assert.Equal((hit.CenterX, hit.CenterY), Assert.Single(taps));
    }

    /// <summary>下载前的弹窗和两张真实节点帧走生产识别器及等待器。全程只允许一次下载点击。</summary>
    [Fact]
    public async Task ObservedDownload_ConfirmsBanditAndRejectsDecemberSky()
    {
        var prefix = Environment.GetEnvironmentVariable("GGEA_TEST_HISTORY_REPORT_PREFIX");
        if (string.IsNullOrWhiteSpace(prefix)) return;
        using var report = ZipFile.OpenRead($"{prefix}-5.zip");
        using var vision = CreateVision();
        var log = new TestLog();
        var matcher = new TemplateMatcher();
        using var automation = new AutomationService(new FakeAdbService([]), matcher, log);
        var app = new AppConfig();
        var dialog = new DownloadDialogService(automation, matcher, log, ConfigService.ResolvePath(app.DownloadTemplate),
            ConfigService.ResolvePath(app.DownloadCancelTemplate), app.DefaultMatchThreshold);
        var names = new Queue<string>(["before-click", "after-click", "first-failure"]);
        var taps = new List<(int, int)>();
        long elapsed = 0;
        var waiter = new HistoryPartEntryWaiter(ct =>
        {
            var name = names.Dequeue();
            var frame = Read(report, name);
            var page = vision.Inspect(frame, 9, ct);
            var buttons = dialog.Recognize(frame);
            if (name == "before-click") Assert.NotNull(buttons.Download);
            else
            {
                Assert.Null(buttons.Download);
                Assert.Equal(HistoryPageKind.StageNodes, page.Page);
                Assert.Equal(9, page.DetailWorkId);
                Assert.Equal(9, vision.ReadTrackWorkId(frame, ct));
            }
            return Task.FromResult((page, buttons));
        }, (x, y, _) => { taps.Add((x, y)); return Task.CompletedTask; }, log,
            (ms, _) => { elapsed += ms; return Task.CompletedTask; }, tickCount: () => elapsed);
        await waiter.WaitAsync(9, true, default);
        Assert.Empty(names);
        Assert.Single(taps);
        Assert.InRange(elapsed, 1L, 15000L);
        var recovery = Read(report, "recovery");
        Assert.Equal(9, vision.Inspect(recovery, 1, default).DetailWorkId);
        // 抹去独立副标题，只剩相同主标题时，目标参数不能决定识别结果。
        for (var y = 878; y < 917; y++)
            Array.Clear(recovery.Bgra, (y * recovery.Width + 65) * 4, 345 * 4);
        Assert.Null(vision.ReadTrackWorkId(recovery, default));
    }

    /// <summary>原生上、中、下屏补足诊断包未保存的中间视野；包括同系列误点、标题遮挡和浅色海报。</summary>
    [Theory]
    [InlineData(1920)]
    [InlineData(1280)]
    public void NativeList_SeesIntermediateRowsAndBrightAstray(int width)
    {
        var dir = Environment.GetEnvironmentVariable("GGEA_TEST_HISTORY_LIST_DIR");
        if (string.IsNullOrWhiteSpace(dir)) return;
        using var vision = CreateVision();
        ScreenImage Frame(string name) => ResolutionReplay.Screen(
            File.ReadAllBytes(Path.Combine(dir, name + ".png")), width, width * 9 / 16);

        var upper = Frame("history");
        var overlap = Frame("overlap");
        var lower = Frame("lower");
        void Card(ScreenImage screen, int id, int centerY)
        {
            var page = vision.Inspect(screen, id, default);
            Assert.Equal(HistoryPageKind.List, page.Page);
            var card = Assert.IsType<Roi>(page.Candidate);
            Assert.InRange(card.CenterY, centerY - 45, centerY + 45);
        }
        Card(upper, 10, 355);
        Card(upper, 7, 820);
        Card(overlap, 7, 280);
        Card(overlap, 6, 435);
        Card(lower, 4, 400);
        Card(lower, 2, 715);
        Assert.Null(vision.Inspect(lower, 7, default).Candidate);
        Assert.Null(vision.Inspect(Frame("middle"), 6, default).Candidate);
        Assert.False(vision.Inspect(Frame("main"), 2, default).HistoryTitle);
        foreach (var name in new[] { "astray", "astray-next" })
        {
            var frame = Frame(name);
            var selected = vision.Inspect(frame, 2, default);
            Assert.True(selected.HistoryTitle);
            Assert.Equal(2, selected.SelectedWorkId);
            Assert.NotNull(selected.Go);
            // 只遮标题，背后的列表须有独立证据。首次入场仍须完整标题。
            for (var y = 0; y < 110; y++)
                Array.Clear(frame.Bgra, (y * frame.Width + 215) * 4, 300 * 4);
            var changed = vision.Inspect(frame, 2, default);
            Assert.False(changed.HistoryTitle);
            Assert.Equal(HistoryPageKind.Unknown, changed.Page);
            Assert.Null(changed.Go);
            Assert.Null(changed.SelectedWorkId);
            Assert.Equal(2, changed.ListContinuation?.SelectedId);
        }
    }
}
