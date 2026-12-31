using GGEA.App.Tasks;

namespace GGEA.Tests;

public sealed class AutoFarmRunnerTests
{
    [Fact]
    public async Task ThreeRounds_StartOnceAndExitOnlyOnLastSettlement()
    {
        var calls = new List<string>();
        var result = await AutoFarmRunner.RunAsync(3,
            _ => { calls.Add("start"); return Task.FromResult(true); },
            (more, _) => { calls.Add($"first:{more}"); return Task.FromResult(SortieFlowResult.RoundCompleted); },
            (more, _) => { calls.Add($"next:{more}"); return Task.FromResult(more ? SortieFlowResult.RoundCompleted : SortieFlowResult.AllRoundsCompleted); },
            _ => { }, new TestLog(), default);
        Assert.True(result.Succeeded);
        Assert.Equal(new[] { "start", "first:True", "next:True", "next:False" }, calls);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(17)]
    public async Task LogsPlanAndEachSettlementIncludingFirstAndLast(int rounds)
    {
        var log = new TestLog();
        int repeats = 0;
        Task<SortieFlowResult> Settle(bool more, CancellationToken ct)
        {
            if (more) repeats++;
            return Task.FromResult(more ? SortieFlowResult.RoundCompleted : SortieFlowResult.AllRoundsCompleted);
        }
        var result = await AutoFarmRunner.RunAsync(rounds, _ => Task.FromResult(true),
            Settle, Settle, _ => { }, log, default);

        Assert.True(result.Succeeded);
        Assert.Equal(rounds - 1, repeats);
        Assert.Equal(rounds + 1, log.Entries.Count);
        Assert.Equal($"自动刷本计划刷取 {rounds} 轮，首轮计入总数。", log.Entries[0].Message);
        for (var round = 1; round <= rounds; round++)
            Assert.Equal($"自动刷本第 {round} 轮已结算，累计完成 {round}/{rounds} 轮。", log.Entries[round].Message);
    }

    [Theory]
    [InlineData(false, SortieFlowResult.Stalled, true)]
    [InlineData(true, SortieFlowResult.Stalled, false)]
    [InlineData(true, SortieFlowResult.UnexpectedPreparation, true)]
    public async Task UnconfirmedRound_StopsWithoutStartingAnother(bool started, SortieFlowResult outcome, bool diagnose)
    {
        int rounds = 0;
        var log = new TestLog();
        var result = await AutoFarmRunner.RunAsync(2, _ => Task.FromResult(started),
            (_, _) => { rounds++; return Task.FromResult(outcome); },
            (_, _) => throw new InvalidOperationException(), _ => { }, log, default);
        Assert.False(result.Succeeded);
        Assert.Equal(diagnose, result.CheckConnection);
        Assert.Equal(started ? 1 : 0, rounds);
        Assert.DoesNotContain(log.Entries, entry => entry.Message.Contains("累计完成"));
    }

    [Fact]
    public async Task CancelAfterFirstSettlement_DoesNotEnterNextRound()
    {
        using var source = new CancellationTokenSource();
        var log = new TestLog();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AutoFarmRunner.RunAsync(2,
            _ => Task.FromResult(true), (_, _) => { source.Cancel(); return Task.FromResult(SortieFlowResult.RoundCompleted); },
            (_, _) => throw new InvalidOperationException(), _ => { }, log, source.Token));
        Assert.Contains("累计完成 1/2 轮", Assert.Single(log.Entries, e => e.Message.Contains("累计完成")).Message);
    }
}
