using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Device;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>教程在设备截屏内部处理。选关只接收教程返回的最后一帧，不能使用之前的编号。</summary>
public sealed class ExpertTutorialReplayTests
{
    private const string ReplayVariable = "GGEA_TEST_EXPERT_TUTORIAL_ZIP";
    private static readonly string Templates = Path.Combine(AppContext.BaseDirectory, "resources/common/templates/stage/node_states");

    private sealed class ReplayTheoryAttribute : TheoryAttribute
    {
        public ReplayTheoryAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ReplayVariable)))
                Skip = $"本机回放需设置 {ReplayVariable}";
        }
    }

    private sealed class ObservedDevice(byte[] first) : FakeAdbService(first), IObservedScreenshotSource
    {
        public ExecutionStallMonitor? Monitor { get; set; }
        public Func<int, bool> TutorialAt { get; init; } = _ => false;

        public async Task<ObservedScreenshot> CaptureObservedAsync(string serial, CancellationToken ct,
            bool retry, bool alternateChannel)
        {
            var png = await ScreenshotAsync(serial, ct);
            if (Monitor is not null) return await Monitor.ObserveFrameAsync(serial, png, ct);
            return new(png) { TutorialCompleted = TutorialAt(ScreenshotCount) };
        }

        public Task<byte[]> RetryScreenshotAsync(string serial, bool alternateChannel, CancellationToken ct)
            => throw new InvalidOperationException("选关不能通过重试重新执行教程。");
    }

    [ReplayTheory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task RewardUnitTutorial_ReturnsDuringUnlock_ResumesOnExpertOne(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        byte[] Read(string name)
        {
            using var stream = (zip.GetEntry(name) ?? throw new InvalidDataException(name)).Open();
            using var png = new MemoryStream();
            stream.CopyTo(png);
            return TestImageFactory.ThroughResolution(png.ToArray(), width);
        }

        // 包内记录了最后一页教程、开锁前和开锁中各一帧。恢复帧复用一次以验证原有编号复核。
        var adb = new ObservedDevice(TestImageFactory.CreateStageMenuPng());
        var ready = Read("recovery.png");
        adb.EnqueueScreenshots(Read("before-click.png"), Read("after-click.png"), Read("frame.png"), ready, ready);
        adb.ReadActiveTick = () => adb.ScreenshotCount < 4 ? 0 : 13000;
        var log = new TestLog();
        var tutorial = new TutorialScreenHandler(adb.ScreenshotAsync, adb.TapAsync, (_, _) => null, log);
        adb.Monitor = new ExecutionStallMonitor((_, _) => Task.FromResult(false), log,
            handleTutorialFrame: tutorial.HandleFrameAsync);
        adb.Monitor.BeginSession();
        try
        {
            var matcher = new TemplateMatcher();
            var ocr = TapToNextOcrSamples.SharedOcr;
            using var automation = new AutomationService(adb, matcher, log, textOcr: ocr);
            using var numbers = new OnnxStageNumberRecognizer(ocr);
            using var nodes = new StageNodeRecognizer(adb, matcher, log, Templates, (_, _) => Task.CompletedTask, numbers);
            var reader = new StageProgressReader(automation, nodes, log, new(), (_, _) => Task.CompletedTask);
            var work = new HardStagesService(log).Load(ConfigService.ResolvePath("resources/hard_stages.json"))
                .HardStages.Single(w => w.Id == 21).ForProgress(true);
            var selected = await reader.ReadCurrentWorkForProgressAsync("test", work, default);

            Assert.Equal(new WorkStagePosition(WorkStageKind.Expert, 1, 21), selected.Position);
            Assert.Equal(WorkStageNodeState.Incomplete, selected.State);
            Assert.Equal(6, adb.ScreenshotCount);
            var ok = Assert.Single(adb.Taps);
            Assert.InRange(ok.X, 1144, 1151);
            Assert.InRange(ok.Y, 992, 999);
            Assert.Empty(adb.Swipes);
        }
        finally { adb.Monitor.EndSession(); }
    }

    private static byte[] Normal(int number)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        var device = number == 9 ? "mumu5556" : "mumu5558";
        DismantleEntryTests.Paste(pixels, $"Fixtures/StageNodes/normal{number}-{device}.png", 0, 600);
        return ImageCodec.EncodePng(pixels, 1920, 1080);
    }

    private static StageNodeRecognizer CreateNodes(ObservedDevice adb) =>
        new(adb, new TemplateMatcher(), new TestLog(), Templates, (_, _) => Task.CompletedTask);

    private static HardStageEntry ExpertWork() =>
        new HardStageEntry { NormalCount = 16, HardCount = 4, HasExpert = true }.ForProgress(true);

    // 复用轨道裁片和锁图标，分别模拟锁标消失和一直锁定。两帧看见锁不能提前结束解锁观察。
    [Theory]
    [InlineData(true, WorkStageNodeState.Incomplete)]
    [InlineData(false, WorkStageNodeState.Locked)]
    public async Task ExpertLockAfterTutorial_WaitsWithoutGuessing(bool unlocks, WorkStageNodeState expected)
    {
        var frame = StageNodeRecognizerTests.ExpertFrame();
        var ready = ImageCodec.EncodePng(frame.Bgra, 1920, 1080);
        DismantleEntryTests.Paste(frame.Bgra, Path.Combine(Templates, "hard_base_lock_glyph.png"), 771, 821);
        var locked = ImageCodec.EncodePng(frame.Bgra, 1920, 1080);
        var adb = new ObservedDevice(locked) { TutorialAt = i => i == 1 };
        adb.ReadActiveTick = () => adb.ScreenshotCount * 4000L;
        if (unlocks) adb.EnqueueScreenshots(locked, ready, ready);
        using var nodes = new StageNodeRecognizer(adb, new TemplateMatcher(), new TestLog(), Templates,
            (_, _) => Task.CompletedTask, new StageNodeRecognizerTests.RailNumbers((409, 703, 3), (600, 643, 4), (790, 703, 1)));
        var work = ExpertWork();
        Assert.Equal(WorkStageNodeState.Locked, nodes.RecognizeSelected(frame, work)?.State);
        var result = await nodes.ReadNodeAsync("test", work, default, forProgress: true);
        Assert.Equal(new WorkStagePosition(WorkStageKind.Expert, 1, 21), result?.Position);
        Assert.Equal(expected, result!.State);
        Assert.Equal(unlocks ? 4 : 5, adb.ScreenshotCount);
        Assert.Empty(adb.Taps);
    }

    [Fact]
    public async Task SameNumberAcrossTutorial_DoesNotConfirmOldSelection()
    {
        var old = Normal(9);
        var fresh = Normal(11);
        var adb = new ObservedDevice(old) { TutorialAt = i => i == 2, ReadActiveTick = () => 0 };
        adb.EnqueueScreenshots(old, fresh, fresh);
        using var nodes = CreateNodes(adb);
        var result = await nodes.ReadNodeAsync("test", ExpertWork(), default, forProgress: true);
        Assert.Equal(11, result?.Number);
        Assert.Equal(4, adb.ScreenshotCount);
        Assert.Empty(adb.Taps);
    }

    [Fact]
    public async Task TutorialOnLastPoll_RestoresBothTimeAndPollBudget()
    {
        const int last = 1 + GameTiming.MinimumRecognitionWindowMs / GameTiming.ConfirmationIntervalMs;
        var blank = ImageCodec.EncodePng(TestImageFactory.CreateBgra(1920, 1080, 20), 1920, 1080);
        var fresh = Normal(11);
        var adb = new ObservedDevice(blank) { TutorialAt = i => i == last };
        adb.ScreenshotProvider = () => adb.ScreenshotCount <= last ? blank : fresh;
        adb.ReadActiveTick = () => adb.ScreenshotCount < last ? 0 : 13000;
        using var nodes = CreateNodes(adb);
        var result = await nodes.ReadNodeAsync("test", ExpertWork(), default, forProgress: true);
        Assert.Equal(11, result?.Number);
        Assert.Equal(last + 2, adb.ScreenshotCount);
        Assert.Empty(adb.Taps);
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task MissingNode_OnlyProgressGetsOneNewWindow(bool progress, int expectedReads)
    {
        var blank = ImageCodec.EncodePng(TestImageFactory.CreateBgra(1920, 1080, 20), 1920, 1080);
        var adb = new ObservedDevice(blank) { TutorialAt = _ => true };
        adb.ScreenshotFailure = i => i > expectedReads ? new InvalidOperationException("重复教程延长了时限") : null;
        adb.ReadActiveTick = () => adb.ScreenshotCount * 13000L;
        using var nodes = CreateNodes(adb);
        Assert.Null(await nodes.ReadNodeAsync("test", ExpertWork(), default, progress));
        Assert.Equal(expectedReads, adb.ScreenshotCount);
        Assert.Empty(adb.Taps);
    }
}
