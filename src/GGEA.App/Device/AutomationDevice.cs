using System.Collections.Concurrent;
using System.Globalization;
using GGEA.App.Automation;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Device;

/// <summary>自动化组合根唯一的截图和输入边界。一次执行内每个 serial 绑定自己的游戏屏及分辨率。</summary>
internal sealed partial class AutomationDevice(AdbService transport) : IAdbService, IObservedScreenshotSource,
    INavigationTapGuard, IFreshFrameTapGuard
{
    internal readonly record struct Target(string Serial, int Display, ulong? Physical, GameResolution Resolution);
    private readonly ConcurrentDictionary<string, Target> _targets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Guid> _bootIds = new(StringComparer.Ordinal);
    internal DevicePauseGate PauseGate { get; } = new();
    public long ActiveTickCount => PauseGate.ActiveTickCount;
    internal AdbService Transport => transport;
    internal IAdbExecutionObserver? ExecutionObserver { get; set; }
#if DEBUG
    // 开发版复用本轮已校验的原图和已发送输入。监控读取不会占用新的设备操作或改变暂停状态。
    internal event Action<Target, byte[], bool>? ProgressFrame;
    internal event Action<string, string, int, int>? ProgressInput;
#endif

    // 主窗口执行租约互斥。新操作可采用用户在上次任务结束后选择的新尺寸。
    internal void BeginOperation()
    {
        transport.BoundTarget = null;
        _targets.Clear();
        _bootIds.Clear();
    }

    /// <summary>只在设备互斥成功后绑定。探测其他设备及刷新列表不能重新认领本次任务的输入目标。</summary>
    internal void BindOperation(string serial, Guid bootId)
    {
        if (transport.BoundTarget is { } existing) throw existing.Invalidate();
        transport.BoundTarget = new BoundAdbTarget(serial, bootId);
        if (bootId != Guid.Empty) _bootIds[serial] = bootId;
    }

    internal void EndOperation() => transport.BoundTarget = null;

    internal async Task VerifyLaunchSelectionAsync(string serial, AdbDevice? selected, CancellationToken ct)
    {
        var target = transport.BoundTarget ?? throw AdbException.Terminal(L.Text("请先刷新并选择可用的模拟器设备"));
        target.CheckSelection(selected);
        // UI 可能只保留同一实例的另一个别名。继续使用已经取得互斥的原地址，重新核验该地址。
        await target.VerifyAsync(transport, serial, ct);
    }

    private async Task<(Target Target, byte[] Png)> CaptureAsync(string serial, CancellationToken ct, bool beforeInput,
        AdbService.ScreenshotRecovery? recovery = null)
    {
        await CheckProgressRuntimeAsync(serial, ct, beforeInput);
        var (png, display, physical) = await transport.CaptureScreenshotAsync(serial, ct, recovery);
        var size = GameResolution.ReadPng(png);
        if (!size.IsSupported) throw AdbException.Terminal(size.UnsupportedMessage);
        var target = new Target(serial, display, physical, size);
        if (_targets.GetOrAdd(serial, target) != target)
            throw AdbException.Terminal("游戏显示屏或分辨率已改变，请重新开始操作");
#if DEBUG
        ProgressFrame?.Invoke(target, png, beforeInput);
#endif
        return (target, png);
    }

    public async Task<byte[]> ScreenshotAsync(string serial, CancellationToken ct = default)
        => (await CaptureObservedAsync(serial, ct, retry: false, alternateChannel: false)).Png;

    async Task<byte[]> IRecoverableScreenshotSource.RetryScreenshotAsync(string serial, bool alternateChannel, CancellationToken ct)
        => (await CaptureObservedAsync(serial, ct, retry: true, alternateChannel)).Png;

    /// <summary>连线异常处理期间只读核对新帧，不重新进入持有观察锁的执行监测器。</summary>
    internal Task<byte[]> CaptureRecoveryFrameAsync(string serial, CancellationToken ct) =>
        CaptureRecoveryFrameAsync(serial, ct, alternateChannel: false);

    private Task<byte[]> CaptureRecoveryFrameAsync(string serial, CancellationToken ct, bool alternateChannel)
    {
        ct.ThrowIfCancellationRequested();
        return ReadNormalizedAsync(serial, ct, RecoveryTarget(serial, alternateChannel));
    }

    private AdbService.ScreenshotRecovery RecoveryTarget(string serial, bool alternateChannel)
    {
        // 只能复用本次任务启动核验和成功截图已绑定的目标，不能在出错后就地认领一个新实例。
        if (!_bootIds.TryGetValue(serial, out var boot) || !_targets.TryGetValue(serial, out var target))
            throw AdbException.Terminal(L.Text("缺少本次任务的设备启动身份或截图目标，已停止截图恢复"));
        return new AdbService.ScreenshotRecovery(boot, target.Display, target.Physical, alternateChannel);
    }

    /// <summary>重取必须沿用已绑定的启动身份和屏幕。仅返回本次观察后的画面，禁止复用前一次结果。</summary>
    public async Task<ObservedScreenshot> CaptureObservedAsync(string serial, CancellationToken ct, bool retry, bool alternateChannel)
    {
        var png = retry ? await CaptureRecoveryFrameAsync(serial, ct, alternateChannel) : await CaptureNormalizedAsync(serial, ct);
        return await ObserveAsync(serial, png, ct);
    }

    private async Task<ObservedScreenshot> ObserveAsync(string serial, byte[] png, CancellationToken ct)
    {
        if (ExecutionObserver is not { } observer) return new(png);
        // 观察器可能已经处理弹窗并发送输入，不能将其异常当作传输失败再次执行。
        try { return await observer.ObserveFrameAsync(serial, png, ct); }
        catch (ExecutionStallMonitor.InvalidFrameException) { throw; }
        catch (Exception ex) when (ex is AdbException or InvalidOperationException)
        {
            throw new AdbException(ex.Message, ex) { Fault = ScreenshotFault.Terminal };
        }
    }

    internal Task<byte[]> CaptureNormalizedAsync(string serial, CancellationToken ct) => ReadNormalizedAsync(serial, ct, null);

    private async Task<byte[]> ReadNormalizedAsync(string serial, CancellationToken ct, AdbService.ScreenshotRecovery? recovery)
    {
        using var operation = await PauseGate.EnterAsync(ct);
        var (target, raw) = await CaptureAsync(serial, ct, beforeInput: false, recovery);
        return await Task.Run(() => target.Resolution.Normalize(raw), ct);
    }

    // 调试页保留非标准原图供诊断；仅四档受支持画面可以生成输入授权。
    internal async Task<(Target? Target, byte[] Png)> PreviewAsync(string serial, CancellationToken ct)
    {
        var (png, display, physical) = await transport.CaptureScreenshotAsync(serial, ct);
        var size = GameResolution.ReadPng(png);
        if (!size.IsSupported) return (null, png);
        return (new Target(serial, display, physical, size), await Task.Run(() => size.Normalize(png), ct));
    }

    public GameResolution? LastCaptureResolution(string serial) =>
        _targets.TryGetValue(serial, out var target) ? target.Resolution : null;

    internal void BindPreview(Target target) => _targets[target.Serial] = target;

    public Task TapAsync(string serial, int x, int y, CancellationToken ct = default)
        => TryTapBeforeAsync(serial, x, y, long.MaxValue, ct);

    public Task<bool> TryTapBeforeAsync(string serial, int x, int y, long expiresAt, CancellationToken ct)
        => TapCoreAsync(serial, x, y, expiresAt, null, ct);

    Task<bool> INavigationTapGuard.TryTapNavigationAsync(string serial, int x, int y, long expiresAt,
        Func<ScreenImage, bool> pageStillVisible, CancellationToken ct)
        => TapCoreAsync(serial, x, y, expiresAt, pageStillVisible, ct);

    private async Task<bool> TapCoreAsync(string serial, int x, int y, long expiresAt,
        Func<ScreenImage, bool>? pageStillVisible, CancellationToken ct)
    {
        using var operation = await PauseGate.EnterAsync(ct);
        // 暂停不延长消费授权。重新检查分辨率、显示屏之后还要在命令下发前检查一次。
        if (Environment.TickCount64 > expiresAt) return false;
        var (target, raw) = await CaptureAsync(serial, ct, beforeInput: true);
        ct.ThrowIfCancellationRequested();
        // 设备预检期间游戏可能已切换到主页，同一位置会打开玩家资料。只用这张图撤销旧操作。
        if (pageStillVisible is not null && (Environment.TickCount64 > expiresAt ||
            !await Task.Run(() => pageStillVisible(ImageCodec.DecodePng(target.Resolution.Normalize(raw))), ct)))
            return false;
        return await SendTapAsync(target, raw, x, y, expiresAt, expiresAt == long.MaxValue || pageStillVisible is not null, ct);
    }

    // 直接在设备预检图上独立决定一次输入。取图仍计入阶段预算，
    // 收到原图后再为新位置计时，解码、识别和最终显示屏复核均不能延长授权。
    async Task<FrameTapResult> IFreshFrameTapGuard.TryTapFreshAsync(string serial, long deadline, int lifetimeMs,
        Func<ScreenImage, (int X, int Y)?> locate, CancellationToken ct)
    {
        var frame = await ScreenshotCapture.ReadWithRetryAsync(transport.Log,
            (retry, alternate) => ReadInputFrameAsync(serial, deadline, retry, alternate, ct), ct);
        ct.ThrowIfCancellationRequested();
        if (frame is null)
            return Environment.TickCount64 >= deadline ? FrameTapResult.Expired : FrameTapResult.NotFound;
        var expiresAt = Math.Min(deadline, frame.Received + lifetimeMs);
        var hit = await Task.Run(() => locate(frame.Screen), ct);
        ct.ThrowIfCancellationRequested();
        using var operation = await PauseGate.EnterAsync(ct);
        if (frame.Generation != PauseGate.PauseGeneration) return FrameTapResult.Rejected;
        if (hit is not { } point) return FrameTapResult.NotFound;
        return await SendTapAsync(frame.Target, frame.Raw, point.X, point.Y, expiresAt, true, ct)
            ? FrameTapResult.Sent : FrameTapResult.Expired;
    }

    private sealed record InputFrame(Target Target, byte[] Raw, ScreenImage Screen, long Received, long Generation);

    private async Task<InputFrame?> ReadInputFrameAsync(string serial, long deadline, bool retry, bool alternate,
        CancellationToken ct)
    {
        Target target;
        byte[] raw;
        long received, generation;
        using (await PauseGate.EnterAsync(ct))
        {
            if (Environment.TickCount64 >= deadline) return null;
            generation = PauseGate.PauseGeneration;
            (target, raw) = await CaptureAsync(serial, ct, beforeInput: true,
                recovery: retry ? RecoveryTarget(serial, alternate) : null);
            received = Environment.TickCount64;
        }
        // 全局观察器可能处理教程并换帧，不能拿旧原图给新页面下发输入，也不能持有暂停闸门嵌套观察。
        var png = await Task.Run(() => target.Resolution.Normalize(raw), ct);
        var observed = await ObserveAsync(serial, png, ct);
        if (observed.TutorialCompleted || !ReferenceEquals(png, observed.Png)) return null;
        var screen = observed.Screen ?? await Task.Run(() => ImageCodec.DecodePng(png), ct);
        return new(target, raw, screen, received, generation);
    }

    private async Task<bool> SendTapAsync(Target target, byte[] raw, int x, int y, long expiresAt,
        bool trackTap, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Environment.TickCount64 > expiresAt) return false;
        var serial = target.Serial;
        var point = target.Resolution.ToDevice(x, y);
        if (trackTap) ExecutionObserver?.BeforeTap(serial, x, y, raw);
        if (!await transport.FrameInputAsync(serial, target.Display, target.Physical,
            ["tap", Number(point.X), Number(point.Y)], ct, expiresAt)) return false;
        NotifyInputCompleted(serial, trackTap ? "tap" : "guardedTap", x, y);
        return true;
    }

    public async Task SwipeAsync(string serial, int x1, int y1, int x2, int y2, int durationMs, CancellationToken ct = default)
    {
        using var operation = await PauseGate.EnterAsync(ct);
        var (target, _) = await CaptureAsync(serial, ct, beforeInput: true);
        var first = target.Resolution.ToDevice(x1, y1);
        var last = target.Resolution.ToDevice(x2, y2);
        await transport.FrameInputAsync(serial, target.Display, target.Physical,
            ["swipe", Number(first.X), Number(first.Y), Number(last.X), Number(last.Y), Number(durationMs)], ct);
        NotifyInputCompleted(serial, "swipe", x2, y2);
    }

    public async Task DragAsync(string serial, int x1, int y1, int x2, int y2, int durationMs, CancellationToken ct = default)
    {
        using var operation = await PauseGate.EnterAsync(ct);
        var (target, _) = await CaptureAsync(serial, ct, beforeInput: true);
        var first = target.Resolution.ToDevice(x1, y1);
        var last = target.Resolution.ToDevice(x2, y2);
        await transport.DragFrameAsync(serial, target.Display, target.Physical, first.X, first.Y, last.X, last.Y, durationMs, ct);
        NotifyInputCompleted(serial, "drag", x2, y2);
    }

    public async Task PinchInAsync(string serial, int durationMs = 500, CancellationToken ct = default)
    {
        using var operation = await PauseGate.EnterAsync(ct);
        var (target, _) = await CaptureAsync(serial, ct, beforeInput: true);
        if (target.Display != 0) throw new AdbException("独立显示屏不支持原始双指事件");
        // 原始触摸轴本身以设备量程生成两指轨迹，不再换算为基准像素。
        await transport.PinchInAsync(serial, durationMs, ct);
        NotifyInputCompleted(serial, "pinch", 0, 0);
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
    public Task<IReadOnlyList<AdbDevice>> ListDevicesAsync(CancellationToken ct = default) => transport.ListDevicesAsync(ct);
    public async Task<string> GetBootIdAsync(string serial, CancellationToken ct = default)
    {
        var value = await transport.GetBootIdAsync(serial, ct);
        ct.ThrowIfCancellationRequested();
        if (transport.BoundTarget is null && Guid.TryParse(value, out var boot) && boot != Guid.Empty)
            _bootIds.TryAdd(serial, boot);
        return value;
    }
    public Task<string> GetSystemPropertyAsync(string serial, string property, CancellationToken ct = default) => transport.GetSystemPropertyAsync(serial, property, ct);
    public Task<string> ConnectAsync(string host, int port, CancellationToken ct = default) => transport.ConnectAsync(host, port, ct);
    public async Task LaunchAppAsync(string serial, string package, CancellationToken ct = default)
    {
        using var operation = await PauseGate.EnterAsync(ct);
        await transport.LaunchAppAsync(serial, package, ct);
    }
    public async Task KeyEventAsync(string serial, string keyCode, CancellationToken ct = default)
    {
        using var operation = await PauseGate.EnterAsync(ct);
        await CheckProgressRuntimeAsync(serial, ct, beforeInput: true);
        await transport.KeyEventAsync(serial, keyCode, ct);
        NotifyInputCompleted(serial, "key", 0, 0);
    }

    private void NotifyInputCompleted(string serial, string action, int x, int y)
    {
        ExecutionObserver?.OnInputCompleted(serial, action, x, y);
#if DEBUG
        ProgressInput?.Invoke(serial, action, x, y);
#endif
    }
}
