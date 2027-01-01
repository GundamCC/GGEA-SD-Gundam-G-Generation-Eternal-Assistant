#if DEBUG
using GGEA.App.Config;
using GGEA.App.Device;
using GGEA.App.Logging;

namespace GGEA.App.UI;

/// <summary>每次手动开始推图都生成独立标识。保留本轮最近的日志和动作，截图只借用设备最后一张原图。</summary>
internal sealed class ProgressMonitor(TimeProvider? clock = null)
{
    private readonly TimeProvider _time = clock ?? TimeProvider.System;
    private Run? _current;
    private bool _startClaimed;

    /// <summary>重建后仅允许显式指定设备的新开发进程接手一个主线目标。命令不排队，不能重放。</summary>
    internal HardStageEntry? TakeMainTarget(LocalControlPipe.Request request, string session, string? selected,
        string? allowedSerial, IEnumerable<HardStageEntry> catalog)
    {
        if (_startClaimed || _current is not null || request.Action != "progressStartMain" ||
            request.Pid != Environment.ProcessId || request.Session != session || request.RunId is not null ||
            string.IsNullOrWhiteSpace(selected) || request.Serial != selected || selected != allowedSerial ||
            string.IsNullOrWhiteSpace(request.MainWork) || request.IncludeExpert is not bool expert) return null;
        var matches = catalog.Where(work => work.Id > 1 && work.Work == request.MainWork).Take(2).ToArray();
        if (matches.Length != 1 || (expert && !matches[0].HasExpert)) return null;
        _startClaimed = true;
        return matches[0].ForProgress(expert);
    }

    private sealed record Frame(long Id, DateTimeOffset At, int Display, int Width, int Height, bool BeforeInput, byte[]? Png);
    private sealed record Input(long Id, DateTimeOffset At, string Action, int X, int Y, long? FrameId);

    // 生命周期和 API 命令由窗口线程串行管理。不同轮次使用不同订阅对象，迟到的事件无法写入下一轮。
    private sealed class Run(string serial, string[] targets, TimeProvider time)
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly string Serial = serial;
        internal readonly string[] Targets = targets;
        internal readonly DateTimeOffset StartedAt = time.GetUtcNow();
        internal DateTimeOffset PhaseAt = time.GetUtcNow();
        internal DateTimeOffset? EndedAt;
        internal string State = "running", Phase = "starting";
        internal string? Status, Target, Detail, StageLabel;
        internal int TargetIndex, CompletedWorks, CompletedStages;
        internal GgeaLogger? Logger;
        internal AutomationDevice? Device;
        internal Frame? Frame;
        internal ITimer? Expiry;
        internal readonly Queue<LogEntry> Logs = new();
        internal readonly Queue<Input> Inputs = new();
        internal long LogId, InputId;

        internal void ReleaseFrame()
        {
            lock (this)
            {
                Expiry?.Dispose();
                Expiry = null;
                if (Frame is { } frame) Frame = frame with { Png = null };
            }
        }

        internal void OnFrame(AutomationDevice.Target target, byte[] png, bool beforeInput)
        {
            lock (this)
            {
                if (target.Serial != Serial || EndedAt.HasValue) return;
                Frame = new((Frame?.Id ?? 0) + 1, time.GetUtcNow(), target.Display, target.Resolution.Width,
                    target.Resolution.Height, beforeInput, png);
            }
        }

        internal void OnInput(string device, string action, int x, int y)
        {
            lock (this)
            {
                if (device != Serial || EndedAt.HasValue) return;
                // 坐标与推图识别及诊断包保持一致，使用 1920×1080 空间。输入完成不等于画面切换。
                Inputs.Enqueue(new(++InputId, time.GetUtcNow(), action, x, y, Frame?.Id));
                if (Inputs.Count > 16) Inputs.Dequeue();
            }
        }

