using GGEA.App.Device;
using GGEA.App.Logging;

namespace GGEA.App.UI;

public partial class MainWindow
{
    private readonly string _controlSession = Guid.NewGuid().ToString("N");
    private long _logSequence;
#if DEBUG
    private readonly ProgressMonitor _progressMonitor = new();
#endif

    private object HandleControl(LocalControlPipe.Request request)
    {
        var device = DeviceCombo.SelectedItem as AdbDevice;
        if (_windowTasks.IsStopping || _windowClosing) return new { ok = false, error = "closing" };
        if (request.Session is not null && request.Session != _controlSession)
            return new { ok = false, error = "instance_changed" };
        switch (request.Action)
        {
            case "status":
                return new { ok = true, pid = Environment.ProcessId, session = _controlSession,
#if DEBUG
                    canMonitorProgress = true, progressRunning = _autoProgressRunning,
                    progressRunId = _progressMonitor.RunId(device?.Serial),
#endif
                    version = typeof(MainWindow).Assembly.GetName().Version?.ToString(),
                    serial = device?.Serial, device = device?.ToString(), busy = _busy, dailyRunning = _dailyRunning,
                    pauseState = _dailyRunning ? _adb?.PauseGate.State : "idle",
                    stopping = _dailyCts?.IsCancellationRequested == true, status = AccountStatusText.Text,
                    tasks = _dailyTasks.Where(t => t.IsChecked && IsDailyTaskAvailable(t)).Select(t => t.Name).ToArray() };
#if DEBUG
            case "progressStartMain":
                if (_busy || _autoProgressRunning || _dailyRunning || _autoProgressQueue.Count != 0)
                    return new { ok = false, error = "busy_or_queued" };
                if (device is not { IsAvailable: true } || !_autoProgressUiReady)
                    return new { ok = false, error = "not_ready" };
                // 只接续显式授权的空队列。普通启动没有设备参数，不能从管道发起耗 AP 操作。
                var args = Environment.GetCommandLineArgs();
                var allowed = args.Length == 3 && args[1] == "--dev-progress-device" ? args[2] : null;
                var main = _progressMonitor.TakeMainTarget(request, _controlSession, device.Serial, allowed, _hardStages);
                if (main is null) return new { ok = false, error = "progress_start_rejected" };
                MainTabControl.SelectedItem = AutoProgressTab;
                AddAutoProgressTarget(new(main, null));
                _ = RunWindowTaskAsync(StartAutoProgressAsync);
                return new { ok = true, state = "submitted", main.Work, main.IncludeExpert };
            case "progress":
            case "progressPause":
            case "progressResume":
            case "progressStop":
                return _progressMonitor.Handle(request, _controlSession, device?.Serial, _autoProgressCts,
                    AutoProgressView.AutoProgressStatusText.Text);
#endif
            case "devices":
                return new { ok = true, devices = DeviceCombo.Items.OfType<AdbDevice>()
                    .Select(d => new { d.Serial, d.Brand, d.Model, d.State }).ToArray() };
            case "refresh":
                if (request.Session != _controlSession) return new { ok = false, error = "instance_changed" };
                if (_busy) return new { ok = false, error = "busy" };
                _ = RunWindowTaskAsync(() => RefreshButton_ClickCoreAsync(RefreshButton, new()));
                return new { ok = true, state = "submitted" };
            case "select":
                if (request.Session != _controlSession) return new { ok = false, error = "instance_changed" };
                if (_busy && !_scanningFromRefreshButton) return new { ok = false, error = "busy" };
                var target = DeviceCombo.Items.OfType<AdbDevice>().FirstOrDefault(d => d.Serial == request.Serial && d.IsAvailable);
                if (target is null) return new { ok = false, error = "device_unavailable" };
                // 触发窗口现有的设备绑定及服务同步，启动时仍会重新校验在线身份。
                _pendingDeviceSelection = null;
                _selectionSource = "API 选择";
                try { DeviceCombo.SelectedItem = target; }
                finally { _selectionSource = "手动选择"; }
                if (_pendingDeviceSelection == target) return new { ok = true, state = "queued", serial = device?.Serial };
                if (!ReferenceEquals(DeviceCombo.SelectedItem, target)) return new { ok = false, error = "selection_rejected" };
                return new { ok = true, serial = target.Serial, busy = _busy };
            case "logs":
                var oldest = _logSequence - LogList.Items.Count;
                if (request.After < 0 || request.After > _logSequence) return new { ok = false, error = "invalid_cursor" };
                var cursor = Math.Max(oldest, request.After);
                var entries = LogList.Items.Cast<LogEntry>().Skip((int)(cursor - oldest)).Take(100).ToArray();
                return new { ok = true, session = _controlSession, gap = request.After < oldest, entries,
                    next = cursor + entries.Length, more = cursor + entries.Length < _logSequence };
            case "pause":
            case "resume":
            case "start":
            case "stop":
                if (request.Session != _controlSession || device is null || request.Serial != device.Serial)
                    return new { ok = false, error = "target_mismatch" };
                if (request.Action is "pause" or "resume")
                {
                    if (!_dailyRunning || _adb is null) return new { ok = false, error = "not_running" };
                    if (_dailyCts?.IsCancellationRequested != false) return new { ok = false, error = "stopping" };
                    var gate = _adb.PauseGate;
                    var previous = gate.State;
                    if (request.Action == "pause") gate.Pause();
                    else gate.Resume();
                    if (previous != gate.State)
                        _logger?.Info($"本机 API {request.Action}：设备 {device.Serial}，当前阶段：{AccountStatusText.Text}");
                    return new { ok = true, state = gate.State, after = _logSequence };
                }
                if (request.Action == "stop")
                {
                    if (!_dailyRunning) return new { ok = false, error = "not_running" };
                    if (_dailyCts?.IsCancellationRequested == false) StopDailyQueue();
                    return new { ok = true, state = "stopping" };
                }
                if (_busy || _dailyRunning) return new { ok = false, error = "busy" };
                if (!device.IsAvailable) return new { ok = false, error = "offline" };
                if (!_dailyTasks.Any(t => t.IsChecked && IsDailyTaskAvailable(t)))
                    return new { ok = false, error = "no_tasks" };
                _ = RunWindowTaskAsync(StartDailyQueueAsync);
                return new { ok = true, state = "submitted" };
            default:
                return new { ok = false, error = "unknown_action" };
        }
    }
}
