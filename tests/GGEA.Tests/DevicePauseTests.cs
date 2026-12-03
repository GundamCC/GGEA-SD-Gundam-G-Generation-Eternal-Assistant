using GGEA.App.Device;

namespace GGEA.Tests;

public class DevicePauseTests
{
    [Fact]
    public async Task InFlightInputDrainsBeforePausedAndResumeReleasesNextInputOnce()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int inputs = 0;
        var device = new AutomationDevice(new AdbService("adb.exe", new TestLog())
        {
            DeviceTextAsync = async (args, _, ct) =>
            {
                if (args.Contains("keyevent"))
                {
                    Interlocked.Increment(ref inputs);
                    entered.TrySetResult();
                    await release.Task.WaitAsync(ct);
                }
                return "";
            }
        });
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = device.KeyEventAsync("test", "4", budget.Token);
        await entered.Task.WaitAsync(budget.Token);
        device.PauseGate.Pause();
        Assert.Equal("pausing", device.PauseGate.State);
        var second = device.KeyEventAsync("test", "4", budget.Token);
        Assert.False(second.IsCompleted);
        release.SetResult();
        await first;
        Assert.Equal("paused", device.PauseGate.State);
        Assert.Equal(1, inputs);
        device.PauseGate.Resume();
        await second;
        Assert.Equal(2, inputs);
    }

    [Fact]
    public async Task StopCancelsPausedOperationsWithoutSendingThemOrPausingOtherInstance()
    {
        var gate = new DevicePauseGate();
        gate.Pause();
        var pausedAt = gate.ActiveTickCount;
        await Task.Delay(32);
        gate.Pause();
        Assert.Equal(pausedAt, gate.ActiveTickCount);
        using var stop = new CancellationTokenSource();
        var waiting = gate.WaitForRunningAsync(stop.Token);
        await new DevicePauseGate().WaitForRunningAsync(default);
        Assert.False(waiting.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        gate.Resume();
        await gate.WaitForRunningAsync(default);
        Assert.Equal("running", gate.State);
    }
}
