using GGEA.App.Device;
using GGEA.App.Localization;
using GGEA.App.Logging;
using GGEA.App.Vision;

namespace GGEA.App.Automation;

/// <summary>会话级异常看门狗：所有设备截图共用计时，不依赖具体流程主动调用或注册阶段。</summary>
internal sealed class ExecutionStallMonitor(
    Func<ScreenImage, CancellationToken, Task<bool>> detectError, IGgeaLog log, TimeProvider? time = null,
    Func<string, byte[], ScreenImage, CancellationToken, Task<byte[]>>? handleTutorial = null,
    GlobalScreenHandler? globalScreens = null, Func<string, CancellationToken, Task<byte[]>>? captureFresh = null,
    Func<ScreenImage, CancellationToken, string?>? readReason = null,
    Func<string, byte[], ScreenImage, CancellationToken, Task<ObservedScreenshot>>? handleTutorialFrame = null)
    : IAdbExecutionObserver
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(2);
    /// <summary>只有观察器尚未处理本帧、也不可能已发送操作时，才能重试传输层坏图。</summary>
    internal sealed class InvalidFrameException(Exception error) : InvalidOperationException(error.Message, error);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _inspectionGate = new(1, 1);
    private readonly Dictionary<string, DeviceState> _devices = new(StringComparer.Ordinal);
    private bool _active;
    private bool _logRoutineChecks;
    private long _generation;
    private long _started;

    /// <summary>每个设备仅保留最后一帧及输入前的稀疏采样。重复输入不能覆盖尚未观察到变化的基准。</summary>
    private sealed class DeviceState(long started)
    {
        internal long LastProgress = started;
        internal long LastInspection = started;
        internal SceneSample? LastFrame;
        internal SceneSample? BeforeInput;
        internal string? KnownError;
        internal TapLoopGuard Taps = new();
    }

    /// <summary>唯一执行租约开始时清空旧任务计时；空闲期间不检查、不启动后台截图。</summary>
    internal void BeginSession(bool logRoutineChecks = true)
    {
        lock (_sync) { _generation++; _devices.Clear(); _started = _time.GetTimestamp(); _active = true; _logRoutineChecks = logRoutineChecks; }
    }

    /// <summary>释放租约即撤销本轮观察；迟到的识别结果不能终止后续任务。</summary>
    internal void EndSession()
    {
        lock (_sync) { _generation++; _active = false; _devices.Clear(); }
    }

    /// <summary>独立子任务不继承点击历史，只有通过只读检测确认网络恢复后才能解除网络拦截。</summary>
    internal void ResetTapHistory(string serial)
    {
        lock (_sync)
            if (_devices.TryGetValue(serial, out var state)) state.Taps = new();
    }

    internal void ConfirmReconnected(string serial)
    {
        lock (_sync)
            if (_devices.TryGetValue(serial, out var state) && state.KnownError == NetworkRecovery.Transient)
                _devices.Remove(serial);
    }

    public void BeforeTap(string serial, int x, int y, byte[] png)
    {
        lock (_sync)
        {
            if (!_active) return;
            if (!_devices.TryGetValue(serial, out var state)) _devices.Add(serial, state = new DeviceState(_time.GetTimestamp()));
            if (state.KnownError is { } error) throw new ConnectionErrorException(error);
            if (!state.Taps.Repeated(x, y, png)) return;
            state.Taps = new();
            throw new InvalidOperationException(L.Text("连续点击反复停在相同画面，已拦截本次点击。"));
        }
    }

    public void OnInputCompleted(string serial, string action, int x, int y)
    {
        if (action != "tap") ResetTapHistory(serial);
        RecognitionEvidence.Input(serial, action, x, y);
        OnInputCompleted(serial);
    }

    /// <summary>只有“已发输入后画面有明显变化”才推迟异常扫描；这不是购买、通关或点击授权证据。</summary>
    public void OnInputCompleted(string serial)
    {
        lock (_sync)
            if (_active && _devices.TryGetValue(serial, out var state) && state.BeforeInput is null)
                state.BeforeInput = state.LastFrame;
    }

    /// <summary>保留只接收 PNG 的原设备接口，观察与任务取帧使用同一套逻辑。</summary>
    public async Task<byte[]> OnScreenshotAsync(string serial, byte[] png, CancellationToken ct)
        => (await ObserveFrameAsync(serial, png, ct)).Png;

    /// <summary>本次解码同时供进度采样、停滞诊断、教程和业务识别使用。发送输入后只返回重新取得的画面。</summary>
    public async Task<ObservedScreenshot> ObserveFrameAsync(string serial, byte[] png, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // 同一会话的并行取图也必须等待诊断收束，不能抢先交付另一张未确认的帧。
        await _inspectionGate.WaitAsync(ct);
        try
        {
            long generation;
            double stalledSeconds;
            bool logCheck, checkNetwork;
            DeviceState state;
            ScreenImage decoded;
            lock (_sync)
            {
                if (!_active) return new(png);
                generation = _generation;
            }
            // 只有尚未交给任何处理器的坏图才允许重取。换页后的取帧异常仍由原流程收束。
            try { decoded = ImageCodec.DecodePng(png); }
            catch (InvalidOperationException ex) { throw new InvalidFrameException(ex); }
            ct.ThrowIfCancellationRequested();
            var sample = SampleScene(decoded);
            lock (_sync)
            {
                if (!_active || generation != _generation) return new(png, decoded);
                RecognitionEvidence.Observe(serial, png);
                var now = _time.GetTimestamp();
                if (!_devices.TryGetValue(serial, out state!))
                    _devices.Add(serial, state = new DeviceState(_devices.Count == 0 ? _started : now));
                if (state.BeforeInput is { } before && HasSceneChange(before, sample))
                {
                    state.LastProgress = now;
                    state.BeforeInput = null;
                }
                state.LastFrame = sample;
                stalledSeconds = _time.GetElapsedTime(state.LastProgress, now).TotalSeconds;
                checkNetwork = (state.KnownError is not null || stalledSeconds >= Interval.TotalSeconds) &&
                    _time.GetElapsedTime(state.LastInspection, now) >= Interval;
                if (state.KnownError is { } error && !checkNetwork) throw new ConnectionErrorException(error);
                logCheck = _logRoutineChecks;
                if (checkNetwork) state.LastInspection = now;
            }
            if (checkNetwork)
            {
                ct.ThrowIfCancellationRequested();
                if (logCheck) log.Info($"全局异常检测：连续 {stalledSeconds:F0} 秒未观察到输入后的页面推进，检查网络、更新弹窗及 TAP TO NEXT。");
                var reason = readReason is not null ? await Task.Run(() => readReason(decoded, ct), ct)
                    : await detectError(decoded, ct) ? ConnectionErrorException.Unclassified : null;
                ct.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    if (!_active || generation != _generation) return new(png, decoded);
                    state.KnownError = reason;
                    if (reason is not null) throw new ConnectionErrorException(reason);
                }
                bool SessionActive() { lock (_sync) return _active && generation == _generation; }
                if (globalScreens?.TaskHandlesContinuation.Value == true)
                {
                    if (logCheck) log.Info("未发现异常弹窗，本帧继续提示交由出击流程判断。");
                }
                else if (globalScreens is not null && captureFresh is not null &&
                    await globalScreens.HandleContinuationAsync(serial, decoded, ct, allowSkip: false,
                        tapRegion: RecognitionRegion.ProgressTapToNext, allowRewardIcon: false, sessionActive: SessionActive) != GlobalScreenResult.None)
                {
                    // 使用设备的归一化取帧入口，避免重新进入持有检测锁的观察器。
                    png = await captureFresh(serial, ct);
                    decoded = ImageCodec.DecodePng(png);
                    RecognitionEvidence.Observe(serial, png);
                }
                else if (logCheck) log.Info("全局异常检测未发现异常弹窗或继续提示，继续等待。");
            }
            if (handleTutorialFrame is not null) return await handleTutorialFrame(serial, png, decoded, ct);
            // 旧回调只能返回 PNG。返回新数组时不能把进入教程前的像素配给新画面。
            if (handleTutorial is not null)
            {
                var final = await handleTutorial(serial, png, decoded, ct);
                if (!ReferenceEquals(final, png)) return new(final);
            }
            return new(png, decoded);
        }
        finally { _inspectionGate.Release(); }
    }

    /// <summary>稀疏采样只用于诊断节流；小范围转圈、闪烁不能替代页面推进，更不能授权业务动作。</summary>
    internal static bool HasSceneChange(ScreenImage a, ScreenImage b)
        => HasSceneChange(SampleScene(a), SampleScene(b));

    private sealed record SceneSample(int Width, int Height, byte[] Colors);

    /// <summary>以原来相同的 32×18 个中心点代替整张 PNG，保留三个颜色分量，忽略透明度。</summary>
    private static SceneSample SampleScene(ScreenImage frame)
    {
        const int columns = 32, rows = 18;
        var colors = new byte[columns * rows * 3];
        var index = 0;
        for (var row = 0; row < rows; row++)
        for (var column = 0; column < columns; column++)
        {
            var x = (2 * column + 1) * frame.Width / (2 * columns);
            var y = (2 * row + 1) * frame.Height / (2 * rows);
            var offset = (y * frame.Width + x) * 4;
            colors[index++] = frame.Bgra[offset];
            colors[index++] = frame.Bgra[offset + 1];
            colors[index++] = frame.Bgra[offset + 2];
        }
        return new(frame.Width, frame.Height, colors);
    }

    private static bool HasSceneChange(SceneSample a, SceneSample b)
    {
        // 尺寸突变是兼容性问题，不能据此延后异常检查。
        if (a.Width != b.Width || a.Height != b.Height) return false;
        var changed = 0;
        for (var i = 0; i < a.Colors.Length; i += 3)
        {
            var difference = Math.Abs(a.Colors[i] - b.Colors[i]) +
                Math.Abs(a.Colors[i + 1] - b.Colors[i + 1]) +
                Math.Abs(a.Colors[i + 2] - b.Colors[i + 2]);
            if (difference > 45) changed++;
        }
        return changed > a.Colors.Length / 3 / 10;
    }
}
