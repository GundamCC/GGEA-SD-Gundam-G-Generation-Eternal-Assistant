using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>AP 消耗略过流程测试。</summary>
public class ApConsumptionServiceTests
{
    private sealed class HistoryStub(List<string> actions) : IHistoryApNavigation
    {
        public Task<StageNavigationResult> OpenAsync(string serial, UiLayout mainLayout, UiLayout stageLayout,
            int workId, CancellationToken ct)
        {
            actions.Add($"进入历史{workId}");
            return Task.FromResult(StageNavigationResult.Ok("已进入"));
        }

        public Task<StageNavigationResult> SelectAsync(int target, CancellationToken ct)
        {
            actions.Add($"选择{target}");
            return Task.FromResult(target == 2
                ? StageNavigationResult.Fail(StageNavigationFailure.WorkStageLocked, "未通关")
                : StageNavigationResult.Ok("已选择"));
        }

        public bool IsExpectedHard(ScreenImage frame, CancellationToken ct) => true;

        public Task<StageNavigationResult> ConfirmAsync(int target, CancellationToken ct)
        {
            actions.Add($"确认{target}");
            return Task.FromResult(StageNavigationResult.Ok("已确认"));
        }

        public void Dispose() => actions.Add("释放");
    }

    [Fact]
    public async Task MixedPlan_SwitchesViaHome_AndOnlyReopensRemainingHardAfterSettlement()
    {
        var adb = new FakeAdbService(CreateStageMenuPng());
        var log = new TestLog();
        var work = new FakeStageWorkRecognizer();
        work.EnqueueFindResults(new StageWorkMatch("mobile_suit_gundam", .92, 734, 445, true));
        var titles = new FakeStageTitleRecognizer();
        titles.EnqueueResults(CreateTitle(3), CreateTitle(3), CreateTitle(3));
        var stages = CreateStageService(adb, work, titles, log);
        var actions = new List<string>();
        var service = new ApConsumptionService(stages, (_, _, _) =>
        {
            actions.Add($"主线{stages.Context.CurrentHardIndex}");
            return Task.FromResult(StageSkipResult.Ok("已结算"));
        }, log)
        {
            History = new(() => new HistoryStub(actions), (_, _, _, _) =>
            {
                var first = !actions.Contains("历史略过");
                actions.Add("历史略过");
                return Task.FromResult(StageSkipResult.Ok("已结算") with { SettledAtHome = first });
            }, (_, _) => { actions.Add("回主页"); return Task.CompletedTask; })
        };
        var chain = new ApConsumptionTaskChain("serial", [
            new() { IsHistory = true, WorkId = 7, Work = "X Astray", HardCount = 3, Hard1 = true, Hard2 = true, Hard3 = true },
            new() { WorkId = 7, Work = "F91", HardCount = 3, Hard3 = true },
            new() { IsHistory = true, WorkId = 1, Work = "历史作品", HardCount = 3, Hard1 = true }
        ]);
        var result = await service.ExecuteAsync("serial", chain, CreateMainLayout(), CreateStageLayout(),
            CreatePositions((7, 1000, 400)), CreateWorks((7, "F91", 5, 3, "f91.png")));
        Assert.True(result.Success, result.Message);
        Assert.Equal(3, chain.SuccessCount);
        Assert.Equal(new[] { "进入历史7", "选择3", "历史略过", "进入历史7", "选择2", "选择1", "历史略过", "确认1",
            "回主页", "主线3", "回主页", "进入历史1", "选择1", "历史略过", "确认1", "释放" }, actions);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unconfirmed")]
    [InlineData("insufficient")]
    public async Task HistoryFailure_NeverUsesSameNumberMainOrRepeatsBatch(string reason)
    {
        var adb = new FakeAdbService(CreateStageMenuPng());
        var log = new TestLog();
        var stages = CreateStageService(adb, new FakeStageWorkRecognizer(), new FakeStageTitleRecognizer(), log);
        var actions = new List<string>();
        var service = new ApConsumptionService(stages, (_, _, _) => throw new InvalidOperationException(), log)
        {
            History = reason == "missing" ? null : new(() => new HistoryStub(actions), (_, _, _, _) =>
            {
                actions.Add("历史略过");
                return Task.FromResult(reason == "insufficient" ? StageSkipResult.ApInsufficient("体力不足")
                    : StageSkipResult.Fail("余次未确认") with { AwaitingStageConfirmation = true, ExecutedCount = 1 });
            }, (_, _) => throw new InvalidOperationException())
        };
        var chain = new ApConsumptionTaskChain("serial", [
            new() { IsHistory = true, WorkId = 7, Work = "X Astray", HardCount = 3, Hard1 = true, Hard3 = true }
        ]);
        var result = await service.ExecuteAsync("serial", chain, CreateMainLayout(), CreateStageLayout(),
            CreatePositions((7, 1000, 400)), CreateWorks((7, "F91", 5, 3, "f91.png")));
        Assert.Empty(adb.Taps);
        Assert.Equal(reason == "insufficient", chain.IsCompleted);
        Assert.Equal(reason != "insufficient", result.IsInterrupted);
        if (reason == "missing") Assert.Empty(actions);
        else Assert.Equal(new[] { "进入历史7", "选择3", "历史略过", "释放" }, actions);
    }

    /// <summary>关卡菜单未确认时 AP 队列保留当前位置，向用户报告卡顿且不继续消费。</summary>
    [Fact]
    public async Task MenuTitleMissing_InterruptsWithHomeLagReminder()
    {
        var adb = new FakeAdbService(ImageCodec.EncodePng(TestImageFactory.CreateBgra(1920, 1080, 20), 1920, 1080));
        var log = new TestLog();
        var automation = new AutomationService(adb, new TemplateMatcher(), log);
        var title = new FakeStageTitleRecognizer();
        var stage = new StageService(automation, new FakeStageWorkRecognizer(), log, CreateNavigationOptions(), title,
            menuEntry: new StageMenuEntryService(automation, log, timeoutMs: 100, pollIntervalMs: 10));
        var service = new ApConsumptionService(stage, new StageSkipService(automation, log), log);
        var chain = new ApConsumptionTaskChain("serial",
            [new() { WorkId = 7, Work = "F91", HardCount = 3, Hard1 = true }]);

        var result = await service.ExecuteAsync("serial", chain, CreateMainLayout(), CreateStageLayout(),
            CreatePositions((7, 1000, 400)), CreateWorks((7, "F91", 5, 3, "f91.png")));

        Assert.False(result.Success);
        Assert.True(result.IsInterrupted);
        Assert.Contains("请检查主界面是否卡顿", result.Message);
        Assert.Equal(result.Message, chain.InterruptionReason);
        Assert.Equal(0, chain.CurrentIndex);
        Assert.Equal(new[] { (1000, 950) }, adb.Taps);
        Assert.Equal(0, title.CallCount);
    }

    /// <summary>导航中断写入普通日志和最终摘要，保留当前作品供恢复且不继续消耗 AP。</summary>
    [Fact]
    public async Task NavigationInterrupted_PreservesReasonInSummaryAndLog()
    {
        var adb = new FakeAdbService(CreateStageMenuPng());
        var log = new TestLog();
        var stage = CreateStageService(adb, new FakeStageWorkRecognizer(), new FakeStageTitleRecognizer(), log);
        var service = new ApConsumptionService(stage,
            new StageSkipService(new AutomationService(adb, new TemplateMatcher(), log), log), log);
        var chain = new ApConsumptionTaskChain("serial",
            [new() { WorkId = 7, Work = "F91", HardCount = 3, Hard1 = true }]);
        // 缺少导航依赖的 WebP 路径稳定返回中断，覆盖与重试耗尽相同的服务分支。
        var result = await service.ExecuteAsync("serial", chain, CreateMainLayout(), CreateStageLayout(),
            CreatePositions((7, 1000, 400)), CreateWorks((7, "F91", 5, 3, "f91.webp")));
        Assert.True(result.IsInterrupted);
        Assert.Equal(result.Message, chain.InterruptionReason);
        Assert.Contains($"已中断：{result.Message}", chain.GetExecutionSummary());
        Assert.Contains(log.Entries, entry => entry.Level == "WARN" && entry.Message.Contains(result.Message));
        Assert.Equal(0, chain.CurrentIndex);
        Assert.Empty(adb.Taps);
    }

    /// <summary>F91 当前 HARD3 时，应按倒序略过 HARD3、HARD1。</summary>
    [Fact]
    public async Task ExecuteAsync_SkipsHard3ThenHard1()
    {
        var adb = new FakeAdbService(CreateStageMenuPng());
        var log = new TestLog();
        var workRecognizer = new FakeStageWorkRecognizer();
        workRecognizer.EnqueueFindResults(
            null,
            null,
            new StageWorkMatch("mobile_suit_gundam", 0.92, 734, 445, true));
        var titleRecognizer = new FakeStageTitleRecognizer();
        titleRecognizer.EnqueueResults(
            CreateTitle(3),
            CreateTitle(3),
            CreateTitle(3),
            CreateTitle(1),
            CreateTitle(1));

        var stageService = CreateStageService(adb, workRecognizer, titleRecognizer, log);
        var skipService = new StageSkipService(
            new AutomationService(adb, new TemplateMatcher(), log),
            log,
            new StageSkipOptions
            {
                SkipDialogWaitMs = 0,
                SettleAfterOkMs = 0,
                SkipResultTimeoutMs = 0,
            });
        var service = WithFixtureSettlement(stageService, skipService, log);

        var plan = new[]
        {
            new ApConsumptionWorkItem
            {
                WorkId = 7,
                Work = "F91",
                HardCount = 3,
                Hard1 = true,
                Hard3 = true,
            },
        };

        var result = await service.ExecuteAsync(
            "serial",
            plan,
            CreateMainLayout(),
            CreateStageLayout(),
            CreatePositions((7, 1000, 400)),
            CreateWorks((7, "F91", 5, 3, "f91.png")));

        Assert.True(result.Success, result.Message);
        // 进场已选 HARD 3，只需点击槽位 3 切到 HARD 1。
        Assert.DoesNotContain((790, 730), adb.Taps);
        Assert.Contains((415, 780), adb.Taps);
        // 每次略过都包含：略过、执行、结果 OK
        Assert.Equal(2, adb.Taps.Count(tap => tap == (1674, 710)));
        Assert.Equal(2, adb.Taps.Count(tap => tap == (1150, 850)));
        Assert.Equal(2, adb.Taps.Count(tap => tap == (1676, 988)));
        Assert.Equal(5, titleRecognizer.CallCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnconfirmedSkipReceiptResumesOnlyFromHomeAndNeverResends(bool home)
    {
        var chain = new ApConsumptionTaskChain("serial", [
            new() { WorkId = 7, Work = "F91", Hard3 = true },
            new() { WorkId = 8, Work = "ZZ", Hard1 = true }]);
        var steps = new List<string> { "首次领取" };
        await DailyQueueRunner.RunAsync(async () =>
        {
            var result = await chain.RunDailyAsync(_ =>
            {
                steps.Add(chain.CurrentItem!.Work);
                if (chain.CurrentIndex == 0) return Task.FromResult(ApConsumptionResult.Fail("结算后缺号"));
                chain.MarkCurrentCompleted();
                return Task.FromResult(ApConsumptionResult.CompletedWithFailures(chain.GetExecutionSummary()));
            }, (_, _) => Task.FromResult(home), default);
            if (result.IsInterrupted) return DailyQueueOutcome.Unsafe;
            steps.Add("后续每日任务");
            return DailyQueueOutcome.Completed;
        }, () => { steps.Add("队尾领取"); return Task.CompletedTask; }, default);
        Assert.Equal(home ? new[] { "首次领取", "F91", "ZZ", "后续每日任务", "队尾领取" } :
            new[] { "首次领取", "F91" }, steps);
        Assert.Equal(home ? 1 : 0, chain.FailureCount);
    }

    [Fact]
    public async Task MissingTitleAndNode_RecordsFailureWithoutAssumingCanvas()
    {
        var adb = new FakeAdbService(CreateStageMenuPng());
        var work = new FakeStageWorkRecognizer();
        work.EnqueueFindResults(new StageWorkMatch("mobile_suit_gundam", .92, 734, 445, true));
        var log = new TestLog();
        var stages = CreateStageService(adb, work, new FakeStageTitleRecognizer(), log,
            CreateNavigationOptions(titleNodeFallbackWaitMs: 0), new FakeStageNodeRecognizer());
        var chain = new ApConsumptionTaskChain("serial", [new() { WorkId = 7, Work = "F91", HardCount = 3, Hard1 = true }]);
        var service = new ApConsumptionService(stages, (_, _, _) => throw new InvalidOperationException("未知页面不应消费"), log);
        var result = await chain.RunDailyAsync(ct => service.ExecuteAsync("serial", chain, CreateMainLayout(),
            CreateStageLayout(), CreatePositions((7, 1000, 400)), CreateWorks((7, "F91", 5, 3, "f91.png")), ct),
            (_, _) => Task.FromResult(true), default);
        Assert.False(result.Success);
        Assert.Equal(1, chain.FailureCount);
        Assert.Equal(0, chain.SuccessCount);
        Assert.DoesNotContain((130, 50), adb.Taps);
        Assert.False(stages.Context.IsReliable);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SettledAtHome_OnlyRemainingTargetsCanRun(bool exhausted)
    {
        var adb = new FakeAdbService(CreateStageMenuPng());
        var log = new TestLog();
        var work = new FakeStageWorkRecognizer();
        var anchor = new StageWorkMatch("mobile_suit_gundam", .92, 734, 445, true);
        work.EnqueueFindResults(anchor, anchor);
        var titles = new FakeStageTitleRecognizer();
        titles.EnqueueResults(CreateTitle(3), CreateTitle(3), CreateTitle(3), CreateTitle(1), CreateTitle(1));
        var stages = CreateStageService(adb, work, titles, log);
        var sent = new List<int>();
        var service = new ApConsumptionService(stages, (_, _, _) =>
        {
            sent.Add(stages.Context.CurrentHardIndex!.Value);
            return Task.FromResult(StageSkipResult.Ok("已结算") with { SettledAtHome = sent.Count == 1,
                IsApInsufficient = exhausted });
        }, log);
        var result = await service.ExecuteAsync("serial",
            new[] { new ApConsumptionWorkItem { WorkId = 7, Work = "F91", HardCount = 3, Hard3 = true, Hard1 = true } },
            CreateMainLayout(), CreateStageLayout(), CreatePositions((7, 1000, 400)), CreateWorks((7, "F91", 5, 3, "f91.png")));
        Assert.True(result.Success, result.Message);
        Assert.Equal(exhausted ? new[] { 3 } : new[] { 3, 1 }, sent);
        Assert.Equal(exhausted ? 1 : 2, adb.Taps.Count(tap => tap == (1000, 950)));
    }

    [Fact]
    public async Task UnreadableDailyApEndsOnlyApChainAndAllowsFinalClaim()
    {
        var adb = new FakeAdbService(CreateStageMenuPng());
        var log = new TestLog();
        var work = new FakeStageWorkRecognizer();
        work.EnqueueFindResults(null, null, new StageWorkMatch("mobile_suit_gundam", .92, 734, 445, true));
        var titles = new FakeStageTitleRecognizer();
        titles.EnqueueResults(CreateTitle(3), CreateTitle(3));
        var service = new ApConsumptionService(CreateStageService(adb, work, titles, log), (_, _, _) =>
            Task.FromResult(StageSkipResult.Fail("无法确认关卡体力") with { DailyApBudgetUnreadable = true }), log);
        var chain = new ApConsumptionTaskChain("serial", [new() { WorkId = 7, Work = "F91", HardCount = 3, Hard3 = true }]);
        var steps = new List<string>();
        var outcome = await DailyQueueRunner.RunAsync(async () =>
        {
            steps.Add("首次领取");
            var ap = await service.ExecuteAsync("serial", chain, CreateMainLayout(), CreateStageLayout(),
                CreatePositions((7, 1000, 400)), CreateWorks((7, "F91", 5, 3, "f91.png")));
            Assert.False(ap.Success);
            if (ap.IsInterrupted) return DailyQueueOutcome.Interrupted;
            steps.Add("后续任务");
            return DailyQueueOutcome.Completed;
        }, () => { steps.Add("队尾领取"); return Task.CompletedTask; }, default);
        Assert.Equal(DailyQueueOutcome.Completed, outcome);
        Assert.Equal(1, chain.FailureCount);
        Assert.Equal(new[] { "首次领取", "后续任务", "队尾领取" }, steps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialBatchWithThreeApLeftStopsBeforeNextStage(bool awaitingStageConfirmation)
    {
        var adb = new FakeAdbService(CreateStageMenuPng());
        var log = new TestLog();
        var work = new FakeStageWorkRecognizer();
        work.EnqueueFindResults(null, null, new StageWorkMatch("mobile_suit_gundam", .92, 734, 445, true));
        var titles = new FakeStageTitleRecognizer();
        titles.EnqueueResults(CreateTitle(3), CreateTitle(3), CreateTitle(3));
        var stage = CreateStageService(adb, work, titles, log);
        var calls = 0;
        var service = new ApConsumptionService(stage, (_, _, _) =>
        {
            Assert.Equal(1, ++calls);
            var result = awaitingStageConfirmation ? StageSkipResult.Fail("返回标记超时") : StageSkipResult.Ok("OK");
            return Task.FromResult(result with { AwaitingStageConfirmation = awaitingStageConfirmation, ExecutedCount = 2, RemainingAp = 3, IsApInsufficient = true });
        }, log);
        var plan = new ApConsumptionWorkItem[] { new() { WorkId = 7, Work = "F91", HardCount = 3, Hard1 = true, Hard3 = true } };
        var result = await service.ExecuteAsync("serial", plan, CreateMainLayout(), CreateStageLayout(),
            CreatePositions((7, 1000, 400)), CreateWorks((7, "F91", 5, 3, "f91.png")));
        Assert.True(result.Success, result.Message);
        Assert.Equal(1, calls);
        Assert.DoesNotContain((415, 780), adb.Taps);
    }

    /// <summary>首次进入和结算回主页后重进都停在 HARD 1，已通关的高关仍按计划倒序执行一次。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntryAtHard1_ProcessesHigherClearedTargetsWithoutReplayingSettledOnes(bool returnsHome)
    {
        var adb = new FakeAdbService(CreateStageMenuPng());
        var log = new TestLog();
        var work = new FakeStageWorkRecognizer();
        var anchor = new StageWorkMatch("mobile_suit_gundam", .92, 734, 445, true);
        work.EnqueueFindResults(anchor, anchor);
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        var track = new F91Track(adb, clearedThrough: 3);
        var stage = new StageService(automation, work, log, CreateNavigationOptions(), track, track);
        var sent = new List<int>();
        var service = new ApConsumptionService(stage, (_, _, _) =>
        {
            Assert.Equal(track.Selected, stage.Context.CurrentHardIndex);
            sent.Add(track.Selected);
            return Task.FromResult(StageSkipResult.Ok("已结算") with { SettledAtHome = returnsHome && sent.Count == 1 });
        }, log);

        var result = await service.ExecuteAsync("serial",
            new[] { new ApConsumptionWorkItem { WorkId = 7, Work = "F91", HardCount = 3, Hard1 = true, Hard2 = true, Hard3 = true } },
            CreateMainLayout(), CreateStageLayout(), CreatePositions((7, 1000, 400)), CreateWorks((7, "F91", 5, 3, "f91.png")));

        Assert.True(result.Success, result.Message);
        Assert.Equal(new[] { 3, 2, 1 }, sent);
        Assert.Equal(returnsHome ? 2 : 1, adb.Taps.Count(t => t == (1675, 900)));
        Assert.Equal(new[] { (788, 732), (598, 672), (408, 732) }, adb.Taps.Where(t => t.X is 788 or 598 or 408));
    }

    /// <summary>跳过尚未通关的 HARD 2/3。只有计划勾选了已通关的 HARD 1 才能发起略过。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_SkipsOnlyConfirmedUnclearedTargets(bool includeClearedTarget)
    {
        var menu = CreateStageMenuPng();
        var resultPath = ConfigService.ResolvePath("resources/templates/stage/skip/skip_result.png");
        var title = ImageCodec.DecodePng(File.ReadAllBytes(resultPath));
        var resultPixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        for (var row = 0; row < title.Height; row++)
            Buffer.BlockCopy(title.Bgra, row * title.Width * 4, resultPixels, ((30 + row) * 1920 + 820) * 4, title.Width * 4);
        var resultPage = ImageCodec.EncodePng(resultPixels, 1920, 1080);
        var adb = new FakeAdbService(menu);
        // 执行略过后才出示结果标题，结果 OK 后恢复关卡画面。
        adb.ScreenshotProvider = () => adb.Taps.LastOrDefault() == (1150, 850) ? resultPage : menu;
        var log = new TestLog();
        var workRecognizer = new FakeStageWorkRecognizer();
        workRecognizer.EnqueueFindResults(
            null,
            null,
            new StageWorkMatch("mobile_suit_gundam", 0.92, 734, 445, true));
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        var track = new F91Track(adb, clearedThrough: 1);
        var stageService = new StageService(automation, workRecognizer, log, CreateNavigationOptions(), track, track);
        var skipService = new StageSkipService(
            automation,
            log,
            new StageSkipOptions { SkipDialogWaitMs = 0, SettleAfterOkMs = 0, SkipResultTemplatePath = resultPath });
        var service = WithFixtureSettlement(stageService, skipService, log);

        var plan = new[]
        {
            new ApConsumptionWorkItem
            {
                WorkId = 7,
                Work = "F91",
                HardCount = 3,
                Hard1 = includeClearedTarget,
                Hard2 = true,
                Hard3 = true,
            },
        };

        var result = await service.ExecuteAsync(
            "serial",
            plan,
            CreateMainLayout(),
            CreateStageLayout(),
            CreatePositions((7, 1000, 400)),
            CreateWorks((7, "F91", 5, 3, "f91.png")));

        Assert.True(result.Success, result.Message);
        var expectedSkips = includeClearedTarget ? 1 : 0;
        Assert.Equal(expectedSkips, adb.Taps.Count(tap => tap == (1674, 710)));
        Assert.Equal(expectedSkips, adb.Taps.Count(tap => tap == (1150, 850)));
        Assert.DoesNotContain((415, 780), adb.Taps);
        Assert.DoesNotContain(adb.Taps, tap => tap.X is 788 or 598 or 408);
        Assert.Equal(includeClearedTarget ? new[] { 3, 2, 1 } : new[] { 3, 2 }, track.Observations.Distinct());
        Assert.Equal(2, log.Entries.Count(entry => entry.Message.Contains("尚未通关，跳过该关卡")));
        Assert.Equal(expectedSkips, log.Entries.Count(entry => entry.Message.Contains("略过成功")));
    }

    /// <summary>旧路径读到 HARD 1 且没有目标台座证据，不能盲点 HARD 3 或把未确认的计划当作完成。</summary>
    [Fact]
    public async Task ExecuteAsync_WithoutTrackCannotCertifyHigherTarget()
    {
        var menu = CreateStageMenuPng();
        var canvas = TestImageFactory.StageFrame();
        var adb = new FakeAdbService(menu);
        adb.ScreenshotProvider = () => adb.Taps.Contains((130, 50)) ? canvas : menu;
        var work = new FakeStageWorkRecognizer();
        work.EnqueueFindResults(new StageWorkMatch("mobile_suit_gundam", .92, 734, 445, true));
        var titles = new FakeStageTitleRecognizer();
        titles.EnqueueResults(CreateTitle(1));
        var log = new TestLog();
        var stages = CreateStageService(adb, work, titles, log);
        var service = new ApConsumptionService(stages, (_, _, _) => throw new InvalidOperationException("未确认目标不能消费"), log);

        var result = await service.ExecuteAsync("serial",
            new[] { new ApConsumptionWorkItem { WorkId = 7, Work = "F91", HardCount = 3, Hard3 = true } },
            CreateMainLayout(), CreateStageLayout(), CreatePositions((7, 1000, 400)), CreateWorks((7, "F91", 5, 3, "f91.png")));

        Assert.False(result.Success);
        Assert.DoesNotContain((790, 730), adb.Taps);
        Assert.DoesNotContain(log.Entries, entry => entry.Message.Contains("尚未通关，跳过该关卡"));
    }

    /// <summary>标题和轨道响应实际落点。每次进入作品都会重新选中首关，不能用旧游标代替本次关卡。</summary>
    private sealed class F91Track(FakeAdbService adb, int clearedThrough) : IHardStageTrackReader, IStageTitleRecognizer
    {
        public List<int> Observations { get; } = [];
        public int Selected => adb.Taps.LastOrDefault(t => t == (1675, 900) || t.X is 788 or 598 or 408) switch
        {
            (788, 732) => 3,
            (598, 672) => 2,
            _ => 1
        };

        public HardTrackObservation ReadHardTrack(ScreenImage screen, HardStageEntry work, int target, CancellationToken ct)
        {
            Observations.Add(target);
            var passed = target <= clearedThrough;
            return new(Selected, 1, 3, passed ? new Roi(208 + target * 190, target == 2 ? 652 : 712, 20, 40) : null, !passed);
        }

        public Task<StageTitleMatch?> RecognizeAsync(string serial, Roi titleRoi, double threshold = .90,
            CancellationToken ct = default) => Task.FromResult<StageTitleMatch?>(CreateTitle(Selected));

        public Task<StageNodeRecognition?> RecognizeSelectedAsync(string serial, HardStageEntry work,
            CancellationToken ct = default) => throw new InvalidOperationException("标题和轨道可识别，无需回退。");
    }

    /// <summary>选关重试仍失败时返回主要关卡画布、记录失败，并继续任务链中的下一作品。</summary>
    [Fact]
    public async Task ExecuteAsync_StageSelectionFails_ReturnsCanvasAndContinuesNextWork()
    {
        var adb = new FakeAdbService(CreateStageMenuPng());
        var menu = CreateStageMenuPng();
        var canvas = TestImageFactory.StageFrame();
        adb.ScreenshotProvider = () => adb.Taps.Contains((130, 50)) ? canvas : menu;
        var log = new TestLog();
        var workRecognizer = new FakeStageWorkRecognizer();
        workRecognizer.EnqueueFindResults(
            null,
            null,
            new StageWorkMatch("mobile_suit_gundam", 0.92, 734, 445, true));
        var titleRecognizer = new FakeStageTitleRecognizer();
        titleRecognizer.EnqueueResults(
            CreateTitle(3),
            CreateTitle(3),
            CreateTitle(3),
            CreateTitle(1),
            CreateTitle(1));
        var nodeRecognizer = new FakeStageNodeRecognizer();
        nodeRecognizer.EnqueueResults(new StageNodeRecognition(
            790,
            730,
            WorkStageKind.Hard,
            3,
            WorkStageNodeState.Completed,
            new WorkStagePosition(WorkStageKind.Hard, 3, 8),
            "当前选中 HARD 3，状态已通过"));

        var stageService = CreateStageService(
            adb,
            workRecognizer,
            titleRecognizer,
            log,
            nodeRecognizer: nodeRecognizer);
        var skipService = new StageSkipService(
            new AutomationService(adb, new TemplateMatcher(), log),
            log,
            new StageSkipOptions
            {
                SkipDialogWaitMs = 0,
                SettleAfterOkMs = 0,
                SkipResultTimeoutMs = 0,
            });
        var service = WithFixtureSettlement(stageService, skipService, log);
        var chain = new ApConsumptionTaskChain(
            "serial",
            new[]
            {
                new ApConsumptionWorkItem { WorkId = 1, Work = "Failed", HardCount = 3, Hard1 = true },
                new ApConsumptionWorkItem { WorkId = 2, Work = "Next", HardCount = 1, Hard1 = true },
            });
        var positions = CreatePositions((1, 1000, 400), (2, 2500, 400));
        var works = CreateWorks(
            (1, "Failed", 5, 3, "failed.png"),
            (2, "Next", 3, 1, "next.png"));

        var result = await service.ExecuteAsync(
            "serial",
            chain,
            CreateMainLayout(),
            CreateStageLayout(),
            positions,
            works);

        Assert.False(result.Success);
        Assert.False(result.IsInterrupted);
        Assert.True(chain.IsCompleted);
        Assert.Equal(1, chain.SuccessCount);
        Assert.Equal(1, chain.FailureCount);
        Assert.Equal(2, adb.Taps.Count(tap => tap == (415, 780)));
        Assert.Contains((130, 50), adb.Taps);
        Assert.Equal(1, adb.Taps.Count(tap => tap == (1674, 710)));
        Assert.Equal(1, log.Entries.Count(entry => entry.Message.Contains("AP消耗 1/2")));
        Assert.Equal(1, log.Entries.Count(entry => entry.Message.Contains("AP消耗 2/2")));
        Assert.Contains("失败作品：Failed", result.Message);
    }

    /// <summary>略过不可用（次数上限）时，应继续处理列表中的下一个 HARD 任务而不是中止。</summary>
    [Fact]
    public async Task ExecuteAsync_SkipUnavailable_ContinuesNextTarget()
    {
        using var temp = new TempDirectory();
        var countLimitPath = Path.Combine(temp.Path, "count_limit.png");
        File.WriteAllBytes(
            countLimitPath,
            ImageCodec.EncodePng(TestImageFactory.CreateBgra(160, 60, 180), 160, 60));

        var screen = TestImageFactory.CreateBgra(1920, 1080, 20);
        TestImageFactory.PasteBlock(screen, 1920, 160, 60, 1590, 680, 180);
        TestImageFactory.PasteStageMenuTitle(screen, 1920);
        var adb = new FakeAdbService(ImageCodec.EncodePng(screen, 1920, 1080));
        var log = new TestLog();
        var workRecognizer = new FakeStageWorkRecognizer();
        workRecognizer.EnqueueFindResults(
            null,
            null,
            new StageWorkMatch("mobile_suit_gundam", 0.92, 734, 445, true));
        var titleRecognizer = new FakeStageTitleRecognizer();
        titleRecognizer.EnqueueResults(
            CreateTitle(3),
            CreateTitle(3),
            CreateTitle(1));

        var stageService = CreateStageService(adb, workRecognizer, titleRecognizer, log);
        var skipService = new StageSkipService(
            new AutomationService(adb, new TemplateMatcher(), log),
            log,
            new StageSkipOptions
            {
                SkipCountLimitTemplatePath = countLimitPath,
                SkipCountLimitThreshold = 0.9,
            });
        var service = WithFixtureSettlement(stageService, skipService, log);
        var plan = new[]
        {
            new ApConsumptionWorkItem
            {
                WorkId = 7,
                Work = "F91",
                HardCount = 3,
                Hard1 = true,
                Hard3 = true,
            },
        };

        var result = await service.ExecuteAsync(
            "serial",
            plan,
            CreateMainLayout(),
            CreateStageLayout(),
            CreatePositions((7, 1000, 400)),
            CreateWorks((7, "F91", 5, 3, "f91.png")));

        Assert.True(result.Success, result.Message);
        Assert.DoesNotContain((790, 730), adb.Taps);
        Assert.Contains((415, 780), adb.Taps);
        Assert.DoesNotContain((1674, 710), adb.Taps);
        Assert.Equal(3, titleRecognizer.CallCount);
    }

    /// <summary>未解锁作品命中暗态选择按钮后，应回到画布并继续处理队列中的下一部作品。</summary>
    [Fact]
    public async Task ExecuteAsync_WorkSelectClosed_ContinuesNextWork()
    {
        using var temp = new TempDirectory();
        var selectPath = Path.Combine(temp.Path, "select.png");
        var closedPath = Path.Combine(temp.Path, "select_close.png");
        File.WriteAllBytes(selectPath, CreateSolidPng(30, 20, 220));
        File.WriteAllBytes(closedPath, CreateSolidPng(30, 20, 180));

        var closedScreen = TestImageFactory.CreateBgra(1920, 1080, 20);
        TestImageFactory.PasteBlock(closedScreen, 1920, 1200, 600, 360, 180, 80);
        TestImageFactory.PasteBlock(closedScreen, 1920, 30, 20, 1650, 880, 180);
        var enabledScreen = TestImageFactory.CreateBgra(1920, 1080, 20);
        TestImageFactory.PasteBlock(enabledScreen, 1920, 1200, 600, 360, 180, 80);
        TestImageFactory.PasteBlock(enabledScreen, 1920, 30, 20, 1650, 880, 220);
        var blankPng = CreateStageMenuPng();
        var closedPng = ImageCodec.EncodePng(closedScreen, 1920, 1080);
        var adb = new FakeAdbService(blankPng);
        var enabledPng = ImageCodec.EncodePng(enabledScreen, 1920, 1080);
        // 每次作品点击前后均提供不同画面，验证详情页切换后才接受按钮状态。
        // 第二部作品先检查暗态模板、再检查可用模板，均使用可用按钮画面。
        adb.EnqueueScreenshots(blankPng, closedPng, closedPng, TestImageFactory.StageFrame(), blankPng, enabledPng, enabledPng, enabledPng);

        var log = new TestLog();
        var workRecognizer = new FakeStageWorkRecognizer();
        workRecognizer.EnqueueFindResults(
            null,
            null,
            new StageWorkMatch("mobile_suit_gundam", 0.92, 734, 445, true));
        var titleRecognizer = new FakeStageTitleRecognizer();
        titleRecognizer.EnqueueResults(CreateTitle(1), CreateTitle(1));
        var stageService = CreateStageService(
            adb,
            workRecognizer,
            titleRecognizer,
            log,
            CreateNavigationOptions(selectPath, closedPath));
        var skipService = new StageSkipService(
            new AutomationService(adb, new TemplateMatcher(), log),
            log,
            new StageSkipOptions { SkipDialogWaitMs = 0, SettleAfterOkMs = 0, SkipResultTimeoutMs = 0 });
        var service = WithFixtureSettlement(stageService, skipService, log);

        var result = await service.ExecuteAsync(
            "serial",
            new[]
            {
                new ApConsumptionWorkItem { WorkId = 1, Work = "Locked", HardCount = 1, Hard1 = true },
                new ApConsumptionWorkItem { WorkId = 2, Work = "Unlocked", HardCount = 1, Hard1 = true },
            },
            CreateMainLayout(),
            CreateStageLayout(),
            CreatePositions((1, 1000, 400), (2, 4000, 500)),
            CreateWorks((1, "Locked", 3, 1, "locked.png"), (2, "Unlocked", 3, 1, "unlocked.png")));

        Assert.True(result.Success, result.Message);
        Assert.Contains((130, 50), adb.Taps);
        Assert.Contains((1665, 890), adb.Taps);
        Assert.Equal(1, adb.Taps.Count(tap => tap == (1674, 710)));
    }

    /// <summary>当前作品停在未通过普通关时，应返回画布并继续后续作品，不能触发主界面恢复。</summary>
    [Fact]
    public async Task ExecuteAsync_UnconfirmedNormalStage_ReturnsCanvasAndContinuesNextWork()
    {
        var adb = new FakeAdbService(CreateStageMenuPng());
        var menu = CreateStageMenuPng();
        var canvas = TestImageFactory.StageFrame();
        adb.ScreenshotProvider = () => adb.Taps.Contains((130, 50)) ? canvas : menu;
        var log = new TestLog();
        var nodeRecognizer = new FakeStageNodeRecognizer();
        nodeRecognizer.EnqueueResults(
            new StageNodeRecognition(413, 838, WorkStageKind.Normal, 2, WorkStageNodeState.Incomplete,
                null, "当前选中 NORMAL 2，状态未通过"),
            new StageNodeRecognition(415, 780, WorkStageKind.Hard, 1, WorkStageNodeState.Completed,
                new WorkStagePosition(WorkStageKind.Hard, 1, 6), "当前选中 HARD 1，状态已通过"),
            new StageNodeRecognition(415, 780, WorkStageKind.Hard, 1, WorkStageNodeState.Completed,
                new WorkStagePosition(WorkStageKind.Hard, 1, 6), "当前选中 HARD 1，状态已通过"),
            new StageNodeRecognition(415, 780, WorkStageKind.Hard, 1, WorkStageNodeState.Completed,
                new WorkStagePosition(WorkStageKind.Hard, 1, 6), "当前选中 HARD 1，状态已通过"));
        var workRecognizer = new FakeStageWorkRecognizer();
        workRecognizer.EnqueueFindResults(
            null,
            null,
            new StageWorkMatch("mobile_suit_gundam", 0.92, 734, 445, true));
        var stageService = CreateStageService(
            adb,
            workRecognizer,
            new FakeStageTitleRecognizer(),
            log,
            CreateNavigationOptions(titleNodeFallbackWaitMs: 0),
            nodeRecognizer);
        var skipService = new StageSkipService(
            new AutomationService(adb, new TemplateMatcher(), log),
            log,
            new StageSkipOptions { SkipDialogWaitMs = 0, SettleAfterOkMs = 0, SkipResultTimeoutMs = 0 });
        var service = WithFixtureSettlement(stageService, skipService, log);

        var result = await service.ExecuteAsync(
            "serial",
            new[]
            {
                new ApConsumptionWorkItem { WorkId = 1, Work = "Normal", HardCount = 1, Hard1 = true },
                new ApConsumptionWorkItem { WorkId = 2, Work = "Next", HardCount = 1, Hard1 = true },
            },
            CreateMainLayout(),
            CreateStageLayout(),
            CreatePositions((1, 1000, 400), (2, 2500, 400)),
            CreateWorks((1, "Normal", 5, 1, "normal.png"), (2, "Next", 5, 1, "next.png")));

        Assert.True(result.Success, result.Message);
        Assert.Contains((130, 50), adb.Taps);
        Assert.Contains(log.Entries, entry => entry.Message.Contains("普通关尚未通关"));
    }

    /// <summary>只有 1 个 HARD 关卡时，应直接略过，不点击五槽位。</summary>
    [Fact]
    public async Task ExecuteAsync_SingleHardWork_SkipsWithoutSlotTap()
    {
        var adb = new FakeAdbService(CreateStageMenuPng());
        var log = new TestLog();
        var workRecognizer = new FakeStageWorkRecognizer();
        workRecognizer.EnqueueFindResults(
            null,
            null,
            new StageWorkMatch("mobile_suit_gundam", 0.92, 734, 445, true));
        var titleRecognizer = new FakeStageTitleRecognizer();
        titleRecognizer.EnqueueResults(CreateTitle(1), CreateTitle(1));

        var stageService = CreateStageService(adb, workRecognizer, titleRecognizer, log);
        var skipService = new StageSkipService(
            new AutomationService(adb, new TemplateMatcher(), log),
            log,
            new StageSkipOptions
            {
                SkipDialogWaitMs = 0,
                SettleAfterOkMs = 0,
                SkipResultTimeoutMs = 0,
            });
        var service = WithFixtureSettlement(stageService, skipService, log);
        var plan = new[]
        {
            new ApConsumptionWorkItem
            {
                WorkId = 7,
                Work = "Hathaway",
                HardCount = 1,
                Hard1 = true,
            },
        };

        var result = await service.ExecuteAsync(
            "serial",
            plan,
            CreateMainLayout(),
            CreateStageLayout(),
            CreatePositions((7, 1000, 400)),
            CreateWorks((7, "Hathaway", 3, 1, "hathaway.png")));

        Assert.True(result.Success, result.Message);
        Assert.Contains((1674, 710), adb.Taps);
        Assert.DoesNotContain((415, 780), adb.Taps);
    }

    /// <summary>AP 不足时应关闭回复AP弹窗、取消略过窗口并结束消耗AP任务。</summary>
    [Fact]
    public async Task ExecuteAsync_ApInsufficient_CompletesWithoutInterruptingQueue()
    {
        using var temp = new TempDirectory();
        var recoveryPath = Path.Combine(temp.Path, "ap_recovery_close.png");
        File.WriteAllBytes(
            recoveryPath,
            ImageCodec.EncodePng(TestImageFactory.CreateBgra(110, 70, 150), 110, 70));

        var screen = TestImageFactory.CreateBgra(1920, 1080, 20);
        TestImageFactory.PasteBlock(screen, 1920, 110, 70, 910, 960, 150);
        var promptPath = ConfigService.ResolvePath("resources/templates/stage/skip/ap_recovery_title.png");
        var prompt = ImageCodec.DecodePng(File.ReadAllBytes(promptPath));
        // 回放同帧 AP 文字证据，关闭按钮本身不再代表 AP 不足。
        for (var row = 0; row < prompt.Height; row++)
            Buffer.BlockCopy(prompt.Bgra, row * prompt.Width * 4, screen, ((200 + row) * 1920 + 800) * 4, prompt.Width * 4);
        TestImageFactory.PasteStageMenuTitle(screen, 1920);
        var adb = new FakeAdbService(ImageCodec.EncodePng(screen, 1920, 1080));
        var log = new TestLog();
        var workRecognizer = new FakeStageWorkRecognizer();
        workRecognizer.EnqueueFindResults(
            null,
            null,
            new StageWorkMatch("mobile_suit_gundam", 0.92, 734, 445, true));
        var titleRecognizer = new FakeStageTitleRecognizer();
        titleRecognizer.EnqueueResults(CreateTitle(3), CreateTitle(3));

        var stageService = CreateStageService(adb, workRecognizer, titleRecognizer, log);
        var skipService = new StageSkipService(
            new AutomationService(adb, new TemplateMatcher(), log),
            log,
            new StageSkipOptions
            {
                SkipDialogWaitMs = 0,
                ApRecoverySettleMs = 0,
                SkipResultTimeoutMs = 2000,
                SkipResultThreshold = 0.9,
                ApRecoveryPromptTemplatePath = promptPath,
                ApRecoveryCloseTemplatePath = recoveryPath,
            });
        var service = WithFixtureSettlement(stageService, skipService, log);
        var plan = new[]
        {
            new ApConsumptionWorkItem
            {
                WorkId = 7,
                Work = "F91",
                HardCount = 3,
                Hard1 = true,
                Hard3 = true,
            },
        };

        var result = await service.ExecuteAsync(
            "serial",
            plan,
            CreateMainLayout(),
            CreateStageLayout(),
            CreatePositions((7, 1000, 400)),
            CreateWorks((7, "F91", 5, 3, "f91.png")));

        Assert.True(result.Success);
        Assert.Contains("AP不足", result.Message);
        Assert.Contains("成功 0，失败 0，未执行 1", result.Message);
        Assert.False(result.IsInterrupted);
        Assert.DoesNotContain((790, 730), adb.Taps);
        Assert.Contains((770, 850), adb.Taps);
        Assert.DoesNotContain((415, 780), adb.Taps);
        Assert.Equal(2, titleRecognizer.CallCount);
    }

    // 这些导航夹具只画关卡和结算按钮。逐帧数字预算由 StageSkipBudgetTests 使用实际游戏字形验证。
    private static ApConsumptionService WithFixtureSettlement(StageService stages, StageSkipService skip, TestLog log) =>
        new(stages, (serial, layout, ct) => skip.SkipCurrentAsync(serial, layout, ct), log);

    private static StageService CreateStageService(
        FakeAdbService adb,
        FakeStageWorkRecognizer workRecognizer,
        FakeStageTitleRecognizer titleRecognizer,
        TestLog log,
        StageNavigationOptions? navigationOptions = null,
        IStageNodeRecognizer? nodeRecognizer = null)
    {
        var automation = new AutomationService(adb, new TemplateMatcher(), log);
        var options = navigationOptions ?? CreateNavigationOptions();
        return new StageService(automation, workRecognizer, log, options, titleRecognizer, nodeRecognizer);
    }

    /// <summary>创建关闭真实等待时间的导航参数，可选开启右下角选择按钮识别。</summary>
    private static StageNavigationOptions CreateNavigationOptions(
        string workSelectTemplatePath = "",
        string workSelectClosedTemplatePath = "",
        int titleNodeFallbackWaitMs = 100)
        => new()
        {
            SwipeSettleMs = 0,
            PageSettleMs = 0,
            TitleWaitTimeoutMs = 100,
            TitlePollIntervalMs = 10,
            TitleNodeFallbackWaitMs = titleNodeFallbackWaitMs,
            ResetSearchMaxSwipes = 2,
            ResetBoundarySwipeStartX = 120,
            ResetBoundarySwipeEndX = 1800,
            ResetAnchorThreshold = 0.85,
            SwipeCanvasDelta = 1500,
            WorkSelectTemplatePath = workSelectTemplatePath,
            WorkSelectClosedTemplatePath = workSelectClosedTemplatePath,
            WorkSelectThreshold = 0.9,
            WorkSelectWaitTimeoutMs = 100,
            WorkSelectPollIntervalMs = 10,
        };

    private static StageTitleMatch CreateTitle(int hardIndex)
        => new(hardIndex, 0.95, 1450, 130, new Roi(1440, 120, 300, 40));

    /// <summary>提供已确认的关卡菜单初始画面，不跳过实际的入口识别。</summary>
    private static byte[] CreateStageMenuPng()
        => TestImageFactory.CreateStageMenuPng();

    /// <summary>创建单色模板，用于验证右下角选择按钮状态识别。</summary>
    private static byte[] CreateSolidPng(int width, int height, byte value)
        => ImageCodec.EncodePng(TestImageFactory.CreateBgra(width, height, value), width, height);

    private static UiLayout CreateMainLayout() => new()
    {
        Anchors = new List<UiAnchor>
        {
            new() { Name = "navStage", X = 900, Y = 900, Width = 200, Height = 100 },
        },
    };

    private static UiLayout CreateStageLayout() => new()
    {
        Anchors = new List<UiAnchor>
        {
            new() { Name = "mainStage", X = 100, Y = 700, Width = 600, Height = 100 },
            new() { Name = "workSelect", X = 1600, Y = 850, Width = 150, Height = 100 },
            new() { Name = "stageBack", X = 80, Y = 20, Width = 100, Height = 60 },
            new() { Name = "stageTitle", X = 1000, Y = 70, Width = 900, Height = 120 },
            new() { Name = "stageSkip", X = 1594, Y = 678, Width = 160, Height = 64 },
            new() { Name = "skipDialogCancel", X = 710, Y = 820, Width = 120, Height = 60 },
            new() { Name = "skipDialogExecute", X = 1090, Y = 820, Width = 120, Height = 60 },
            new() { Name = "skipResultTitle", X = 820, Y = 30, Width = 330, Height = 80 },
            new() { Name = "skipResultOk", X = 1640, Y = 960, Width = 72, Height = 56 },
            new() { Name = "skipCountLimit", X = 1590, Y = 680, Width = 160, Height = 60 },
            new() { Name = "apRecoveryClose", X = 910, Y = 960, Width = 110, Height = 70 },
            new() { Name = "fiveHardStage1", X = 18, Y = 756, Width = 40, Height = 40 },
            new() { Name = "stageSlot1", X = 0, Y = 740, Width = 110, Height = 75 },
            new() { Name = "stageSlot2", X = 150, Y = 680, Width = 140, Height = 85 },
            new() { Name = "stageSlot3", X = 340, Y = 740, Width = 150, Height = 80 },
            new() { Name = "stageSlot4", X = 530, Y = 680, Width = 140, Height = 85 },
            new() { Name = "stageSlot5", X = 760, Y = 690, Width = 60, Height = 80 },
        },
    };

    private static StageWorkPositionsData CreatePositions(params (int Id, int X, int Y)[] values)
    {
        var data = new StageWorkPositionsData();
        foreach (var value in values)
        {
            data.Positions.Add(new StageWorkPosition
            {
                Id = value.Id,
                CanvasX = value.X,
                CanvasY = value.Y,
                Verified = true,
            });
        }

        return data;
    }

    private static IReadOnlyList<HardStageEntry> CreateWorks(
        params (int Id, string Name, int NormalCount, int HardCount, string Screenshot)[] values)
        => values.Select(value => new HardStageEntry
        {
            Id = value.Id,
            Work = value.Name,
            NormalCount = value.NormalCount,
            HardCount = value.HardCount,
            Screenshot = value.Screenshot,
        }).ToList();

    /// <summary>测试用临时目录，自动清理。</summary>
    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ggea-ap-tests-" + Guid.NewGuid().ToString("N"));

        public TempDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // 清理失败不影响测试结论
            }
        }
    }
}