        internal void OnLog(object? sender, LogEntry entry)
        {
            lock (this)
            {
                if (EndedAt.HasValue) return;
                LogId++;
                Logs.Enqueue(entry);
                if (Logs.Count > 250) Logs.Dequeue();
            }
        }
    }

    internal string? RunId(string? serial) => _current is { } run && run.Serial == serial ? run.Id : null;

    internal void Begin(string serial, string[] targets, GgeaLogger logger, AutomationDevice device)
    {
        _current?.ReleaseFrame();
        var run = new Run(serial, targets, _time) { Logger = logger, Device = device };
        _current = run;
        logger.Logged += run.OnLog;
        device.ProgressFrame += run.OnFrame;
        device.ProgressInput += run.OnInput;
    }

    internal void Target(string name, int works, int stages)
    {
        if (_current is not { } run) return;
        lock (run)
        {
            run.Target = name;
            run.TargetIndex++;
            run.StageLabel = null;
            Counts(works, stages);
            Stage("target", name);
        }
    }

    internal void Counts(int works, int stages)
    {
        if (_current is not { } run) return;
        lock (run) (run.CompletedWorks, run.CompletedStages) = (works, stages);
    }

    internal void Stage(string phase, string? detail = null)
    {
        if (_current is not { } run) return;
        lock (run)
        {
            if (run.EndedAt.HasValue) return;
            if (phase == "stage-selected") run.StageLabel = detail;
            // 战斗进度只取自队列去重后的通关事件。作品结束时再由队列汇总覆盖，绝不依据点击推算。
            if (phase == "stage-confirmed") run.CompletedStages++;
            if (phase != run.Phase) run.PhaseAt = _time.GetUtcNow();
            (run.Phase, run.Detail) = (phase, detail);
        }
    }

    internal void End(bool succeeded, bool canceled, string status)
    {
        if (_current is not { Device: { } device, Logger: { } logger } run) return;
        logger.Logged -= run.OnLog;
        device.ProgressFrame -= run.OnFrame;
        device.ProgressInput -= run.OnInput;
        device.PauseGate.Resume();
        lock (run)
        {
            run.EndedAt = _time.GetUtcNow();
            run.State = canceled ? "canceled" : succeeded ? "completed" : "failed";
            run.Status = status;
            run.Logger = null;
            run.Device = null;
            // 仅失败时给本机监控一次轮询的取证余量，原图从不落盘。重开会立即销毁上轮缓存。
            if (run.State == "failed" && run.Frame is not null)
                run.Expiry = _time.CreateTimer(static state => ((Run)state!).ReleaseFrame(), run,
                    TimeSpan.FromMinutes(1), Timeout.InfiniteTimeSpan);
            else run.ReleaseFrame();
        }
    }

    /// <summary>只接受当前窗口、当前设备和指定轮次。暂停须排空在途操作，监控客户端本身不会发送控制命令。</summary>
    internal object Handle(LocalControlPipe.Request request, string session, string? selected,
        CancellationTokenSource? owner, string status)
    {
        if (request.Pid != Environment.ProcessId || request.Session != session ||
            selected is null || request.Serial != selected || _current is not { } run || run.Serial != selected)
            return new { ok = false, error = "target_mismatch" };
        if (request.RunId != run.Id) return new { ok = false, error = "run_changed" };
        if (request.Action == "progress")
        {
            lock (run)
            {
                if (request.After < 0 || request.After > run.LogId || request.AfterFrame < 0 ||
                    request.AfterFrame > (run.Frame?.Id ?? 0)) return new { ok = false, error = "invalid_cursor" };
                var oldest = run.LogId - run.Logs.Count;
                var entries = run.Logs.Skip((int)Math.Max(0, request.After - oldest)).ToArray();
                var now = _time.GetUtcNow();
                if (run.EndedAt is { } ended && now - ended >= TimeSpan.FromMinutes(1)) run.ReleaseFrame();
                var frame = run.Frame;
                if (frame is not null && (!request.IncludeFrame || frame.Id <= request.AfterFrame))
                    frame = frame with { Png = null };
                var pauseState = run.Device?.PauseGate.State ?? "idle";
                var stopping = owner?.IsCancellationRequested == true;
                // 战斗中可能长时间无需操作。仅提示取图停顿，不能据此结束任务或重发出击。
                var stale = pauseState == "running" && !stopping &&
                    now - (frame?.At ?? run.StartedAt) >= TimeSpan.FromMinutes(1);
                return new
                {
                    ok = true, pid = request.Pid, session, runId = run.Id, serial = selected,
                    run.State, pauseState, stopping, status = run.Status ?? status, now,
                    run.StartedAt, run.EndedAt, run.Targets, run.Target, run.TargetIndex,
                    run.CompletedWorks, run.CompletedStages, run.StageLabel, run.Phase, run.PhaseAt, run.Detail,
                    inputs = run.Inputs.ToArray(), frame, stale, entries, next = run.LogId, gap = request.After < oldest
                };
            }
        }

        if (run.Device is not { } device || owner is null) return new { ok = false, error = "not_running" };
        if (owner.IsCancellationRequested) return new { ok = false, error = "stopping" };
        var gate = device.PauseGate;
        switch (request.Action)
        {
            case "progressPause": gate.Pause(); break;
            case "progressResume": gate.Resume(); break;
            case "progressStop": owner.Cancel(); break;
            default: return new { ok = false, error = "unknown_action" };
        }
        var state = owner.IsCancellationRequested ? "stopping" : gate.State;
        run.Logger?.Info($"本机 API {request.Action}，设备 {selected}，当前阶段 {run.Phase}。");
        return new { ok = true, state, runId = run.Id, serial = selected };
    }
}
#endif
