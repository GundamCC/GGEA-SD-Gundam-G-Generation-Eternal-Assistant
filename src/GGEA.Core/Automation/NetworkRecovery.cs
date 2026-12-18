namespace GGEA.App.Automation;

/// <summary>仅在一次独立任务结束后观察临时断线。入口不接受点击或重放回调，未知画面不能证明已恢复。</summary>
internal static class NetworkRecovery
{
    internal const string Transient = "连线错误";
    internal readonly record struct Observation(string? Error, bool Home);

    /// <summary>返回仍需中止的原因。只有同一设备的新帧明确为正常主页时才返回空。</summary>
    internal static async Task<string?> WaitAsync(string reason, Func<CancellationToken, Task<Observation>> observe,
        CancellationToken ct, Func<int, CancellationToken, Task>? delay = null)
    {
        ct.ThrowIfCancellationRequested();
        if (reason != Transient) return reason;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(40));
        var token = budget.Token;
        delay ??= Task.Delay;
        try
        {
            foreach (var ms in new[] { 2000, 5000, 10000, 15000 })
            {
                await delay(ms, token);
                token.ThrowIfCancellationRequested();
                var frame = await observe(token);
                token.ThrowIfCancellationRequested();
                if (frame.Error is not null && frame.Error != Transient) return frame.Error;
                if (frame.Error is null && frame.Home) return null;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested) { }
        ct.ThrowIfCancellationRequested();
        return reason;
    }
}
