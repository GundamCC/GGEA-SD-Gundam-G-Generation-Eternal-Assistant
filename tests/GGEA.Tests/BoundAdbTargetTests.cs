using GGEA.App.Device;

namespace GGEA.Tests;

public sealed class BoundAdbTargetTests
{
    private const string Serial = "127.0.0.2:5557";
    private const string Alias = "emulator-5556";
    private const string Package = "com.bandainamcoent.gget_WW";

    [Fact]
    public async Task RefreshMayShowAliasButMustStillVerifyOriginalAddress()
    {
        var boot = Guid.NewGuid();
        var actual = boot;
        var device = new AutomationDevice(new AdbService("fixture-adb.exe", new TestLog())
        {
            DeviceTextAsync = (args, _, _) =>
            {
                Assert.Equal(Serial, args[1]);
                Assert.Equal("/proc/sys/kernel/random/boot_id", args[^1]);
                return Task.FromResult(actual.ToString());
            }
        });
        device.BeginOperation();
        device.BindOperation(Serial, boot);
        var alias = new AdbDevice(Alias, "device", "") { BootId = boot };
        await device.VerifyLaunchSelectionAsync(Serial, alias, default);
        actual = Guid.NewGuid();
        // 刷新发现同地址的新系统不能改写原租约，即使另一个地址仍指向原游戏。
        await device.GetBootIdAsync(Serial);
        var ex = await Assert.ThrowsAsync<AdbException>(() => device.VerifyLaunchSelectionAsync(Serial, alias, default));
        Assert.Equal(ScreenshotFault.Terminal, ex.Fault);
        actual = boot;
        await Assert.ThrowsAsync<AdbException>(() => device.VerifyLaunchSelectionAsync(Serial, alias, default));
        device.EndOperation();
        device.BeginOperation();
        device.BindOperation(Serial, boot);
        await device.VerifyLaunchSelectionAsync(Serial, alias, default);
    }

    [Fact]
    public void RefreshRejectsMissingOfflineOrUnprovenAlias()
    {
        var boot = Guid.NewGuid();
        var other = new AdbDevice(Serial, "device", "") { BootId = Guid.NewGuid() };
        foreach (var selection in new[] { null, other, other with { State = "offline", BootId = boot },
                     other with { Serial = Alias, BootId = Guid.Empty } })
            Assert.Throws<AdbException>(() => new BoundAdbTarget(Serial, boot).CheckSelection(selection));
        new BoundAdbTarget(Serial, Guid.Empty).CheckSelection(other with { BootId = Guid.Empty });
        Assert.Throws<AdbException>(() => new BoundAdbTarget(Serial, Guid.Empty).CheckSelection(other with { Serial = Alias }));
    }

    [Fact]
    public async Task MuMuManagerEndpointMustStillMatchOriginalBootBeforeActivation()
    {
        var boot = Guid.NewGuid();
        var managerBoot = boot;
        const string endpoint = "127.0.0.1:16416";
        var target = new BoundAdbTarget(Alias, boot);
        var adb = new AdbService("fixture-adb.exe", new TestLog())
        {
            DeviceTextAsync = (args, _, _) =>
            {
                Assert.Equal("/proc/sys/kernel/random/boot_id", args[^1]);
                return Task.FromResult((args[1] == endpoint ? managerBoot : boot).ToString());
            }
        };
        await target.VerifyAsync(adb, Alias, default, endpoint);
        managerBoot = Guid.NewGuid();
        var ex = await Assert.ThrowsAsync<AdbException>(() => target.VerifyAsync(adb, Alias, default, endpoint));
        Assert.Equal(ScreenshotFault.Terminal, ex.Fault);
    }

    [Fact]
    public async Task RestartDuringLauncherResolutionSendsNoStart()
    {
        var serial = "127.0.0.1:16416";
        var boot = Guid.NewGuid();
        var actual = boot;
        var adb = new AdbService("fixture-adb.exe", new TestLog())
        {
            DeviceTextAsync = (args, _, _) =>
            {
                Assert.Equal(serial, args[1]);
                if (args[3] == "dumpsys") return Task.FromResult("");
                if (args[3] == "cat") return Task.FromResult(actual.ToString());
                Assert.Contains("resolve-activity", args);
                actual = Guid.NewGuid();
                return Task.FromResult(Package + "/.Main");
            }
        };
        var device = new AutomationDevice(adb);
        device.BindOperation(serial, boot);
        var ex = await Assert.ThrowsAsync<AdbException>(() => device.LaunchAppAsync(serial, Package));
        Assert.Equal(ScreenshotFault.Terminal, ex.Fault);
    }

    [Theory]
    [InlineData("input", "tap 200 100")]
    [InlineData("input", "-d 2 swipe 100 500 900 500 700")]
    [InlineData("am", "start -n com.game/.Launcher")]
    [InlineData("CLASSPATH=drag.dex app_process /system/bin org.ggea.input.PreciseDrag", "")]
    [InlineData("sh", "-c 'sendevent test'")]
    public async Task InputChecksBootInSameShellAndCannotRetryAfterRejection(string command, string args)
    {
        var boot = Guid.NewGuid();
        var calls = 0;
        var adb = new AdbService("fixture-adb.exe", new TestLog())
        {
            ExecuteTextAsync = (request, _, _) =>
            {
                calls++;
                Assert.Equal(Serial, request[1]);
                Assert.Contains($"/proc/sys/kernel/random/boot_id 2>/dev/null)\" = '{boot:D}'", request[3]);
                Assert.Contains("then " + command, request[3]);
                return Task.FromResult((0, BoundAdbTarget.Rejected + "\r\n", "ADB warning"));
            }
        };
        new AutomationDevice(adb).BindOperation(Serial, boot);
        Task Send() => adb.RunTextAsync(["-s", Serial, "shell", command, args], 3000, default, includeStandardError: true);
        var ex = await Assert.ThrowsAsync<AdbException>(Send);
        Assert.Equal(ScreenshotFault.Terminal, ex.Fault);
        await Assert.ThrowsAsync<AdbException>(Send);
        Assert.Equal(1, calls);
    }
}
