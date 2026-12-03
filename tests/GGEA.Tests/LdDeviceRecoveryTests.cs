using System.IO;
using GGEA.App.Device;

namespace GGEA.Tests;

public sealed class LdDeviceRecoveryTests
{
    [Fact]
    public async Task RefreshRestoresMissingLocalForwardAndSkipsAlreadyVisibleInstance()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var manager = Path.Combine(dir.FullName, "VBoxManage.exe");
            File.WriteAllText(manager, "");
            var config = Directory.CreateDirectory(Path.Combine(dir.FullName, "vms", "config"));
            File.WriteAllText(Path.Combine(config.FullName, "leidian0.config"), """{"basicSettings.adbDebug":1}""");
            var id = Guid.NewGuid();
            var adb = new FakeAdbService([]);
            adb.BootIds["127.0.0.1:5555"] = id.ToString();
            var recovery = new LdDeviceRecovery(adb, new TestLog());
            var commands = new List<string>();
            Task<string> Run(string exe, IReadOnlyList<string> args, CancellationToken ct)
            {
                var cmd = string.Join(" ", args);
                commands.Add(cmd);
                return Task.FromResult(cmd switch
                {
                    "-s 0 cat /proc/sys/kernel/random/boot_id" => id.ToString(),
                    "showvminfo leidian0 --machinereadable" => "nic1=\"natnetwork\"\nnat-network1=\"LdNatNetwork0\"",
                    "-s 0 ip -o -4 addr show scope global" => "tun0 inet 172.20.0.1/30\nwlan0 inet 172.16.1.4/24",
                    "natnetwork list" => "Name: Other\nNetwork: 172.20.0.0/30\n\nName: LdNatNetwork0\nNetwork: 172.16.1.0/24\n",
                    "-s 0 settings get global adb_enabled" => "0",
                    "-s 0 settings put global adb_enabled 1" => "",
                    "natnetwork modify --netname LdNatNetwork0 --port-forward-4 ggea-ld0-adb:tcp:[127.0.0.1]:5555:[172.16.1.4]:5555" => "",
                    _ => throw new InvalidOperationException(cmd)
                });
            }
            var shell = Path.Combine(dir.FullName, "ld.exe");
            Assert.True(await recovery.RecoverAsync(0, [], shell, manager, Run, _ => false, default));
            Assert.Contains("-s 0 settings put global adb_enabled 1", commands);
            Assert.Contains(commands, c => c.StartsWith("natnetwork modify"));
            commands.Clear();
            Assert.False(await recovery.RecoverAsync(0, [new AdbDevice("alternate", "device", "") { BootId = id }],
                shell, manager, Run, _ => false, default));
            Assert.Single(commands);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task OccupiedPortWithDifferentBootIdIsLeftAlone()
    {
        var adb = new FakeAdbService([]);
        adb.BootIds["127.0.0.1:5555"] = Guid.NewGuid().ToString();
        var recovery = new LdDeviceRecovery(adb, new TestLog());
        var expected = Guid.NewGuid().ToString();
        await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.RecoverAsync(0, [], "ld.exe", null,
            (_, args, _) =>
            {
                Assert.Equal("-s 0 cat /proc/sys/kernel/random/boot_id", string.Join(" ", args));
                return Task.FromResult(expected);
            }, _ => true, default));
    }
}
