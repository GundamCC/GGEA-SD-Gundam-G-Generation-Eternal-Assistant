namespace GGEA.App.Automation;

/// <summary>只让连续一致的新帧授权动作，默认需要两帧；已识别的 TAP TO NEXT 可在首帧返回。</summary>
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

    internal static async Task<T?> WaitAsync<T>(Func<Task<T?>> read, Func<T,T,bool> agrees,
        int timeoutMs, CancellationToken ct, int requiredFrames = 2, Func<T, bool>? isTapToNext = null) where T : class
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(requiredFrames, 2);
        T? first = null;
        int streak = 0;
        long deadline = Environment.TickCount64 + timeoutMs;
        do
        {
            ct.ThrowIfCancellationRequested();
            var current = await read();
            ct.ThrowIfCancellationRequested();
            if (current is not null && isTapToNext?.Invoke(current) == true) return current;
            if (first is not null && current is not null && agrees(first, current))
            {
                if (++streak == requiredFrames) return current;
            }
            else
            {
                first = current;
                streak = current is null ? 0 : 1;
            }
            await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
        } while (Environment.TickCount64 < deadline);
        return null;
    }
}
