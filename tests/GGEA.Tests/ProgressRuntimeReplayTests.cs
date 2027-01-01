using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Device;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>用实际截图链和只读命令回执回放退出事故。诊断包没有进程信息，退出归因必须来自独立的 Android 记录。</summary>
public sealed class ProgressRuntimeReplayTests
{
    private const string Serial = "emulator-5556";
    private const string Variable = "GGEA_TEST_PROGRESS_EXIT_ZIP";
    private sealed class ReplayTheoryAttribute : TheoryAttribute
    {
        public ReplayTheoryAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
                Skip = $"本机回放需设置 {Variable}";
        }
    }

    private sealed class Fixture : IDisposable
    {
        public readonly TestLog Log = new();
        public readonly ManualProgressTime Clock = new();
        public readonly AutomationDevice Device;
        public readonly AutomationService Service;
        public byte[] Frame = [];
        public int Probes, Screenshots, Inputs;
        public bool Exited;
        public ulong Available = 8192;
        public int Guest = 1536;

        public Fixture()
        {
            var transport = new AdbService("missing-adb.exe", Log)
            {
                ReadHostMemory = () => (Available << 20, 48UL << 30),
                DeviceTextAsync = (args, _, _) =>
                {
                    Assert.Equal(Serial, args[1]);
                    if (args.Any(a => a == "input" || a.Contains("input "))) Inputs++;
                    if (args[^1].Contains("pidof "))
                    {
                        Probes++;
                        var status = Exited ? "09:01:11\nGGEA_PID:1:0:"
                            : "09:00:59\nGGEA_PID:0:-:2143";
                        return Task.FromResult($"MemTotal: 4028924 kB\nMemAvailable: {Guest * 1024} kB\nGGEA_TIME:2027-01-01T{status}\n");
                    }
                    if (args[^1].Contains("exit-info"))
                        return Task.FromResult("""
                            ApplicationExitInfo #0:
                              timestamp=2027-01-01 09:01:09.984 pid=2143 realUid=10081
                              process=com.bandainamcoent.gget_WW reason=3 (LOW_MEMORY) subreason=0 (UNKNOWN) status=0
                            """);
                    return Task.FromResult(args[^1] == "display"
                        ? "mBaseDisplayInfo=DisplayInfo{displayId 0, uniqueId \"local:123\"}"
                        : "Display #0 (activities from top to bottom):\n  topResumedActivity=ActivityRecord{a u0 com.bandainamcoent.gget_WW/.Main t1}");
                },
                DeviceBytesAsync = (args, _, _) =>
                {
                    Assert.Equal(Serial, args[1]);
                    Assert.Contains("screencap", args);
                    Screenshots++;
                    return Task.FromResult(Frame);
                }
            };
            Device = new AutomationDevice(transport);
            Device.BeginOperation();
            Service = new AutomationService(Device, new TemplateMatcher(), Log);
        }

        public IDisposable Start() => Device.MonitorProgress(Serial, GameProfiles.WorldwidePackage, Log, Clock);
        public int Interval(int ms = 5000, long remaining = 20000) => Service.IdleBattleInterval(Serial, ms, remaining);
        public void Dispose() { Service.Dispose(); Device.EndOperation(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MemoryPressure_OnlySlowsIdlePollsAndResetsWithSession(bool host)
    {
        using var f = new Fixture { Frame = TestImageFactory.CreateStageMenuPng() };
        if (host) f.Available = 4100;
        else f.Guest = 300;
        using (f.Start())
        {
            await f.Service.CaptureScreenAsync(Serial);
            Assert.Equal(7500, f.Interval());
            Assert.Equal(5000, f.Service.IdleBattleInterval("other", 5000, 15000));
            Assert.Equal(500, f.Interval(500));
            Assert.Equal(1000, f.Interval(1000));
            Assert.Equal(620, f.Interval(remaining: 620));
            f.Clock.Advance(4);
            await f.Service.CaptureScreenAsync(Serial);
            Assert.Equal(1, f.Probes);
            if (host) f.Available = 5900;
            else f.Guest = 490;
            f.Clock.Advance(1);
            await f.Service.CaptureScreenAsync(Serial);
            Assert.Equal(7500, f.Interval());
            Assert.Equal(2, f.Probes);
            f.Available = 8192;
            f.Guest = 1500;
            f.Clock.Advance(5);
            await f.Service.CaptureScreenAsync(Serial);
            Assert.Equal(5000, f.Interval());
            f.Guest = 120;
            f.Clock.Advance(10);
            await f.Service.CaptureScreenAsync(Serial);
            Assert.Equal(7500, f.Interval());
        }
        Assert.Equal(5000, f.Interval());
        f.Clock.Advance(15);
        await f.Service.CaptureScreenAsync(Serial);
        Assert.Equal(4, f.Probes);
        Assert.Equal(0, f.Inputs);
    }

    [Fact]
    public async Task ExitDuringClickDelay_StopsEvenBeforeNextScheduledProbe()
    {
        using var f = new Fixture { Frame = TestImageFactory.CreateStageMenuPng() };
        using var scope = f.Start();
        await f.Service.CaptureScreenAsync(Serial);
        f.Clock.Advance(1);
        f.Exited = true;
        await Assert.ThrowsAsync<GameProcessExitedException>(() => f.Device.TapAsync(Serial, 1677, 989));
        Assert.Equal(2, f.Probes);
        Assert.Equal(1, f.Screenshots);
        Assert.Equal(0, f.Inputs);
    }

    [Fact]
    public async Task UnavailableGuestSample_DoesNotCancelPreviousPressure()
    {
        using var f = new Fixture { Frame = TestImageFactory.CreateStageMenuPng(), Guest = 31 };
        using var scope = f.Start();
        await f.Service.CaptureScreenAsync(Serial);
        f.Guest = -1;
        f.Clock.Advance(5);
        await f.Service.CaptureScreenAsync(Serial);
        Assert.Equal(7500, f.Interval());
        Assert.Equal(2, f.Probes);
    }

    [ReplayTheory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task ExitDuringSettlement_StopsBeforeRecoveryAndNeverTapsLauncher(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(Variable)!);
        using var f = new Fixture();
        using var scope = f.Start();
        // 没有设备侧退出证据时，即使黑屏或桌面也不凭像素推断进程已被杀。
        foreach (var name in new[] { "before-click.png", "after-click.png", "first-failure.png", "frame.png", "recovery.png", "final.png" })
        {
            using var input = (zip.GetEntry(name) ?? throw new InvalidDataException(name)).Open();
            using var stream = new MemoryStream();
            input.CopyTo(stream);
            f.Frame = TestImageFactory.DevicePng(stream.ToArray(), width);
            Assert.Equal(width, GameResolution.ReadPng(f.Frame).Width);
            var screen = await f.Service.CaptureScreenAsync(Serial);
            Assert.Equal((1920, 1080), (screen.Width, screen.Height));
        }
        Assert.Equal(1, f.Probes);
        f.Clock.Advance(12);
        f.Exited = true;
        var error = await Assert.ThrowsAsync<GameProcessExitedException>(() => f.Service.CaptureScreenAsync(Serial));
        Assert.Contains("Android", error.Message);
        await Assert.ThrowsAsync<GameProcessExitedException>(() => f.Device.TapAsync(Serial, 1677, 989));
        await Assert.ThrowsAsync<GameProcessExitedException>(() => f.Device.KeyEventAsync(Serial, "KEYCODE_BACK"));
        Assert.Equal(2, f.Probes);
        Assert.Equal(6, f.Screenshots);
        Assert.Equal(0, f.Inputs);
    }
}
