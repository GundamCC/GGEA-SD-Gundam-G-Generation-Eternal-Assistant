using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Device;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>队列只以重新识别到的进度判断完成，防止一场战斗后错误宣告整部作品完成。</summary>
public sealed class AutoProgressRunnerTests
{
    private static readonly HardStageEntry Work = new() { Id = 1, Work = "测试作品", NormalCount = 2, HardCount = 1 };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SettlementWithoutStory_RequiresProgressAndKeepsRecoveryBudget(bool advanced)
    {
        var work = new HardStageEntry { NormalCount = 16, HardCount = 1, InferFinalBoss = false };
        StageNodeRecognition Current(int number)
        {
            var kind = number == 17 ? WorkStageKind.Hard : WorkStageKind.Normal;
            var label = number == 17 ? 1 : number;
            Assert.True(WorkStageSequencePlanner.TryGetPosition(work, kind, label, out var position));
            return new(400, 800, kind, label, WorkStageNodeState.Incomplete, position, "测试识别");
        }
        var battles = new List<int>();
        var reports = new List<string>();
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(Current(12)),
            (_, _) => Task.FromResult(!advanced ? Current(12) with { SelectedByNext = true }
                : battles.Count < 6 ? Current(12 + battles.Count)
                : Current(17) with { State = WorkStageNodeState.Cleared }),
            (node, _) =>
            {
                battles.Add(node.Position!.OverallIndex);
                return Task.FromResult(AutoProgressBattleService.ObservedResult(node.Kind == WorkStageKind.Hard
                    ? SortieFlowResult.ProgressStageCompleted : SortieFlowResult.ProgressVerifyStage)!);
            }) { ProgressTimeoutMs = 500 };
        var result = await runner.RunAsync([work], reports.Add, default);
        Assert.Equal(advanced, result.Completed);
        Assert.Equal(advanced ? 6 : 0, result.CompletedStages);
        Assert.Equal(Enumerable.Range(12, advanced ? 6 : 1), battles);
        Assert.DoesNotContain(reports, report => report.Contains("恢复当前作品"));
        if (!advanced) Assert.Contains("避免重复消耗 AP", result.Message);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AfterInput_VerifyOriginalBeforeCountingOrSendingAnotherSortie(bool reopen, bool passed)
    {
        var calls = 0;
        var last = Node(WorkStageKind.Hard, 1);
        var same = last with { SelectedByNext = true };
        var next = passed ? last with { State = WorkStageNodeState.Completed } : same;
        var opened = 0;
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(++opened == 1 ? last : next),
            (_, _) => Task.FromResult(next), (_, _) =>
            {
                Assert.Equal(1, ++calls);
                return Task.FromResult(AutoProgressBattleService.ObservedResult(reopen
                    ? SortieFlowResult.ProgressResumeWork : SortieFlowResult.ProgressResumeStage)!);
            }) { ProgressTimeoutMs = 500 };
        var result = await runner.RunAsync([Work], _ => { }, default);
        Assert.Equal(passed, result.Completed);
        Assert.Equal(passed ? 1 : 0, result.CompletedStages);
        Assert.Equal(1, calls);
        Assert.Equal(reopen ? 2 : 1, opened);
        if (!passed) Assert.Contains("避免重复消耗 AP", result.Message);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task AfterInput_OnlyAdjacentSelectionCreditsPendingSortie(int original, bool adjacent)
    {
        var start = Node(original == Work.NormalCount ? WorkStageKind.Boss : WorkStageKind.Normal, original);
        var end = Node(WorkStageKind.Hard, 1, WorkStageNodeState.Completed);
        var calls = 0;
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(start),
            (_, _) => Task.FromResult(end), (_, _) =>
            {
                Assert.Equal(1, ++calls);
                return Task.FromResult(AutoProgressBattleService.ObservedResult(SortieFlowResult.ProgressResumeStage)!);
            }) { ProgressTimeoutMs = 500 };
        var result = await runner.RunAsync([Work], _ => { }, default);
        Assert.Equal(adjacent, result.Completed);
        Assert.Equal(adjacent ? 1 : 0, result.CompletedStages);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task GameExit_OnlyCreditsConfirmedStages()
    {
        var attempts = 0;
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(Node(WorkStageKind.Normal, 1)),
            (_, _) => Task.FromResult(Node(WorkStageKind.Boss, 2)),
            (_, _) => ++attempts == 1 ? Task.FromResult(new AutoProgressBattleResult(true, "结算"))
                : throw new GameProcessExitedException("游戏已退出"));
        var result = await runner.RunAsync([Work], _ => { }, default);
        Assert.False(result.Completed);
        Assert.Equal(1, result.CompletedStages);
        Assert.Equal(0, result.CompletedWorks);
        Assert.Equal(2, attempts);
        Assert.Equal("游戏已退出", result.Message);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ExpertTail_OnlyOptedInAndUnlockedCanFight(bool includeExpert, bool locked)
    {
        var work = new HardStageEntry { NormalCount = 16, HardCount = 4, HasExpert = true }.ForProgress(includeExpert);
        var selected = new StageNodeRecognition(790, 668, WorkStageKind.Expert, 1,
            locked ? WorkStageNodeState.Locked : WorkStageNodeState.Incomplete, new(WorkStageKind.Expert, 1, 21), "EXPERT");
        var battles = new List<WorkStageKind>();
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(selected),
            (_, _) => Task.FromResult(selected with { State = WorkStageNodeState.Completed }),
            (node, _) =>
            {
                battles.Add(node.Kind);
                return Task.FromResult(new AutoProgressBattleResult(true, "结算"));
            });
        var result = await runner.RunAsync([work], _ => { }, default);
        Assert.Equal(includeExpert && !locked, result.Completed);
        if (result.Completed) Assert.Equal(WorkStageKind.Expert, Assert.Single(battles));
        else Assert.Empty(battles);
        if (locked) Assert.Contains("COMPLETE", result.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpertTail_OnlyConfirmedExpertCanFinishAfterHardFour(bool locked)
    {
        var work = new HardStageEntry { NormalCount = 16, HardCount = 4, HasExpert = true }.ForProgress(true);
        var hard = new StageNodeRecognition(600, 668, WorkStageKind.Hard, 4,
            WorkStageNodeState.Incomplete, new(WorkStageKind.Hard, 4, 20), "HARD");
        var expert = new StageNodeRecognition(790, 728, WorkStageKind.Expert, 1,
            WorkStageNodeState.Incomplete, new(WorkStageKind.Expert, 1, 21), "EXPERT");
        var steps = new Queue<StageNodeRecognition>([
            hard with { State = WorkStageNodeState.Completed, NextExpertLocked = locked },
            expert, expert with { State = WorkStageNodeState.Cleared }]);
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(hard), (_, _) => Task.FromResult(steps.Dequeue()),
            (_, _) => Task.FromResult(new AutoProgressBattleResult(true, "结算")));
        var result = await runner.RunAsync([work], _ => { }, default);
        Assert.Equal(!locked, result.Completed);
        Assert.Equal(locked ? 1 : 2, result.CompletedStages);
        Assert.Equal(locked ? 2 : 0, steps.Count);
        if (locked) Assert.Contains("COMPLETE", result.Message);
    }

