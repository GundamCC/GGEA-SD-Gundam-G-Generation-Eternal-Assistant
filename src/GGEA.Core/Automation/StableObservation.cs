namespace GGEA.App.Automation;

/// <summary>轮询新截图，第一次满足当前步骤条件时立即返回。</summary>
internal static class StableObservation
{
    /// <summary>按钮在任一新截图中满足本流程的全部条件即返回当帧结果。</summary>
    internal static async Task<T?> FirstAsync<T>(Func<Task<T?>> read, int timeoutMs, CancellationToken ct) where T : class
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        do
        {
            ct.ThrowIfCancellationRequested();
            var hit = await read();
            ct.ThrowIfCancellationRequested();
            if (hit is not null) return hit;
            await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
        } while (Environment.TickCount64 < deadline);
        return null;
    }
}
