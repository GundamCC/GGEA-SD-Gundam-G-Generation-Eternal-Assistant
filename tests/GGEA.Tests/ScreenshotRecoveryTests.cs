using GGEA.App.Automation;
using GGEA.App.Device;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>替换 ADB 的进程 I/O，其余使用真实任务截图链，所有模拟命令必须限定在同一设备。</summary>
public sealed class ScreenshotRecoveryTests
{
    private const string Serial = "emulator-5554";
    private static readonly byte[] Png = ImageCodec.EncodePng(TestImageFactory.CreateBgra(1920, 1080, 35), 1920, 1080);

    private sealed class Fixture
    {
        public Guid Boot = Guid.NewGuid();
        public int Display;
        public int Physical = 123;
        public int IdentityReads;
        public List<string> Commands { get; } = [];
        public AutomationDevice Device { get; }
        public ScreenshotCapture Capture { get; }
        public Func<int, byte[]> Read = _ => Png;

        public Fixture()
        {
            var log = new TestLog();
            Device = new AutomationDevice(new AdbService("missing-adb.exe", log)
            {
                DeviceTextAsync = (args, _, _) =>
                {
                    Assert.Equal("-s", args[0]);
                    Assert.Equal(Serial, args[1]);
                    if (args[^1] == "/proc/sys/kernel/random/boot_id")
                    {
                        IdentityReads++;
                        return Task.FromResult(Boot.ToString());
                    }
                    Assert.Contains("dumpsys", args);
                    return Task.FromResult(args[^1] == "display"
                        ? $"mBaseDisplayInfo=DisplayInfo{{displayId {Display}, uniqueId \"local:{Physical}\"}}"
                        : $"Display #{Display} (activities from top to bottom):\n  topResumedActivity=ActivityRecord{{a u0 com.bandainamcoent.gget_WW/.Main t1}}");
                },
                DeviceBytesAsync = (args, budget, _) =>
                {
                    Assert.Equal("-s", args[0]);
                    Assert.Equal(Serial, args[1]);
                    Assert.Contains("screencap", args);
                    if (Commands.Count > 0) Assert.InRange(budget, 1, 8000);
                    Commands.Add(string.Join(" ", args.Skip(2)));
                    return Task.FromResult(Read(Commands.Count));
                }
            });
            Capture = new ScreenshotCapture(Device, log);
        }

        public async Task BindAsync()
        {
            Device.BeginOperation();
            await Device.GetBootIdAsync(Serial);
            await Capture.CaptureAsync(Serial);
            Assert.Equal(1, IdentityReads);
            Commands.Clear();
        }
    }

    [Fact]
    public async Task FreshInput_RetriesOnlyScreenshotAndNeverRetriesLocatorErrors()
    {
        var fixture = new Fixture();
        await fixture.BindAsync();
        fixture.Read = index => index == 1 ? Png[..40] : Png;
        var guard = (IFreshFrameTapGuard)fixture.Device;
        var calls = 0;
        var result = await guard.TryTapFreshAsync(Serial, Environment.TickCount64 + 45000, 5000, screen =>
        {
            calls++;
            Assert.Equal(1920, screen.Width);
            return null;
        }, default);
        Assert.Equal(FrameTapResult.NotFound, result);
        Assert.Equal(2, fixture.Commands.Count);
        Assert.Equal(1, calls);
        fixture.Commands.Clear();
        fixture.Read = _ => Png;
        await Assert.ThrowsAsync<InvalidOperationException>(() => guard.TryTapFreshAsync(Serial,
            Environment.TickCount64 + 45000, 5000, _ => throw new InvalidOperationException("识别错误"), default));
        Assert.Single(fixture.Commands);
    }

