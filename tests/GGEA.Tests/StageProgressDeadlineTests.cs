using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>历史关卡战后可能在旧画面反复读节点。整段复核只用一次等待预算。</summary>
public sealed class StageProgressDeadlineTests
{
    private static readonly HardStageEntry Work = new HardStageEntry
    {
        Id = 11, Work = "Mobile Suit Gundam MS IGLOO", NormalCount = 7, AnotherCount = 8
    }.ForHistoryTab(false);

    private static readonly StageNodeRecognition Seven = new(400, 565, WorkStageKind.Normal, 7,
        WorkStageNodeState.Incomplete, new(WorkStageKind.Normal, 7, 7), "NORMAL 7");

    [Fact]
    public async Task SecondObservation_UsesOnlyRemainingTimeAndStopsBeforeRecovery()
    {
        long now = 0;
        var adb = new FakeAdbService([]) { ReadActiveTick = () => Interlocked.Read(ref now) };
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        var nodes = new FakeStageNodeRecognizer();
        nodes.EnqueueResults(Seven, Seven with { State = WorkStageNodeState.Unknown });
        var observations = 0;
        var battles = 0;
        var stopped = false;
        var reader = new StageProgressReader(automation, nodes, log, new(), async (_, token) =>
        {
            if (++observations == 2)
                Interlocked.Exchange(ref now, GameTiming.RecognitionTimeoutMs - 80);
            if (observations != 3) return;
            // 模拟又一次长时间嵌套读取。若重开完整窗口，只会由外部的测试保护令牌中止。
            Interlocked.Exchange(ref now, GameTiming.RecognitionTimeoutMs);
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { stopped = true; }
        });
        var session = new StageProgressSession("test", reader, (_, _) => Task.CompletedTask, (_, _) =>
        {
            battles++;
            return Task.FromResult(new AutoProgressBattleResult(true, "已结算"));
        });
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await session.RunAsync([Work], _ => { }, guard.Token);

        Assert.True(stopped);
        Assert.False(result.Completed);
        Assert.Contains("等待关卡推进超时", result.Message);
        Assert.Contains("NORMAL 7，状态 未知", result.Message);
        Assert.Equal((1, 3, 2), (battles, observations, nodes.CallCount));
        Assert.Empty(adb.Taps);
    }

    [Fact]
    public async Task PausedDeviceTime_DoesNotConsumeRemainingBudget()
    {
        var runner = AfterSeven(async (_, token) =>
        {
            await Task.Delay(100, token);
            return Seven with { State = WorkStageNodeState.Completed };
        }, () => 0);
        var result = await runner.RunAsync([Work], _ => { }, default);
        Assert.True(result.Completed);
        Assert.Equal(1, result.CompletedStages);
    }

    [Fact]
    public async Task LateRecognition_CannotCreditBattleAfterDeadline()
    {
        long now = 0;
        var runner = AfterSeven((_, _) =>
        {
            now = 100;
            return Task.FromResult(Seven with { State = WorkStageNodeState.Completed });
        }, () => now);
        var result = await runner.RunAsync([Work], _ => { }, default);
        Assert.False(result.Completed);
        Assert.Equal(0, result.CompletedStages);
        Assert.Contains("等待关卡推进超时", result.Message);
    }

    [Fact]
    public async Task UserCancellation_StillPropagatesToQueue()
    {
        using var stop = new CancellationTokenSource();
        var runner = AfterSeven((_, token) =>
        {
            stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(Seven);
        }, () => 0);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync([Work], _ => { }, stop.Token));
    }

    private static AutoProgressRunner AfterSeven(
        Func<HardStageEntry, CancellationToken, Task<StageNodeRecognition>> read, Func<long> ticks) =>
        new((_, _) => Task.FromResult(Seven), read, (_, _) => Task.FromResult(new AutoProgressBattleResult(true, "已结算")))
        { ActiveTickCount = ticks, ProgressTimeoutMs = 40 };
}
