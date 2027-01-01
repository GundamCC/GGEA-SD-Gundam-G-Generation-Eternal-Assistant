using GGEA.App.Localization;
using GGEA.App.Logging;

namespace GGEA.App.Device;

internal sealed partial class AutomationDevice : IProgressMemoryStatus
{
    private ProgressRuntime? _progressRuntime;

    /// <summary>与自动推图队列同寿命。只在本轮需要读取画面或输入预检时采样，不启动后台定时器。</summary>
    internal ProgressRuntime MonitorProgress(string serial, string package, IGgeaLog log, TimeProvider? clock = null)
    {
        var session = new ProgressRuntime(this, serial, new AdbService.GameRuntimeProbe(Transport, serial, package),
            log, clock ?? TimeProvider.System);
        if (Interlocked.CompareExchange(ref _progressRuntime, session, null) is not null)
            throw new InvalidOperationException("Duplicate progress monitor");
        return session;
    }

    bool IProgressMemoryStatus.IsMemoryTight(string serial) =>
        Volatile.Read(ref _progressRuntime) is { } current && current.Serial == serial && current.MemoryTight;

    private ValueTask CheckProgressRuntimeAsync(string serial, CancellationToken ct, bool beforeInput = false) =>
        Volatile.Read(ref _progressRuntime) is { } current && current.Serial == serial
            ? current.ObserveAsync(ct, beforeInput) : ValueTask.CompletedTask;

    internal sealed class ProgressRuntime(AutomationDevice owner, string serial, AdbService.GameRuntimeProbe probe,
        IGgeaLog log, TimeProvider clock) : IDisposable
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private long? _lastSample;
        private string? _exit;
        private bool _hostTight;
        private bool _guestTight;
        internal string Serial { get; } = serial;
        internal volatile bool MemoryTight;
        internal bool HasExited => Volatile.Read(ref _exit) is not null;

        internal async ValueTask ObserveAsync(CancellationToken ct, bool beforeInput)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_exit is not null) throw new GameProcessExitedException(_exit);
                // 识图与实际点击可能相隔数秒，进程恰好在此期间退出时不能把原坐标发到桌面。
                if (!beforeInput && _lastSample is long last &&
                    clock.GetElapsedTime(last).TotalSeconds < (MemoryTight ? 5 : 10)) return;
                var sample = await probe.ReadAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(Volatile.Read(ref owner._progressRuntime), this))
                    throw new OperationCanceledException(ct);
                _lastSample = clock.GetTimestamp();
                if (sample.Exited)
                {
                    _exit = sample.LowMemoryExit
                        ? L.Text("模拟器内存不足，Android 已结束游戏进程。请释放模拟器内存并重新打开游戏，核对关卡进度后再推图。")
                        : L.Text("本轮游戏进程已退出或重启。请确认游戏和关卡进度后再推图。");
                    throw new GameProcessExitedException(_exit);
                }

                // 进入和恢复采用不同水位，防止在临界值附近来回切换。读不到数据不凭空判断内存不足。
                _hostTight = Tight(sample.HostAvailableBytes, sample.HostTotalBytes, _hostTight);
                _guestTight = Tight(sample.GuestAvailableBytes, sample.GuestTotalBytes, _guestTight);
                if (MemoryTight == (_hostTight || _guestTight)) return;
                MemoryTight = _hostTight || _guestTight;
                if (MemoryTight)
                    log.Warn(L.Format($"自动推图内存紧张，放慢战斗空闲检查。Windows 可用 {MiB(sample.HostAvailableBytes)} MiB，模拟器可用 {MiB(sample.GuestAvailableBytes)} MiB。"));
                else log.Info(L.Text("自动推图已恢复正常检查间隔。"));
            }
            finally { _gate.Release(); }
        }

        private static bool Tight(ulong? available, ulong? total, bool previous) =>
            available is ulong free && total is > 0 && free <= total
                ? (previous ? (double)free / total.Value < 0.15 : free <= total.Value / 10)
                : previous;

        private static string MiB(ulong? value) => (value / 1048576)?.ToString() ?? "?";

        public void Dispose() => Interlocked.CompareExchange(ref owner._progressRuntime, null, this);
    }
}
