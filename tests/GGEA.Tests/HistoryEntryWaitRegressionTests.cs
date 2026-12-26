using GGEA.App.Automation;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using Buttons = GGEA.App.Tasks.DownloadDialogService.DownloadDialogButtons;

namespace GGEA.Tests;

/// <summary>沿用真实入场等待器，按虚拟时钟回放下载、切页和作品复核，不接触设备。</summary>
public sealed class HistoryEntryWaitRegressionTests
{
    private static readonly Buttons Download = new(new TemplateMatchResult(new Roi(1100, 820, 100, 60), .99), null);
    private static readonly Buttons Clear = new(null, null);
    private static readonly HistoryStageObservation Loading = new(false, null, null, null, null, null);
    private static HistoryStageObservation Nodes(int? id) => new(true, null, null, null, null, id)
        { Page = HistoryPageKind.StageNodes };

    private sealed class Replay(Func<long, (HistoryStageObservation, Buttons)> frame)
    {
        internal long Now { get; private set; }
        internal TestLog Log { get; } = new();
        internal int Taps { get; private set; }

        internal Task RunAsync(CancellationToken ct = default) => new HistoryPartEntryWaiter(
            _ => Task.FromResult(frame(Now)), (x, y, _) =>
            {
                Assert.Equal((1150, 850), (x, y));
                Taps++;
                return Task.CompletedTask;
            }, Log, (ms, token) =>
            {
                token.ThrowIfCancellationRequested();
                Now += ms;
                Assert.InRange(Now, 0L, 600_000L);
                return Task.CompletedTask;
            }, tickCount: () => Now).WaitAsync(9, true, ct);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public async Task DownloadedNodes_MissingOrOtherWorkUsesShortIdentityWindow(int? observedId)
    {
        var replay = new Replay(ms => ms == 0 ? (Loading, Download) : (Nodes(observedId), Clear));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => replay.RunAsync());
        Assert.Equal(1, replay.Taps);
        Assert.Equal((long)GameTiming.RecognitionIntervalMs + GameTiming.ShortRecognitionTimeoutMs, replay.Now);
        Assert.DoesNotContain("十分钟", error.Message);
        var warning = Assert.Single(replay.Log.Entries, entry => entry.Level == "WARN");
        Assert.Contains("节点页作品复核", warning.Message);
        Assert.Contains($"作品 ID {observedId?.ToString() ?? "未知"}", warning.Message);
    }

    [Fact]
    public async Task SlowDownload_IgnoresNodesBehindDialogAndWaitsForFreshIdentity()
    {
        var replay = new Replay(ms => ms switch
        {
            < 20_000 => (Nodes(9), Download),
            < 60_000 => (Loading, Clear),
            60_000 => (Nodes(null), Clear),
            _ => (Nodes(9), Clear)
        });
        await replay.RunAsync();
        Assert.Equal(1, replay.Taps);
        Assert.Equal(60_000L + 2 * GameTiming.ConfirmationIntervalMs, replay.Now);
    }

    [Fact]
    public async Task OneFrameMatches_InterleavedWithDialogOrTransitionNeverAuthorizeOrRenew()
    {
        var replay = new Replay(ms => ms == 0 ? (Loading, Download) : (ms % 2000) switch
        {
            500 => (Nodes(9), Download),
            1500 => (Loading, Clear),
            _ => (Nodes(9), Clear)
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => replay.RunAsync());
        Assert.Equal(1, replay.Taps);
        Assert.Equal((long)GameTiming.RecognitionIntervalMs + GameTiming.ShortRecognitionTimeoutMs, replay.Now);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadDeadline_IsNotExtendedByLateNodesOrOneMatchingFrame(bool lateNodes)
    {
        var replay = new Replay(ms => ms switch
        {
            0 => (Loading, Download),
            >= 599_500 when lateNodes => (Nodes(9), Clear),
            >= 595_000 when lateNodes => (Nodes(null), Clear),
            _ => (Loading, Clear)
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => replay.RunAsync());
        Assert.Equal(600_000L, replay.Now);
        Assert.Equal(1, replay.Taps);
    }

    [Fact]
    public async Task CancelDuringIdentityCheck_DoesNotCompleteOrReportTimeout()
    {
        using var cancel = new CancellationTokenSource();
        var replay = new Replay(ms =>
        {
            if (ms == 0) return (Loading, Download);
            if (ms > GameTiming.RecognitionIntervalMs) cancel.Cancel();
            return (Nodes(9), Clear);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replay.RunAsync(cancel.Token));
        Assert.Equal(1, replay.Taps);
        Assert.DoesNotContain(replay.Log.Entries, entry => entry.Level == "WARN");
    }
}
