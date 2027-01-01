using GGEA.App.Config;
using GGEA.App.Device;

namespace GGEA.Tests;

/// <summary>只替换 adb.exe 输出，覆盖绑定、低内存退出和不可用的 Android 诊断接口。</summary>
public sealed class AdbGameRuntimeProbeTests
{
    private const string Serial = "emulator-5556";
    private const string Alive = "GGEA_TIME:2027-01-01T09:00:59\nGGEA_PID:0:-:2143";
    private const string Exited = "GGEA_TIME:2027-01-01T09:01:11\nGGEA_PID:1:0:";
    private const string ExitRecord = """
        ApplicationExitInfo #0:
          timestamp=2027-01-01 09:01:09.984 pid=2143 realUid=10081
          process=com.bandainamcoent.gget_WW reason=3 (LOW_MEMORY) subreason=0 (UNKNOWN) status=0
        """;

    [Theory]
    [InlineData(Serial, GameProfiles.WorldwidePackage)]
    [InlineData("127.0.0.1:16384", GameProfiles.JapanPackage)]
    public async Task ProbeKeepsBoundBootAndOnlyReadsSelectedGame(string serial, string package)
    {
        var boot = Guid.NewGuid();
        var phase = 0;
        var service = new AdbService("adb.exe", new TestLog())
        {
            BoundTarget = new BoundAdbTarget(serial, boot),
            ReadHostMemory = () => (512UL << 20, 48UL << 30),
            ExecuteTextAsync = (args, ms, _) =>
            {
                Assert.InRange(ms, 1, 1500);
                Assert.Equal(new[] { "-s", serial, "shell" }, args.Take(3));
                Assert.Contains(boot.ToString("D"), args[3]);
                Assert.DoesNotContain("input ", args[3]);
                Assert.DoesNotContain("kill", args[3]);
                Assert.DoesNotContain("am start", args[3]);
                if (phase < 2) Assert.Contains($"pidof {package} ", args[3]);
                if (phase == 1) Assert.Contains("/proc/2143", args[3]);
                if (phase == 2) Assert.Contains($"dumpsys activity exit-info {package}", args[3]);
                var output = (phase++) switch
                {
                    0 => "MemTotal: 4028924 kB\r\nMemAvailable: 31744 kB\r\n" + Alive,
                    1 => Exited,
                    2 => ExitRecord.Replace(GameProfiles.WorldwidePackage, package),
                    _ => throw new InvalidOperationException("额外设备操作")
                };
                return Task.FromResult((0, output, ""));
            }
        };
        var probe = new AdbService.GameRuntimeProbe(service, serial, package);
        var live = await probe.ReadAsync(default);
        Assert.Equal(2143, live.Pid);
        Assert.False(live.Exited);
        Assert.Equal(512UL << 20, live.HostAvailableBytes);
        Assert.Equal(48UL << 30, live.HostTotalBytes);
        Assert.Equal(31UL << 20, live.GuestAvailableBytes);
        Assert.Equal(4028924UL << 10, live.GuestTotalBytes);
        var dead = await probe.ReadAsync(default);
        Assert.True(dead.Exited);
        Assert.True(dead.LowMemoryExit);
        Assert.Null(dead.Pid);
        Assert.Equal(3, phase);
    }

    [Fact]
    public async Task UnknownOrBackgroundProcessesAreNotExitsAndNoPermissionForExitInfoStillStops()
    {
        var replies = new Queue<string>([
            "GGEA_PID:1:-:", Alive, Alive.Replace("0:-:2143", "0:1:2143"), "GGEA_PID:1:1:", "GGEA_PID:127:0:pidof not found",
            "GGEA_PID:1:0:Permission denied", "GGEA_PID:0:0:2143 3214", "MemFree: 0 kB", "timeout", Exited
        ]);
        var requestedCause = false;
        var service = new AdbService("adb.exe", new TestLog())
        {
            DeviceTextAsync = (args, _, _) =>
            {
                if (args[^1].Contains("exit-info"))
                {
                    requestedCause = true;
                    throw new AdbException("Permission denied");
                }
                var text = replies.Dequeue();
                return text == "timeout" ? throw new TimeoutException() : Task.FromResult(text);
            }
        };
        var probe = new AdbService.GameRuntimeProbe(service, Serial, GameProfiles.WorldwidePackage);
        for (var remaining = replies.Count; remaining > 1; remaining--)
        {
            var result = await probe.ReadAsync(default);
            Assert.False(requestedCause);
            Assert.False(result.Exited);
            Assert.Null(result.GuestAvailableBytes);
        }
        var exit = await probe.ReadAsync(default);
        Assert.True(requestedCause);
        Assert.True(exit.Exited);
        Assert.False(exit.LowMemoryExit);
    }

    [Theory]
    [InlineData("09:01:09", "08:01:09")]
    [InlineData("pid=2143", "pid=21430")]
    [InlineData("gget_WW", "gget_WW:service")]
    [InlineData("3 (LOW_MEMORY)", "10 (USER REQUESTED)")]
    public async Task RestartStopsWithoutAttributingAnotherOrStaleExitToLowMemory(string before, string after)
    {
        var replies = new Queue<string>([Alive, Exited.Replace("GGEA_PID:1:0:", "GGEA_PID:0:0:4197"),
            ExitRecord.Replace(before, after) + "\n" + ExitRecord.Replace("#0", "#1")]);
        var service = new AdbService("adb.exe", new TestLog())
        {
            DeviceTextAsync = (_, _, _) => Task.FromResult(replies.Dequeue())
        };
        var probe = new AdbService.GameRuntimeProbe(service, Serial, GameProfiles.WorldwidePackage);
        Assert.False((await probe.ReadAsync(default)).Exited);
        var restart = await probe.ReadAsync(default);
        Assert.Equal(4197, restart.Pid);
        Assert.True(restart.Exited);
        Assert.False(restart.LowMemoryExit);
    }

    [Fact]
    public async Task CallerCancellationAndBootMismatchAreNeverSuppressed()
    {
        var service = new AdbService("adb.exe", new TestLog())
        {
            BoundTarget = new BoundAdbTarget(Serial, Guid.NewGuid()),
            ExecuteTextAsync = (_, _, _) => Task.FromResult((0, BoundAdbTarget.Rejected, ""))
        };
        var probe = new AdbService.GameRuntimeProbe(service, Serial, GameProfiles.WorldwidePackage);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.ReadAsync(new CancellationToken(true)));
        var failure = await Assert.ThrowsAsync<AdbException>(() => probe.ReadAsync(default));
        Assert.Equal(ScreenshotFault.Terminal, failure.Fault);
    }
}
