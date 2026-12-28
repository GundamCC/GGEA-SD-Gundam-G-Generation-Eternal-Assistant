using System.IO;
using System.IO.Compression;
using System.Text.Json;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>复现 0080 的选关、略过前复核和返回校验，所有操作只发给回放设备。</summary>
public sealed class HistoryHardSelectionTests
{
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task HistoryReplay_OneTapAndIndependentChecksBeforeAndAfterSkip(int width, int height)
    {
        if (HistoryHardReplay.Frame("before-click.png", width, height) is not { } before) return;
        var after = HistoryHardReplay.Frame("after-click.png", width, height)!;
        using var replay = new Replay(before);
        replay.Adb.ScreenshotProvider = () => replay.Adb.Taps.Count == 0 ? before : after;
        var result = await replay.SelectAsync();
        Assert.True(result.Success, result.Message);
        var tap = Assert.Single(replay.Adb.Taps);
        Assert.InRange(tap.X, 595, 605);
        Assert.InRange(tap.Y, 392, 400);
        Assert.Empty(replay.Adb.Swipes);

        var budget = new StageSkipBudget(TapToNextOcrSamples.SharedOcr, ConfigService.Resources,
            (screen, _) => replay.Read(screen).Matches);
        Assert.False(budget.OnStage(ImageCodec.DecodePng(before), default));
        var frame = ImageCodec.DecodePng(HistoryHardReplay.Frame("frame.png", width, height)!);
        Assert.True(budget.OnStage(frame, default));
        var recovery = ImageCodec.DecodePng(HistoryHardReplay.Frame("recovery.png", width, height)!);
        Assert.True(budget.OnStage(recovery, default, forReturn: true));

        // 保留 COMPLETE，遮掉两侧光圈。单独的标题仍需同帧确认作品、目标编号和通关状态。
        Clear(frame, 450, 485, 63, 125);
        Clear(frame, 687, 485, 62, 125);
        var fallback = replay.Read(frame);
        Assert.Null(fallback.Track.Selected);
        Assert.Equal(2, fallback.Title);
        Assert.True(fallback.Matches, fallback.Describe());
        Assert.False(replay.Read(frame, workId: 7).Matches);
        Clear(frame, 510, 510, 180, 100);
        var missingState = replay.Read(frame);
        Assert.True(missingState.Track.TargetVisible);
        Assert.False(missingState.Matches);
        Clear(frame, 570, 360, 60, 70);
        var missingNumber = replay.Read(frame);
        Assert.False(missingNumber.Track.TargetVisible);
        Assert.False(missingNumber.Matches);
    }

