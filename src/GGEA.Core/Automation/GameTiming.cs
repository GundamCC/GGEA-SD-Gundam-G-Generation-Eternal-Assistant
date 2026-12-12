namespace GGEA.App.Automation;

/// <summary>游戏画面等待的统一默认值；检测放慢时同时保留加载预算，取消令牌仍即时中断等待。</summary>
public static class GameTiming
{
    internal static Task DelayIfPositiveAsync(int milliseconds, CancellationToken ct)
        => milliseconds <= 0 ? Task.CompletedTask : Task.Delay(milliseconds, ct);

    /// <summary>已发现候选后的新帧复核间隔；只控制采样频率，不代表等待到时就可点击。</summary>
    public const int ConfirmationIntervalMs = 500;
    /// <summary>尚无目标时的默认重试间隔；候选复核使用短间隔，不能用此值替代就绪判断。</summary>
    public const int RecognitionIntervalMs = 5000;
    /// <summary>短暂转场或页面证据缺失时的识别窗口；目标就绪即可继续。</summary>
    public const int MinimumRecognitionWindowMs = 10000;
    /// <summary>部分流程的重试与动画观察预算；不是固定睡眠时长。</summary>
    public const int AnimationSettleMs = 10000;
    /// <summary>原十秒识别预算延长到十五秒，容纳慢加载与多次画面观察。</summary>
    public const int ShortRecognitionTimeoutMs = 15000;
    /// <summary>原十五秒识别预算延长到二十秒，不无限延长卡顿等待。</summary>
    public const int RecognitionTimeoutMs = 20000;

    /// <summary>已发出操作后为迟到的结果保留第二个观察窗口；该窗口只用于读取结果。</summary>
    internal static int ReceiptWindow(int observationMs) => (int)Math.Clamp(2L * observationMs, 0, int.MaxValue);

    /// <summary>截短最后一次轮询间隔，醒来后仍读取最后一帧。截图和识别已耗尽预算时不再等待。</summary>
    internal static async ValueTask<bool> WaitForNextObservationAsync(long deadline, int intervalMs, CancellationToken ct,
        long? currentTick = null)
    {
        ct.ThrowIfCancellationRequested();
        var remaining = deadline - (currentTick ?? Environment.TickCount64);
        if (remaining <= 0) return false;
        await Task.Delay((int)Math.Min(remaining, Math.Max(1, intervalMs)), ct);
        return true;
    }
}
