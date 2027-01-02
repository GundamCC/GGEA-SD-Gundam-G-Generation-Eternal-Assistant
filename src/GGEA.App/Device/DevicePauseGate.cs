namespace GGEA.App.Device;

/// <summary>窗口独占的暂停闸门。先关闭入口，已进入的设备操作完整返回后才报告 paused。</summary>
internal sealed class DevicePauseGate
{
    private readonly object _sync = new();
    private TaskCompletionSource? _resume;
    private int _inFlight;
    private long _pausedAt;
    private long _totalPaused;
    private long _pauseGeneration;

    // 即使在定位期间很快恢复，暂停前的截图也不能继续授权消费。
    internal long PauseGeneration
    {
        get { lock (_sync) return _pauseGeneration; }
    }

    internal long ActiveTickCount
    {
        get { lock (_sync) return (_resume is null ? Environment.TickCount64 : _pausedAt) - _totalPaused; }
    }

    internal string State
    {
        get { lock (_sync) return _resume is null ? "running" : _inFlight == 0 ? "paused" : "pausing"; }
    }

    internal void Pause()
    {
        lock (_sync)
        {
            if (_resume is not null) return;
            _pauseGeneration++;
            _pausedAt = Environment.TickCount64;
            _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    internal void Resume()
    {
        lock (_sync)
        {
            if (_resume is null) return;
            _totalPaused += Environment.TickCount64 - _pausedAt;
            _resume.TrySetResult();
            _resume = null;
        }
    }

    internal async Task WaitForRunningAsync(CancellationToken ct)
    {
        using var checkpoint = await EnterAsync(ct);
    }

    internal async ValueTask<IDisposable> EnterAsync(CancellationToken ct)
    {
        while (true)
        {
            Task signal;
            lock (_sync)
            {
                ct.ThrowIfCancellationRequested();
                if (_resume is null)
                {
                    _inFlight++;
                    return new Lease(this);
                }
                signal = _resume.Task;
            }
            await signal.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private sealed class Lease(DevicePauseGate owner) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._sync) owner._inFlight--;
        }
    }
}