    [Fact]
    public async Task ExpertTail_MissingSelectionDoesNotStartBattle()
    {
        var work = new HardStageEntry { NormalNumberLimit = 16, HardCount = 4, HasExpert = true };
        var sorties = 0;
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(StageNodeRecognition.Unidentified),
            (_, _) => Task.FromResult(StageNodeRecognition.Unidentified), (_, _) =>
            {
                sorties++;
                return Task.FromResult(new AutoProgressBattleResult(false, "缺号不应出击"));
            }) { ProgressTimeoutMs = 0 };

        var result = await runner.RunAsync([work], _ => { }, default);

        Assert.False(result.Completed);
        Assert.Contains("等待关卡推进超时", result.Message);
        Assert.Equal(0, sorties);
    }

    [Fact]
    public async Task ExpertTail_ConfirmedHardFinishesWithoutReportingLimitAsTotal()
    {
        var work = new HardStageEntry { Work = "Reconguista in G", NormalNumberLimit = 16, HardCount = 4, HasExpert = true };
        Assert.True(WorkStageSequencePlanner.TryGetPosition(work, WorkStageKind.Hard, 4, out var final));
        StageNodeRecognition LastHard(WorkStageNodeState state) =>
            new(600, 668, WorkStageKind.Hard, 4, state, final, "最终 HARD");
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(LastHard(WorkStageNodeState.Incomplete)),
            (_, _) => Task.FromResult(LastHard(WorkStageNodeState.Completed)),
            (_, _) => Task.FromResult(new AutoProgressBattleResult(true, "结算")));
        var logs = new List<string>();

        var result = await runner.RunAsync([work], logs.Add, default);

        Assert.True(result.Completed, result.Message);
        Assert.Equal(1, result.CompletedStages);
        Assert.Contains(logs, line => line.Contains("4，准备出击。"));
        Assert.DoesNotContain(logs, line => line.Contains("/20"));
    }

    /// <summary>ZZ 挑战从 NORMAL 2 打到 12，读 13 时中断。仅前十场已有可核实的推进证据。</summary>
    [Fact]
    public async Task ChallengeReadFailureKeepsConfirmedBattlesButNotLastSettlement()
    {
        var work = new HardStageEntry { Id = 3, Work = "Mobile Suit Gundam ZZ", NormalCount = 18, HardCount = 3 };
        const string failure = "未确认挑战关卡编号或选中状态，已停止出击。";
        var battles = new List<int>();
        int number = 2;
        Task<StageNodeRecognition> Read(HardStageEntry _, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (number == 13) throw new InvalidOperationException(failure);
            var position = new WorkStagePosition(WorkStageKind.Normal, number, number);
            return Task.FromResult(new StageNodeRecognition(400, 800, WorkStageKind.Normal, number++,
                WorkStageNodeState.Incomplete, position, "本关未通过"));
        }
        var runner = new AutoProgressRunner(Read, Read, (node, _) =>
        {
            battles.Add(node.Number!.Value);
            return Task.FromResult(new AutoProgressBattleResult(true, "结算"));
        });

        var result = await runner.RunAsync([work], _ => { }, default);

        Assert.Equal(Enumerable.Range(2, 11), battles);
        Assert.Equal(new AutoProgressResult(false, 0, 10, failure), result);
    }

    [Fact]
    public async Task RecoveryThenTimeoutCreditsPreviousStageOnlyOnceAndResetsForNewRun()
    {
        var attempts = 0;
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(Node(WorkStageKind.Normal, 1)),
            (_, _) => Task.FromResult(Node(WorkStageKind.Boss, 2)),
            (_, _) => (++attempts) switch
            {
                1 => Task.FromResult(new AutoProgressBattleResult(true, "结算")),
                2 => Task.FromResult(new AutoProgressBattleResult(false, "恢复", ResumeRequested: true)),
                _ => Task.FromException<AutoProgressBattleResult>(new TimeoutException("出击超时"))
            });

        var result = await runner.RunAsync([Work], _ => { }, default);
        Assert.Equal(3, attempts);
        Assert.Equal(new AutoProgressResult(false, 0, 1, "出击超时"), result);
        Assert.Equal(new AutoProgressResult(false, 0, 0, "出击超时"), await runner.RunAsync([Work], _ => { }, default));
    }

    [Fact]
    public async Task ConnectionErrorStillPropagatesToQueueRecovery()
    {
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(Node(WorkStageKind.Normal, 1)),
            (_, _) => throw new ConnectionErrorException(),
            (_, _) => Task.FromResult(new AutoProgressBattleResult(true, "结算")));
        await Assert.ThrowsAsync<ConnectionErrorException>(() => runner.RunAsync([Work], _ => { }, default));
    }

    [Fact]
    public async Task PassedNodeWaitsThroughUnreadableFrameThenContinues()
    {
        var next = Node(WorkStageKind.Boss, 2);
        var frames = new Queue<StageNodeRecognition>([StageNodeRecognition.Unidentified, next]);
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(Node(WorkStageKind.Normal, 1, WorkStageNodeState.Completed)),
            (_, _) => Task.FromResult(frames.Dequeue()), (node, _) =>
            {
                Assert.Equal(next, node);
                return Task.FromResult(new AutoProgressBattleResult(false, "已进入下一关"));
            });
        Assert.Equal("已进入下一关", (await runner.RunAsync([Work], _ => { }, default)).Message);
        Assert.Empty(frames);
    }

    /// <summary>历史关卡由游戏自动推进；战后缺号不触发总览恢复或停止，仍须真实入口与最终完成证据。</summary>
    [Fact]
    public async Task Run_HistoryUnknownAfterBattle_FollowsCurrentSelection()
    {
        var battles = new List<StageNodeRecognition>();
        var nodes = new Queue<StageNodeRecognition>([
            Node(WorkStageKind.Normal, 1), StageNodeRecognition.Unidentified,
            Node(WorkStageKind.Hard, 1, WorkStageNodeState.Completed)]);
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(nodes.Dequeue()),
            (_, _) => Task.FromResult(nodes.Dequeue()), (node, _) =>
            {
                battles.Add(node);
                return Task.FromResult(new AutoProgressBattleResult(true, "settled"));
            }, restoreWork: (_, _) => throw new InvalidOperationException("缺号不能触发总览恢复"));
        var result = await runner.RunAsync([Work], _ => { }, default);
        Assert.True(result.Completed);
        Assert.Equal(1, result.CompletedStages);
        Assert.Single(battles);
    }

    /// <summary>首次进入已知编号但状态不明，后续丢帧也不能改为无编号出击。</summary>
    [Fact]
    public async Task EntryStateUnknown_DoesNotAuthorizeSortieOnLostNumber()
    {
        long now = 0;
        var runner = new AutoProgressRunner((_, _) =>
        {
            now = 45_000;
            return Task.FromResult(Node(WorkStageKind.Normal, 1, WorkStageNodeState.Unknown));
        }, (_, _) =>
        {
            now = 45_100;
            return Task.FromResult(StageNodeRecognition.Unidentified);
        }, (_, _) => throw new InvalidOperationException("未知台座不应出击"))
        { ActiveTickCount = () => now, ProgressTimeoutMs = 100 };
        var result = await runner.RunAsync([Work], _ => { }, default);
        Assert.False(result.Completed);
        Assert.Equal(45_100, now);
        Assert.Contains("等待关卡推进超时", result.Message);
    }

    /// <summary>IGLOO 读到 NORMAL 4 的编号却读不出台座。一次慢读取已耗尽预算时，不再发起下一轮。</summary>
    [Fact]
    public async Task HistoryUnknownStateAfterBattle_TimesOutOnSlowReadWithoutAnotherSortie()
    {
        var work = new HardStageEntry
        {
            Work = "Mobile Suit Gundam MS IGLOO", NormalCount = 7, HardCount = 0, InferFinalBoss = false
        };
        var three = new StageNodeRecognition(400, 565, WorkStageKind.Normal, 3, WorkStageNodeState.Incomplete,
            new(WorkStageKind.Normal, 3, 3), "NORMAL 3");
        var four = three with { Number = 4, Position = new(WorkStageKind.Normal, 4, 4), State = WorkStageNodeState.Unknown };
        long now = 0;
        var reads = 0;
        var battles = new List<StageNodeRecognition>();
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(three), (_, _) =>
        {
            Assert.Equal(1, ++reads);
            now += GameTiming.RecognitionTimeoutMs;
            return Task.FromResult(four);
        }, (node, _) =>
        {
            battles.Add(node);
            return Task.FromResult(new AutoProgressBattleResult(true, "结算"));
        }) { ActiveTickCount = () => now };

        var result = await runner.RunAsync([work], _ => { }, default);

        Assert.False(result.Completed);
        Assert.Equal((0, 0), (result.CompletedWorks, result.CompletedStages));
        Assert.Equal(three, Assert.Single(battles));
        Assert.Contains("MS IGLOO", result.Message);
        Assert.Contains("等待关卡推进超时", result.Message);
        Assert.Contains("NEXT", result.Message);
        Assert.Contains("NORMAL 4，状态 未知", result.Message);
    }

    /// <summary>战后旧节点、通过标记和缺号交替出现，共用一次等待；同一场结算只核销一次。</summary>
    [Fact]
    public async Task WaitingForNext_ChangingObservationsCannotRestartDeadline()
    {
        var one = Node(WorkStageKind.Normal, 1);
        var passed = one with { State = WorkStageNodeState.Completed };
        var frames = new Queue<StageNodeRecognition>([one, passed, StageNodeRecognition.Unidentified, passed]);
        long now = 0;
        var battles = 0;
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(one), (_, _) =>
        {
            now = 30_001 - frames.Count;
            return Task.FromResult(frames.Dequeue());
        }, (_, _) =>
        {
            battles++;
            return Task.FromResult(new AutoProgressBattleResult(true, "结算"));
        }) { ActiveTickCount = () => now, ProgressTimeoutMs = 30_000 };

        var result = await runner.RunAsync([Work], _ => { }, default);

        Assert.Empty(frames);
        Assert.False(result.Completed);
        Assert.Equal(1, battles);
        Assert.Equal(1, result.CompletedStages);
        Assert.Contains("等待关卡推进超时", result.Message);
        Assert.Contains("NORMAL 1，状态 已通过", result.Message);
    }

    /// <summary>短暂未知后仅一次读到可出击的新关。下一场结算应得到独立预算，不沿用上一场期限。</summary>
    [Fact]
    public async Task TransientUnknown_ConfirmedAdvanceGivesNextSettlementItsOwnDeadline()
    {
        var one = Node(WorkStageKind.Normal, 1);
        var two = Node(WorkStageKind.Boss, 2);
        var final = Node(WorkStageKind.Hard, 1, WorkStageNodeState.Completed);
        var frames = new Queue<(long At, StageNodeRecognition Node)>([
            (19_999, two with { State = WorkStageNodeState.Unknown }), (20_000, two),
            (39_999, StageNodeRecognition.Unidentified), (40_000, final)]);
        var battles = new List<StageNodeRecognition>();
        long now = 0;
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(one), (_, _) =>
        {
            var frame = frames.Dequeue();
            now = frame.At;
            return Task.FromResult(frame.Node);
        }, (node, _) =>
        {
            battles.Add(node);
            return Task.FromResult(new AutoProgressBattleResult(true, "结算"));
        }) { ActiveTickCount = () => now, ProgressTimeoutMs = 20_000 };

        var result = await runner.RunAsync([Work], _ => { }, default);

        Assert.True(result.Completed);
        Assert.Equal(2, result.CompletedStages);
        Assert.Equal(new[] { one, two }, battles);
        Assert.Empty(frames);
    }

    /// <summary>已通过状态可独立于编号存在，历史终点以总览 100% 收口；未达 100% 不能冒充完成或重打。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_HistoryPassedWithoutNumber_ConfirmsOverview(bool complete)
    {
        var passed = StageNodeRecognition.Unidentified with { State = WorkStageNodeState.Completed };
        var confirmations = 0;
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(passed),
            (_, _) => Task.FromResult(Node(WorkStageKind.Hard, 1, WorkStageNodeState.Completed)), (_, _) => throw new InvalidOperationException("不得重打已通过关卡"),
            restoreWork: (_, _) => { confirmations++; return Task.FromResult(complete); });
        var result = await runner.RunAsync([Work], _ => { }, default);
        Assert.True(result.Completed);
        Assert.Equal(1, result.CompletedWorks);
        Assert.Equal(0, result.CompletedStages);
        Assert.Equal(1, confirmations);
    }

    /// <summary>恢复后保留前一场计数及当前作品，按真实节点继续；恢复本身既不计通关也不切换作品。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_RecoveryPreservesQueueAndCompletedStages(bool navigate)
    {
        var nodes = new Queue<StageNodeRecognition>(new[] { Node(WorkStageKind.Normal, 1),
            Node(WorkStageKind.Boss, 2), Node(WorkStageKind.Hard, 1), Node(WorkStageKind.Hard, 1, WorkStageNodeState.Completed) });
        var opens = 0;
        var stages = 0;
        var runner = new AutoProgressRunner((_, _) => { opens++; return Task.FromResult(nodes.Dequeue()); },
            (_, _) => Task.FromResult(nodes.Dequeue()), (_, _) =>
            {
                stages++;
                return Task.FromResult(stages == 2
                    ? new AutoProgressBattleResult(false, "恢复", navigate, ResumeRequested: true)
                    : new AutoProgressBattleResult(true, "真实结算"));
            });
        var result = await runner.RunAsync([Work], _ => { }, default);
        Assert.True(result.Completed);
        Assert.Equal(1, result.CompletedWorks);
        Assert.Equal(2, result.CompletedStages);
        Assert.Equal(navigate ? 2 : 1, opens);
        Assert.Equal(3, stages);
        Assert.Empty(nodes);
    }

    /// <summary>同一作品连续请求恢复有界；已经确认的推进在恢复过程中只计一次。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_RecoveryPreservesRetryAndDuplicateBounds(bool duplicate)
    {
        var calls = 0;
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(Node(WorkStageKind.Normal, 1)),
            (_, _) => Task.FromResult(Node(duplicate ? WorkStageKind.Boss : WorkStageKind.Normal, duplicate ? 2 : 1)),
            (_, _) =>
            {
                calls++;
                return Task.FromResult(new AutoProgressBattleResult(duplicate && calls == 1, "恢复",
                    ResumeRequested: !(duplicate && calls == 1)));
            });
        var result = await runner.RunAsync([Work], _ => { }, default);
        Assert.False(result.Completed);
        Assert.Equal(duplicate ? 1 : 0, result.CompletedStages);
        Assert.Equal(duplicate ? 5 : 4, calls);
        Assert.Contains("恢复", result.Message);
    }

    /// <summary>最后一个普通关卡返回奖励包后仍留在原作品，三个 HARD 都推进并确认终点后才切换作品。</summary>
    [Theory]
    [InlineData(20, true)]
    [InlineData(23, false)]
    public async Task Run_LastNormalRewardReturn_KeepsWorkUntilFinalHardConfirmed(int normalCount, bool returnedOutsideWork)
    {
        var work = new HardStageEntry { Id = 20, Work = "普通关卡终点作品", NormalCount = normalCount, HardCount = 3 };
        var next = new HardStageEntry { Id = 21, Work = "下一作品", NormalCount = 1, HardCount = 1 };
        StageNodeRecognition Recognized(HardStageEntry target, WorkStageKind kind, int number,
            WorkStageNodeState state = WorkStageNodeState.Incomplete)
        {
            Assert.True(WorkStageSequencePlanner.TryGetPosition(target.NormalCount, target.SideStories,
                target.HardCount, kind, number, out var position));
            return new(400, 800, kind, number, state, position, "测试识别");
        }
        var nodes = new Queue<StageNodeRecognition>(new[] {
            Recognized(work, WorkStageKind.Boss, normalCount),
            Recognized(work, WorkStageKind.Hard, 1), Recognized(work, WorkStageKind.Hard, 2),
            Recognized(work, WorkStageKind.Hard, 3),
            Recognized(work, WorkStageKind.Hard, 3, WorkStageNodeState.Completed),
            Recognized(next, WorkStageKind.Hard, 1, WorkStageNodeState.Completed) });
        var visits = new List<int>();
        var reads = new List<int>();
        var battles = new List<(WorkStageKind Kind, int? Number)>();
        var reports = new List<string>();
        var runner = new AutoProgressRunner((target, _) => {
            visits.Add(target.Id);
            return Task.FromResult(nodes.Dequeue());
        }, (target, _) => {
            reads.Add(target.Id);
            return Task.FromResult(nodes.Dequeue());
        }, (node, _) => {
            battles.Add((node.Kind, node.Number));
            return Task.FromResult(new AutoProgressBattleResult(true, "已关闭普通关卡奖励包或返回选关页",
                NeedsWorkNavigation: node.Kind == WorkStageKind.Boss && returnedOutsideWork));
        });

        var result = await runner.RunAsync(new[] { work, next }, reports.Add, default);

        Assert.True(result.Completed);
        Assert.Equal(2, result.CompletedWorks);
        Assert.Equal(4, result.CompletedStages);
        Assert.Equal(returnedOutsideWork ? new[] { 20, 20, 21 } : new[] { 20, 21 }, visits);
        Assert.Equal(Enumerable.Repeat(20, returnedOutsideWork ? 3 : 4), reads);
        Assert.Equal(new (WorkStageKind, int?)[] {
            (WorkStageKind.Boss, normalCount), (WorkStageKind.Hard, 1),
            (WorkStageKind.Hard, 2), (WorkStageKind.Hard, 3) }, battles);
        Assert.Contains(reports, message => message.Contains("已确认完成 HARD 3"));
        Assert.Empty(nodes);
    }

    /// <summary>连续普通、BOSS、HARD 均原地读取；最终 HARD 在原页复核后才完成作品，入口只调用一次。</summary>
    [Fact]
    public async Task Run_ConfirmsFinalHardAfterBattle()
    {
        var nodes = new Queue<StageNodeRecognition>(new[] {
            Node(WorkStageKind.Normal, 1), Node(WorkStageKind.Boss, 2),
            Node(WorkStageKind.Hard, 1), Node(WorkStageKind.Hard, 1, WorkStageNodeState.Completed) });
        var calls = 0;
        var opens = 0;
        var reads = 0;
        var reports = new List<string>();
        var runner = new AutoProgressRunner((_, _) => { opens++; return Task.FromResult(nodes.Dequeue()); },
            (_, _) => { reads++; return Task.FromResult(nodes.Dequeue()); },
            (_, _) => { calls++; return Task.FromResult(new AutoProgressBattleResult(true, "完成")); });
        var result = await runner.RunAsync(new[] { Work }, reports.Add, default);
        Assert.True(result.Completed);
        Assert.Equal(1, result.CompletedWorks);
        Assert.Equal(3, result.CompletedStages);
        Assert.Equal(3, calls);
        Assert.Equal(1, opens);
        Assert.Equal(3, reads);
        Assert.Contains(reports, message => message.Contains("已确认完成 HARD 1"));
        Assert.Empty(nodes);
    }

    /// <summary>游戏选中的关卡允许跳号或回到较小编号，不以与上一轮的差值决定能否出击。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_NonConsecutiveSelection_UsesCurrentNode(bool lowerNumber)
    {
        var sequence = new List<StageNodeRecognition>();
        if (lowerNumber) sequence.Add(Node(WorkStageKind.Boss, 2));
        sequence.Add(Node(WorkStageKind.Normal, 1));
        sequence.Add(Node(WorkStageKind.Hard, 1));
        var expected = sequence.Select(node => node.Position).ToArray();
        sequence.Add(Node(WorkStageKind.Hard, 1, WorkStageNodeState.Completed));
        var nodes = new Queue<StageNodeRecognition>(sequence);
        var battles = new List<WorkStagePosition?>();
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(nodes.Dequeue()),
            (_, _) => Task.FromResult(nodes.Dequeue()),
            (node, _) => { battles.Add(node.Position); return Task.FromResult(new AutoProgressBattleResult(true, "完成")); });
        var result = await runner.RunAsync(new[] { Work }, _ => { }, default);
        Assert.True(result.Completed);
        Assert.Equal(expected, battles);
        Assert.Empty(nodes);
    }

    [Fact]
    public async Task PassedNodeWithoutNextWaitsUntilCancelledWithoutSortie()
    {
        var passed = Node(WorkStageKind.Normal, 1, WorkStageNodeState.Completed);
        using var stop = new CancellationTokenSource();
        var reads = 0;
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(passed),
            (_, _) => { if (++reads == 2) stop.Cancel(); return Task.FromResult(passed); },
            (_, _) => throw new InvalidOperationException("等待 NEXT 时不得出击"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync([Work], _ => { }, stop.Token));
        Assert.Equal(2, reads);
    }

    /// <summary>未通关的当前节点继续出击并受作品次数上限约束；已通关或锁定节点不出击。</summary>
    [Theory]


    [InlineData(WorkStageNodeState.Locked, 0)]
    public async Task Run_UnconfirmedProgress_Stops(WorkStageNodeState state, int expectedBattles)
    {
        var calls = 0;
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(Node(WorkStageKind.Normal, 1, state)),
            (_, _) => Task.FromResult(Node(WorkStageKind.Normal, 1, state)),
            (_, _) => { calls++; return Task.FromResult(new AutoProgressBattleResult(true, "完成")); });
        var result = await runner.RunAsync(new[] { Work }, _ => { }, default);
        Assert.False(result.Completed);
        Assert.Equal(expectedBattles, calls);
        Assert.Equal(0, result.CompletedWorks);
    }

    /// <summary>最终 HARD 确认完成后才导航下一个作品；新作品从自己的识别序号重新推进。</summary>
    [Fact]
    public async Task Run_FinalHardComplete_OpensNextWorkInQueueOrder()
    {
        var nextWork = new HardStageEntry { Id = 2, Work = "下一作品", NormalCount = 2, HardCount = 1 };
        var visits = new List<int>();
        var reads = new List<int>();
        var kinds = new List<WorkStageKind>();
        var nodes = new Queue<StageNodeRecognition>(new[] {
            Node(WorkStageKind.Hard, 1), Node(WorkStageKind.Hard, 1, WorkStageNodeState.Completed),
            Node(WorkStageKind.Normal, 1), Node(WorkStageKind.Boss, 2),
            Node(WorkStageKind.Hard, 1), Node(WorkStageKind.Hard, 1, WorkStageNodeState.Completed) });
        var runner = new AutoProgressRunner((work, _) =>
            {
                visits.Add(work.Id);
                return Task.FromResult(nodes.Dequeue());
            }, (work, _) =>
            {
                reads.Add(work.Id);
                return Task.FromResult(nodes.Dequeue());
            }, (node, _) =>
            {
                kinds.Add(node.Kind);
                return Task.FromResult(new AutoProgressBattleResult(true, "完成"));
            });
        var result = await runner.RunAsync(new[] { Work, nextWork }, _ => { }, default);
        Assert.True(result.Completed);
        Assert.Equal(2, result.CompletedWorks);
        Assert.Equal(4, result.CompletedStages);
        Assert.Equal(new[] { 1, 2 }, visits);
        Assert.Equal(new[] { 1, 2, 2, 2 }, reads);
        Assert.Equal(new[] { WorkStageKind.Hard, WorkStageKind.Normal, WorkStageKind.Boss, WorkStageKind.Hard }, kinds);
    }

    /// <summary>本关结算后取消必须先于原页续接或重入，不能再发送下一轮导航。</summary>
    [Fact]
    public async Task Run_CancelAfterSettlement_DoesNotReadOrReopenWork()
    {
        using var cancellation = new CancellationTokenSource();
        var opens = 0;
        var runner = new AutoProgressRunner((_, _) =>
            {
                opens++;
                return Task.FromResult(Node(WorkStageKind.Normal, 1));
            }, (_, _) => throw new InvalidOperationException("取消后不得继续读取"), (_, _) =>
            {
                cancellation.Cancel();
                return Task.FromResult(new AutoProgressBattleResult(true, "结算完成"));
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunAsync([Work], _ => { }, cancellation.Token));
        Assert.Equal(1, opens);
    }

    /// <summary>关卡观察缺失不终止原页接续，实际执行未知节点但不按上一关加一；终点仍须真实确认。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Run_UnidentifiedStageContinuesWithoutInventingNumber(bool unknownAtEntry)
    {
        var nodes = new Queue<StageNodeRecognition>(unknownAtEntry
            ? [StageNodeRecognition.Unidentified, Node(WorkStageKind.Hard, 1, WorkStageNodeState.Completed)]
            : [Node(WorkStageKind.Normal, 1), StageNodeRecognition.Unidentified,
                Node(WorkStageKind.Hard, 1, WorkStageNodeState.Completed)]);
        var battles = new List<StageNodeRecognition>();
        var opens = 0;
        var runner = new AutoProgressRunner((_, _) => { opens++; return Task.FromResult(nodes.Dequeue()); },
            (_, _) => Task.FromResult(nodes.Dequeue()), (node, _) =>
            { battles.Add(node); return Task.FromResult(new AutoProgressBattleResult(true, "实际结算完成")); });
        var result = await runner.RunAsync([Work], _ => { }, default);
        Assert.True(result.Completed);
        Assert.Equal(1, result.CompletedWorks);
        Assert.Equal(unknownAtEntry ? 0 : 1, result.CompletedStages);
        Assert.Single(battles);
        Assert.Equal(unknownAtEntry ? null : (int?)1, battles[0].Number);
        Assert.Equal(1, opens);
        Assert.Empty(nodes);
    }

    /// <summary>未知编号的真实出击失败仍停止；仅有未知战斗次数也不能宣布作品完成或无限刷取。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Run_UnidentifiedStagePreservesFailureAndBound(bool battleFails)
    {
        var battles = 0;
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(StageNodeRecognition.Unidentified),
            (_, _) => Task.FromResult(StageNodeRecognition.Unidentified), (_, _) =>
            { battles++; return Task.FromResult(new AutoProgressBattleResult(!battleFails, "出击入口不可用")); });
        var result = await runner.RunAsync([Work], _ => { }, default);
        Assert.False(result.Completed);
        Assert.Equal(0, result.CompletedWorks);
        Assert.Equal(battleFails ? 1 : 3, battles);
        Assert.Equal(0, result.CompletedStages);
        Assert.Contains(battleFails ? "出击入口不可用" : "战斗次数上限", result.Message);
    }

    /// <summary>最终 HARD 返回后缺少通关证据时，保留未完成状态，不再盲目出击。</summary>
    [Fact]
    public async Task Run_FinalHardWithoutClearEvidenceDoesNotClaimCompletion()
    {
        var battles = 0;
        var reads = 0;
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(Node(WorkStageKind.Hard, 1)),
            (_, _) => Task.FromResult(++reads == 1 ? StageNodeRecognition.Unidentified : Node(WorkStageKind.Hard, 1, WorkStageNodeState.Completed)), (_, _) =>
            { battles++; return Task.FromResult(new AutoProgressBattleResult(true, "实际结算完成")); });
        var result = await runner.RunAsync([Work], _ => { }, default);
        Assert.True(result.Completed);
        Assert.Equal(2, reads);
        Assert.Equal(1, result.CompletedStages);
        Assert.Equal(1, battles);
    }

    [Fact]
    public async Task SameUnclearedStage_OnlyCreditsOnceAfterGameAdvances()
    {
        var one = Node(WorkStageKind.Normal, 1);
        var two = Node(WorkStageKind.Boss, 2);
        var observations = new Queue<StageNodeRecognition>([one, one, two]);
        var battles = new List<StageNodeRecognition>();
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(observations.Dequeue()),
            (_, _) => Task.FromResult(observations.Dequeue()), (node, _) =>
            {
                battles.Add(node);
                return Task.FromResult(new AutoProgressBattleResult(battles.Count < 2, "结束回放"));
            });
        var result = await runner.RunAsync([Work], _ => { }, default);
        Assert.Equal(new[] { one, two }, battles);
        Assert.Equal(1, result.CompletedStages);
        Assert.False(result.Completed);
    }

    [Fact]
    public async Task ConfirmedSameNextAllowsOneRetryWithoutCountingClear()
    {
        var node = Node(WorkStageKind.Normal, 1);
        var battles = 0;
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(node),
            (_, _) => Task.FromResult(node with { SelectedByNext = true }), (_, _) =>
            {
                battles++;
                return Task.FromResult(new AutoProgressBattleResult(true, "结算"));
            });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await runner.RunAsync([Work], _ => { }, timeout.Token);
        Assert.False(result.Completed);
        Assert.Equal(2, battles);
        Assert.Equal(0, result.CompletedStages);
        Assert.Contains("NEXT", result.Message);
    }

    /// <summary>生成与作品配置一致的节点位置，模拟识别器的可信返回值。</summary>
    private static StageNodeRecognition Node(WorkStageKind kind, int number, WorkStageNodeState state = WorkStageNodeState.Incomplete)
    {
        Assert.True(WorkStageSequencePlanner.TryGetPosition(Work.NormalCount, Work.SideStories, Work.HardCount, kind, number, out var position));
        return new(400, 800, kind, number, state, position, "测试识别");
    }
}