    [Fact]
    public async Task HistoryReplay_StaleTitleBlocksInputAndPreservesBothNumbersInDiagnostic()
    {
        if (HistoryHardReplay.Frame("before-click.png", 1920, 1080) is not { } before) return;
        var frame = ImageCodec.DecodePng(HistoryHardReplay.Frame("frame.png", 1920, 1080)!);
        var old = ImageCodec.DecodePng(before);
        for (var y = 97; y < 171; y++)
        {
            var index = (frame.Width * y + 1170) * 4;
            Buffer.BlockCopy(old.Bgra, index, frame.Bgra, index, 560 * 4);
        }
        var conflict = ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height);
        var directory = Directory.CreateTempSubdirectory("ggea-hard-");
        try
        {
            using var replay = new Replay(conflict, directory.FullName);
            var result = await replay.SelectAsync();
            Assert.Equal(StageNavigationFailure.TitleNotRecognized, result.Failure);
            Assert.Contains("标题 3，光圈 2，目标编号已识别，通关标记已确认", result.Message);
            Assert.Contains("选中信息冲突", result.Message);
            Assert.Empty(replay.Adb.Taps);
            Assert.Empty(replay.Adb.Swipes);
            using var zip = ZipFile.OpenRead(Assert.Single(directory.GetFiles("*.zip")).FullName);
            using var stream = zip.GetEntry("diagnostic.json")!.Open();
            using var json = JsonDocument.Parse(stream);
            var context = json.RootElement.GetProperty("context");
            Assert.Equal(3, context.GetProperty("title").GetInt32());
            Assert.Equal(2, context.GetProperty("halo").GetInt32());
            Assert.True(context.GetProperty("targetVisible").GetBoolean());
            Assert.True(context.GetProperty("passed").GetBoolean());
            Assert.True(context.GetProperty("conflict").GetBoolean());
            Assert.Equal(0, context.GetProperty("taps").GetInt32());
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void IndependentSourcesMustAgreeAndBelongToOnePassedNode()
    {
        var passed = new HardTrackObservation(null, 1, 3, new Roi(587, 371, 25, 51), false) { TargetVisible = true };
        var titleOnly = new HardTrackSelection(6, 2, passed, 3, 2, History: true);
        Assert.True(titleOnly.Matches);
        Assert.True((titleOnly with { Title = null, Track = passed with { Selected = 2 } }).Matches);
        Assert.False((titleOnly with { Title = null }).Matches);
        Assert.False((titleOnly with { Title = 4 }).Matches);
        Assert.False((titleOnly with { Track = passed with { Selected = 3 } }).Matches);
        Assert.False((titleOnly with { Track = passed with { MultipleHalos = true } }).Matches);
        Assert.False((titleOnly with { Track = passed with { UnmappedHalo = true } }).Matches);
        Assert.False((titleOnly with { Track = passed with { Locked = true } }).Matches);
        Assert.False((titleOnly with { Track = passed with { PassedTarget = null } }).Matches);
    }

    private static void Clear(ScreenImage screen, int x, int y, int width, int height)
    {
        for (var row = y; row < y + height; row++)
            Array.Clear(screen.Bgra, (row * screen.Width + x) * 4, width * 4);
    }

    private sealed class Replay : IDisposable
    {
        private readonly HistoryStageCatalog _catalog = HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json"));
        private readonly OnnxStageNumberRecognizer _numbers = new(TapToNextOcrSamples.SharedOcr);
        private readonly AutomationService _automation;
        private readonly HistoryStageVision _vision;
        private readonly StageNodeRecognizer _nodes;
        private readonly StageService _stages;
        internal FakeAdbService Adb { get; }

        internal Replay(byte[] start, string? directory = null)
        {
            Adb = new FakeAdbService(start);
            var log = new TestLog();
            var matcher = new TemplateMatcher();
            var ocr = TapToNextOcrSamples.SharedOcr;
            _automation = new AutomationService(Adb, matcher, log, textOcr: ocr);
            _vision = new HistoryStageVision(_catalog, ConfigService.ResolvePath("resources/templates/stage"), ocr);
            _nodes = new StageNodeRecognizer(Adb, matcher, log, ConfigService.ResolvePath(new AppConfig().StageNodeTemplateDirectory),
                numberRecognizer: _numbers, layout: StageNodeLayout.History,
                evidence: directory is null ? null : new RecognitionEvidence(directory, log));
            _stages = new StageService(_automation, new FakeStageWorkRecognizer(), log,
                new() { PageSettleMs = 0, TitleWaitTimeoutMs = 0, TitlePollIntervalMs = 1 });
        }

        internal Task<StageNavigationResult> SelectAsync() =>
            _stages.SelectOnHardTrackAsync("test", new(), _catalog.Works.Single(w => w.Id == 6), 2, _nodes, default, _vision);

        internal HardTrackSelection Read(ScreenImage frame, int workId = 6) =>
            HardTrackSelection.ReadHistory(frame, _catalog.Works.Single(w => w.Id == workId), 2, _nodes,
                _vision, TapToNextOcrSamples.SharedOcr, default);

        public void Dispose()
        {
            _nodes.Dispose();
            _numbers.Dispose();
            _vision.Dispose();
            _automation.Dispose();
        }
    }
}
