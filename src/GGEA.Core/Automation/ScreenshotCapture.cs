using GGEA.App.Device;
using GGEA.App.Localization;
using GGEA.App.Logging;
using GGEA.App.Vision;

namespace GGEA.App.Automation;

/// <summary>识别共用的只读截图入口：仅有限重试传输和解码，弹窗诊断由掌握流程异常的调用方启动。</summary>
public sealed class ScreenshotCapture(IAdbService adb, IGgeaLog log)
{
    /// <summary>每次返回一张有效新帧；正常截图不扫描网络、日期或数据更新弹窗，取消不降级为未命中。</summary>
    public async Task<(byte[] Png, ScreenImage Screen)> CaptureAsync(string serial, CancellationToken ct = default,
        bool retryOnFailure = true)
    {
        var frame = await CaptureImageAsync(serial, ct, retryOnFailure);
        ct.ThrowIfCancellationRequested();
        return frame;
    }

    /// <summary>观察只使用本次捕获的新帧；回调禁止输入，具体购买及出击门禁仍由业务流程持有。</summary>
    internal async Task<(ScreenImage Screen, T Observation)> CaptureAndObserveAsync<T>(string serial,
        Func<ScreenImage, CancellationToken, Task<T>> observe, CancellationToken ct, bool retryOnFailure)
    {
        var frame = await CaptureImageAsync(serial, ct, retryOnFailure);
        var observation = await Task.Run(() => observe(frame.Screen, ct), ct);
        ct.ThrowIfCancellationRequested();
        return (frame.Screen, observation);
    }

    /// <summary>重试仅覆盖传输与解码；识别回调的代码或资源错误不能被误报成截图失败而重新执行。</summary>
    private Task<(byte[] Png, ScreenImage Screen)> CaptureImageAsync(string serial, CancellationToken ct,
        bool retryOnFailure)
        => ReadWithRetryAsync(log, async (retry, alternate) =>
        {
            // 设备层可能刚处理了教程或继续弹窗，只复用其返回的同一张最终画面。
            var frame = adb is IObservedScreenshotSource observed
                ? await observed.CaptureObservedAsync(serial, ct, retry, alternate)
                : new ObservedScreenshot(retry && adb is IRecoverableScreenshotSource source
                    ? await source.RetryScreenshotAsync(serial, alternate, ct)
                    : await adb.ScreenshotAsync(serial, ct));
            ct.ThrowIfCancellationRequested();
            var screen = frame.Screen ?? ImageCodec.DecodePng(frame.Png);
            ct.ThrowIfCancellationRequested();
            return (frame.Png, screen);
        }, ct, retryOnFailure);

    // 只包住取图和解码。定位、输入和发送回执始终留在重试范围之外。
    internal static async Task<T> ReadWithRetryAsync<T>(IGgeaLog log, Func<bool, bool, Task<T>> read,
        CancellationToken ct, bool retryOnFailure = true)
    {
        // 普通等待允许只读重试；购买最终授权要求任一截图异常立即撤销，不能静默续接授权链。
        var maxAttempts = retryOnFailure ? 3 : 1;
        string? memoryWarning = null;
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await read(attempt > 1, attempt > 1 && attempt == maxAttempts);
            }
            catch (Exception ex) when (ex is AdbException or InvalidOperationException)
            {
                ct.ThrowIfCancellationRequested();
                log.Warn($"截图捕获失败（{attempt}/{maxAttempts}）: {ex.Message}");
                var failure = ex as AdbException;
                memoryWarning ??= failure?.MemoryWarning;
                if (attempt == maxAttempts || failure?.Fault == ScreenshotFault.Terminal)
                {
                    var message = !retryOnFailure ? "截图捕获失败，本次取证未完成，无法判断页面状态"
                        : failure?.Fault == ScreenshotFault.Terminal ? L.Text("截图无法安全重试，已停止自动化识别")
                        : "连续截图捕获失败，已停止自动化识别，无法判断页面状态";
                    message += memoryWarning;
                    // 目标已改变或重试耗尽时停止普通识别，单帧安全取证由任务层决定停止范围。
                    if (retryOnFailure) log.Error(message);
                    else log.Warn(message);
                    throw new ScreenshotCaptureException(message, ex);
                }
                // 短断给 ADB 留出恢复时间；单帧损坏先快速重读。总次数不因切换只读通道而增加。
                var delay = failure?.Fault == ScreenshotFault.Transport
                    ? (attempt == 1 ? 350 : 1000)
                    : (attempt == 1 ? 100 : 400);
                await Task.Delay(delay, ct);
            }
        }
    }
}
