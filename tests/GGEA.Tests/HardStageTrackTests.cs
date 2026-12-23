using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>主线选关回放。每次截图推进时间，区分点击前、过渡中和最终落点。</summary>
public sealed class HardStageTrackTests
{
    [Fact]
    public async Task EntryDriftsFromThreeToTwo_ReacquiresTargetEvenWhenTitleFades()
    {
        var adb = await Replay(3, 3, 3, true,
            new(3, 3, 1, 3, 790), // 旧标题和光圈同时还在末关
            new(3, 2, 1, 3, 790), // 入场时右侧标题还没更新
            new(null, 2, 1, 3, 769),
            new(2, 2, 1, 3),
            new(3, 3, 1, 3));

        Assert.Equal(new[] { (769, 728) }, adb.Taps);
    }

    [Fact]
    public async Task FiveHardWrongLanding_RetriesOnceAtNewPositionAfterTransition()
    {
        var adb = await Replay(5, 5, 2, true,
            new(5, 5, 2, 5, 266),
            new(5, 5, 2, 5, 266),
            new(1, 1, 1, 4, 365),
            new(1, 1, 1, 4, 383),
            new(2, 2, 1, 4));

        Assert.Equal(new[] { (266, 728), (383, 728) }, adb.Taps);
    }

    [Theory]
    [InlineData(1, 5, 420, 180)]
    [InlineData(5, 1, 180, 420)]
    public async Task ClippedTarget_ScrollsThenUsesOnlyNewCoordinates(int start, int target, int from, int to)
    {
        var before = new Frame(start, start, start == 1 ? 1 : 2, start == 1 ? 4 : 5);
        var adb = await Replay(5, start, target, true, before, before,
            new(start, null, target == 1 ? 1 : 2, target == 1 ? 4 : 5, 471), new(target, null, null, null));

        Assert.Equal(new[] { (from, 540, to, 540, 650) }, adb.Swipes);
        Assert.Equal(new[] { (471, 728) }, adb.Taps);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public async Task AlreadySelected_UsesPassedEvidenceWithoutAnotherTap(int index)
    {
        var adb = await Replay(5, index, index, true, new(index, null, index, index, 512), new(null, index, index, index));
        Assert.Empty(adb.Taps);
        Assert.Empty(adb.Swipes);
    }

    [Fact]
    public async Task SingleHardStillNeedsPassedEvidence()
    {
        var adb = await Replay(1, 1, 1, false, new Frame(1, 1, 1, 1));
        Assert.Empty(adb.Taps);
    }

    [Fact]
    public async Task MissingPassedEvidence_DoesNotUseCachedSelectionOrInferLock()
    {
        var adb = await Replay(3, 2, 2, false, new(2, 2, 1, 3), new(null, null, null, null), new(1, 1, 1, 3));
        Assert.Empty(adb.Taps);
        Assert.Empty(adb.Swipes);
    }

    [Fact]
    public async Task NeverReachesTarget_LimitsNavigationAndCannotAuthorizeSkip()
    {
        var adb = await Replay(5, 5, 2, false, new(5, 5, 2, 5, 255), new(1, 1, 1, 4, 348));
        Assert.Equal(new[] { (255, 728), (348, 728) }, adb.Taps);
    }

    private static async Task<FakeAdbService> Replay(int count, int start, int target, bool success, params Frame[] frames)
    {
        var adb = new FakeAdbService(TestImageFactory.StageFrame());
        adb.ReadActiveTick = () => adb.ScreenshotCount * 2000L;
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        var reader = new Reader(frames);
        var service = new StageService(automation, new FakeStageWorkRecognizer(), log, new StageNavigationOptions
        {
            PageSettleMs = 0, TitleWaitTimeoutMs = 10000, TitlePollIntervalMs = 1
        }, reader, reader);
        var layout = new UiLayout { Anchors = [new() { Name = "stageTitle", X = 1000, Y = 70, Width = 900, Height = 120 }] };
        var work = new HardStageEntry { Id = 16, NormalCount = 24, HardCount = count };
        service.Context.SetWorkStageList("serial", StageMapMode.Main, work.Id, start);
        var result = await service.SelectHardStageAsync("serial", layout, [work], work.Id, target);
        Assert.Equal(success, result.Success);
        if (success) Assert.Equal(target, service.Context.CurrentHardIndex);
        else Assert.Equal(StageNavigationFailure.TitleNotRecognized, result.Failure);
        return adb;
    }

    private sealed record Frame(int? Title, int? Selected, int? First, int? Last, int? PassedX = null);

    private sealed class Reader(Frame[] frames) : IHardStageTrackReader, IStageTitleRecognizer
    {
        private int _index = -1;
        public HardTrackObservation ReadHardTrack(ScreenImage screen, HardStageEntry work, int target, CancellationToken ct)
        {
            _index = Math.Min(_index + 1, frames.Length - 1);
            var frame = frames[_index];
            return new(frame.Selected, frame.First, frame.Last,
                frame.PassedX is int x ? new Roi(x - 10, 708, 20, 40) : null, false);
        }

        public Task<StageTitleMatch?> RecognizeAsync(string serial, Roi titleRoi, double threshold = .90,
            CancellationToken ct = default) => Task.FromResult(frames[_index].Title is int n
                ? new StageTitleMatch(n, .99, 1450, 130, titleRoi) : null);

        public Task<StageNodeRecognition?> RecognizeSelectedAsync(string serial, HardStageEntry work,
            CancellationToken ct = default) => throw new InvalidOperationException();
    }
}
