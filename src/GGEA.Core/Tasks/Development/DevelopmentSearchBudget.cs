using GGEA.App.Automation;
using GGEA.App.Device;
using GGEA.App.Localization;

namespace GGEA.App.Tasks;

/// <summary>一次选机体共用单调时钟。重试、有效位移和正常加载均不延长这一分钟。</summary>
internal static class DevelopmentSearchBudget
{
    internal static readonly TimeSpan Limit = TimeSpan.FromMinutes(1);

    internal static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> search, CancellationToken ct,
        TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        var start = clock.GetTimestamp();
        using var expired = new CancellationTokenSource(Limit, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, expired.Token);
        try
        {
            ct.ThrowIfCancellationRequested();
            var result = await search(linked.Token);
            ct.ThrowIfCancellationRequested();
            // 本地视觉计算完成时，定时器回调可能还在排队，迟到的命中也不可计为通过。
            if (clock.GetElapsedTime(start) >= Limit || expired.IsCancellationRequested) throw Timeout();
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && expired.IsCancellationRequested) { throw Timeout(); }
        // 设备或连接异常恰好出现在截止点时，也不能降级为允许退出页面、继续下一栏的查找超时。
        catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or OperationCanceledException or TimeoutException
            or AdbException or ScreenshotCaptureException or ConnectionErrorException)
            && !ct.IsCancellationRequested && clock.GetElapsedTime(start) >= Limit) { throw Timeout(); }
    }

    private static TimeoutException Timeout() => new(L.Text("机体查找算法超时：60 秒内未确认正确目标。"));
}
