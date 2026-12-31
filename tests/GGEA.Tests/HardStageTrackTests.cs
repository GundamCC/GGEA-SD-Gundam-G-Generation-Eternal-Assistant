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
    public async Task ExpertEntry_ApSkipRechecksPassedExpertBeforeHard()
    {
        var work = new HardStageEntry { Id = 21, NormalCount = 16, HardCount = 4, HasExpert = true };
        const int expert = HardStageEntry.ExpertIndex;
        var adb = new FakeAdbService(TestImageFactory.CreateStageMenuPng());
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        var reader = new Reader([
            new(4, 4, 3, 4), new(4, 4, 3, expert, 705), new(null, expert, 3, expert, 706),
            new(null, 4, 3, expert, 706), new(null, expert, 3, expert, 706),
            new(null, expert, 3, expert, 706),
            new(null, expert, 3, expert, 510), new(4, 4, 3, expert),
            new(null, expert, 3, expert, 510), new(4, 4, 3, expert, 510), new(4, 4, 3, expert, 510)
        ]);
        var stages = new StageService(automation, new FakeStageWorkRecognizer(), log,
            new StageNavigationOptions { PageSettleMs = 0, TitlePollIntervalMs = 1 }, reader, reader, new Navigator());
        var skipped = new List<int>();
        var service = new ApConsumptionService(stages, (_, _, _) => throw new InvalidOperationException("未复核目标"), log)
        {
            SkipMainTrack = (_, _, check, token) =>
            {
                var frame = ImageCodec.DecodePng(TestImageFactory.StageFrame());
                // 略过按钮可能先出现在旧关。EX 和 HARD 两个方向都必须拒绝旧光圈。
                Assert.False(check(frame, token));
                Assert.True(check(frame, token));
                skipped.Add(Assert.IsType<int>(stages.Context.CurrentHardIndex));
                return Task.FromResult(StageSkipResult.Ok("已结算"));
            }
        };
        var row = new ApConsumptionWorkItem { WorkId = 21, HardCount = 4, HasExpert = true, Expert = true, Hard4 = true };
        var result = await service.ExecuteAsync("serial", [row],
            new() { Anchors = [new() { Name = "navStage", X = 920, Y = 880 }] },
            new() { Anchors = [new() { Name = "mainStage", X = 310, Y = 712 }, new() { Name = "stageTitle" }] },
            new() { Positions = [new() { Id = 21 }] }, [work]);
        Assert.True(result.Success, result.Message);
        Assert.Equal(new[] { expert, 4 }, skipped);
        Assert.Equal(new[] { (705, 728), (510, 728) }, adb.Taps.Where(p => p.Y == 728));
    }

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

    /// <summary>首次进场和结算回家重开都停在 EXPERT。节点仅一帧可点，旧标题不能冒充点击结果。</summary>
    [Fact]
    public async Task ExpertEntry_ApPlanSelectsPassedHardAndResumesOnlyRemainingTargets()
    {
        var adb = new FakeAdbService(TestImageFactory.CreateStageMenuPng());
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        var work = new HardStagesService(log).Load(ConfigService.ResolvePath("resources/hard_stages.json"))
            .HardStages.Single(w => w.Id == 21);
        var expert = new Frame(null, null, 3, 4, UnmappedHalo: true);
        var reader = new Reader([
            expert, expert with { Title = 4, PassedX = 553 }, expert with { Title = 4 }, new(null, 4, 3, 4),
            new(null, HardStageEntry.ExpertIndex, 3, 6, 553), new(null, 4, 3, 6, 553),
            expert, expert with { PassedX = 295 }, new(null, 3, 3, 4),
            new(null, HardStageEntry.ExpertIndex, 3, 6, 295), new(null, 3, 3, 6, 295),
            expert with { Title = 3, PassedX = 301 }, new(null, 3, 3, 4, 309)
        ]);
        var stages = new StageService(automation, new FakeStageWorkRecognizer(), log,
            new StageNavigationOptions { PageSettleMs = 0, TitlePollIntervalMs = 1 }, reader, reader, new Navigator());
        var skipped = new List<int>();
        var service = new ApConsumptionService(stages, (_, _, _) => throw new InvalidOperationException("未复核目标"), log)
        {
            SkipMainTrack = (_, _, check, token) =>
            {
                var frame = ImageCodec.DecodePng(TestImageFactory.StageFrame());
                // 方案未勾选 EX。选好 HARD 后若画面切回已通关的 EX，绝不能发起略过。
                Assert.False(check(frame, token));
                Assert.True(check(frame, token));
                skipped.Add(Assert.IsType<int>(stages.Context.CurrentHardIndex));
                return Task.FromResult(StageSkipResult.Ok("已结算") with { SettledAtHome = skipped.Count == 1 });
            }
        };
        var plan = new ApConsumptionWorkItem { WorkId = work.Id, Work = work.Work, HardCount = work.HardCount, Hard3 = true, Hard4 = true };
        var result = await service.ExecuteAsync("serial", [plan],
            new() { Anchors = [new() { Name = "navStage", X = 920, Y = 880 }] },
            new() { Anchors = [new() { Name = "mainStage", X = 310, Y = 712 }, new() { Name = "stageTitle" }] },
            new() { Positions = [new() { Id = work.Id }] }, [work]);

        Assert.True(result.Success, result.Message);
        Assert.Equal(new[] { 4, 3 }, skipped);
        Assert.Equal(13, reader.ReadCount);
        Assert.Equal(new[] { (553, 728), (295, 728) }, adb.Taps.Where(p => p.Y == 728));
        Assert.Empty(adb.Swipes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpertEntry_StaleTitleWithoutMatchingHardHaloCannotAuthorizeSkip(bool unmapped)
    {
        var stale = new Frame(4, null, 3, 4, 572, UnmappedHalo: unmapped);
        var adb = await Replay(new HardStageEntry { Id = 21, HardCount = 4, HasExpert = true }, 4, 4, false,
            stale, stale with { PassedX = null });
        Assert.Equal(new[] { (572, 728) }, adb.Taps);
        Assert.Empty(adb.Swipes);
    }

    private static Task<FakeAdbService> Replay(int count, int start, int target, bool success, params Frame[] frames)
        => Replay(new HardStageEntry { Id = 16, NormalCount = 24, HardCount = count }, start, target, success, frames);

    private static async Task<FakeAdbService> Replay(HardStageEntry work, int start, int target, bool success, params Frame[] frames)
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
        service.Context.SetWorkStageList("serial", StageMapMode.Main, work.Id, start);
        var result = await service.SelectHardStageAsync("serial", layout, [work], work.Id, target);
        Assert.Equal(success, result.Success);
        if (success) Assert.Equal(target, service.Context.CurrentHardIndex);
        else Assert.Equal(StageNavigationFailure.TitleNotRecognized, result.Failure);
        return adb;
    }

    private sealed class Navigator : IWorkLogoNavigator
    {
        public Task<WorkLogoNavigationResult> OpenAsync(string serial, UiLayout mainLayout, UiLayout stageLayout,
            StageWorkPositionsData positions, IReadOnlyList<HardStageEntry> works, HardStageEntry target, CancellationToken ct)
            => Task.FromResult(new WorkLogoNavigationResult(StageNavigationResult.Ok("已选择作品"), null));
    }

    private sealed record Frame(int? Title, int? Selected, int? First, int? Last, int? PassedX = null, bool UnmappedHalo = false);

    private sealed class Reader(Frame[] frames) : IHardStageTrackReader, IStageTitleRecognizer
    {
        private int _index = -1;
        public int ReadCount => _index + 1;
        public HardTrackObservation ReadHardTrack(ScreenImage screen, HardStageEntry work, int target, CancellationToken ct)
        {
            _index = Math.Min(_index + 1, frames.Length - 1);
            var frame = frames[_index];
            return new(frame.Selected, frame.First, frame.Last,
                frame.PassedX is int x ? new Roi(x - 10, 708, 20, 40) : null, false)
                { UnmappedHalo = frame.UnmappedHalo };
        }

        public Task<StageTitleMatch?> RecognizeAsync(string serial, Roi titleRoi, double threshold = .90,
            CancellationToken ct = default) => Task.FromResult(frames[_index].Title is int n
                ? new StageTitleMatch(n, .99, 1450, 130, titleRoi) : null);

        public Task<StageNodeRecognition?> RecognizeSelectedAsync(string serial, HardStageEntry work,
            CancellationToken ct = default) => throw new InvalidOperationException();
    }
}