    [Fact]
    public async Task Truncated1080pFrame_RetriesBeforeRunningObserver()
    {
        var fixture = new Fixture();
        await fixture.BindAsync();
        var calls = 0;
        var monitor = new ExecutionStallMonitor((_, _) => Task.FromResult(false), new TestLog(),
            handleTutorial: (_, png, _, _) => { calls++; return Task.FromResult(png); });
        monitor.BeginSession();
        fixture.Device.ExecutionObserver = monitor;
        fixture.Read = index => index == 1 ? Png[..40] : Png;
        var result = await fixture.Capture.CaptureAsync(Serial);
        Assert.Equal(Png, result.Png);
        Assert.Equal(2, fixture.Commands.Count);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void League_DoesNotWaitOnTerminalFailures()
    {
        var terminal = AdbException.Terminal("目标已变");
        Assert.False(MasterLeagueService.IsRecoverableDeviceError(terminal, default));
        Assert.False(MasterLeagueService.IsRecoverableDeviceError(new ScreenshotCaptureException("截图失败", terminal), default));
        Assert.False(MasterLeagueService.IsRecoverableDeviceError(new ConnectionErrorException("日期更新"), default));
        Assert.False(MasterLeagueService.IsRecoverableDeviceError(new ConnectionErrorException("游戏数据更新"), default));
        Assert.True(MasterLeagueService.IsRecoverableDeviceError(new ConnectionErrorException("连线错误"), default));
        Assert.True(MasterLeagueService.IsRecoverableDeviceError(new AdbException("暂时离线"), default));
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(2, " -d 123")]
    [Trait("Category", "Smoke")]
    public async Task BrokenFrames_RetryThenUseSameScreenShell(int display, string selector)
    {
        var fixture = new Fixture { Display = display };
        await fixture.BindAsync();
        fixture.Read = i => i < 3 ? [] : Png;
        var (png, _) = await fixture.Capture.CaptureAsync(Serial);
        Assert.Equal(Png, png);
        Assert.Equal(new[] { $"exec-out screencap{selector} -p", $"exec-out screencap{selector} -p",
            $"shell screencap{selector} -p" }, fixture.Commands);
        Assert.Equal(4, fixture.IdentityReads);
    }

    [Theory]
    [InlineData("boot")]
    [InlineData("display")]
    [InlineData("physical")]
    [InlineData("during")]
    [InlineData("new-operation")]
    public async Task TargetChange_AlwaysStopsWithoutTryingOtherScreens(string change)
    {
        var fixture = new Fixture { Display = 2 };
        await fixture.BindAsync();
        if (change == "new-operation") fixture.Device.BeginOperation();
        fixture.Read = i =>
        {
            if (change == "boot" || (i == 2 && change == "during")) fixture.Boot = Guid.NewGuid();
            if (change == "display") fixture.Display = 0;
            if (change == "physical") fixture.Physical++;
            return i == 1 ? [] : Png;
        };
        var ex = await Assert.ThrowsAsync<ScreenshotCaptureException>(() => fixture.Capture.CaptureAsync(Serial));
        Assert.Equal(ScreenshotFault.Terminal, Assert.IsType<AdbException>(ex.InnerException).Fault);
        Assert.Equal(change == "during" ? 2 : 1, fixture.Commands.Count);
    }

    [Fact]
    public async Task ConnectionCheck_ValidatesIdentityButSkipsObserver()
    {
        var fixture = new Fixture();
        await fixture.BindAsync();
        fixture.Device.ExecutionObserver = new RejectingObserver();
        Assert.Equal(Png, await fixture.Device.CaptureRecoveryFrameAsync(Serial, default));
        Assert.Equal(3, fixture.IdentityReads);
        Assert.Single(fixture.Commands);
        fixture.Commands.Clear();
        var error = await Assert.ThrowsAsync<ScreenshotCaptureException>(() => fixture.Capture.CaptureAsync(Serial));
        Assert.Equal(ScreenshotFault.Terminal, Assert.IsType<AdbException>(error.InnerException).Fault);
        Assert.Single(fixture.Commands);
    }

    private sealed class RejectingObserver : IAdbExecutionObserver
    {
        public Task<byte[]> OnScreenshotAsync(string serial, byte[] png, CancellationToken ct) =>
            throw new AdbException("模拟弹窗处理时输入结果未知");

        public void OnInputCompleted(string serial) => throw new InvalidOperationException();
    }

    [Fact]
    public async Task SingleCaptureAndInputPrecheck_NeverRetry()
    {
        var fixture = new Fixture();
        await fixture.BindAsync();
        fixture.Read = _ => throw new AdbException("device offline") { Fault = ScreenshotFault.Transport };
        await Assert.ThrowsAsync<ScreenshotCaptureException>(() => fixture.Capture.CaptureAsync(Serial, retryOnFailure: false));
        Assert.Single(fixture.Commands);
        fixture.Commands.Clear();
        await Assert.ThrowsAsync<AdbException>(() => fixture.Device.TapAsync(Serial, 1, 2));
        Assert.Single(fixture.Commands);
        Assert.Equal(1, fixture.IdentityReads);
    }

    [Fact]
    public async Task CanceledDuringBackoff_NoNewDeviceCommands()
    {
        var fixture = new Fixture();
        await fixture.BindAsync();
        using var cancel = new CancellationTokenSource();
        fixture.Read = _ => throw new AdbException("device offline") { Fault = ScreenshotFault.Transport };
        var capture = fixture.Capture.CaptureAsync(Serial, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture);
        Assert.Single(fixture.Commands);
        Assert.Equal(1, fixture.IdentityReads);
    }

    [Fact]
    public void AdbErrors_DistinguishShortDisconnectFromAuthorization()
    {
        Assert.Equal(ScreenshotFault.Transport, AdbService.ClassifyFailure("adb: device offline"));
        Assert.Equal(ScreenshotFault.Transport, AdbService.ClassifyFailure($"error: device '{Serial}' not found"));
        Assert.Equal(ScreenshotFault.Terminal, AdbService.ClassifyFailure("error: device unauthorized"));
        Assert.Equal(ScreenshotFault.Frame, AdbService.ClassifyFailure("unsupported"));
    }
}
