using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using GGEA.App.Logging;

namespace GGEA.App.Device;

/// <summary>手动刷新时通过正在运行的雷电实例恢复本机 ADB。实例身份来自独立于 ADB 的 ld 控制通道。</summary>
internal sealed class LdDeviceRecovery(IAdbService adb, IGgeaLog log)
{
    internal delegate Task<string> Run(string exe, IReadOnlyList<string> args, CancellationToken ct);

    internal async Task<bool> RefreshAsync(IReadOnlyList<AdbDevice> devices, string adbPath, string emulatorPath, CancellationToken ct)
    {
        bool recovered = false;
        var configured = new[] { adbPath, emulatorPath }.Where(p => !string.IsNullOrWhiteSpace(p) && Path.IsPathFullyQualified(p))
            .Select(Path.GetDirectoryName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var installations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var player in Process.GetProcessesByName("dnplayer"))
        {
            using (player)
            {
                var path = ProcessPath(player);
                if (path is not null && configured.Contains(Path.GetDirectoryName(path)))
                    installations.Add(Path.GetDirectoryName(path)!);
            }
        }
        foreach (var dir in installations)
        {
            var console = Path.Combine(dir, "ldconsole.exe");
            var shell = Path.Combine(dir, "ld.exe");
            if (!File.Exists(console) || !File.Exists(shell)) continue;
            Task<string> Command(string exe, IReadOnlyList<string> args, CancellationToken token) =>
                new AdbService(exe, log).RunTextAsync(args, 4000, token);
            try
            {
                var rows = await Command(console, ["list2"], ct);
                foreach (var line in rows.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    // 实例名称可含逗号；list2 的窗口、运行状态、两个 PID 位于名称之后。
                    var row = Regex.Match(line, @"^(\d+),.*,\d+,\d+,1,(\d+),(\d+)(?:,|$)");
                    if (!row.Success || !int.TryParse(row.Groups[1].Value, out var index) || index > 10000 ||
                        !int.TryParse(row.Groups[2].Value, out var playerPid) || !int.TryParse(row.Groups[3].Value, out var vmPid)) continue;
                    try
                    {
                        using var player = Process.GetProcessById(playerPid);
                        if (!string.Equals(ProcessPath(player), Path.Combine(dir, "dnplayer.exe"), StringComparison.OrdinalIgnoreCase)) continue;
                        using var vm = Process.GetProcessById(vmPid);
                        var vmPath = ProcessPath(vm);
                        string? manager = vmPath is not null && Regex.IsMatch(Path.GetFileName(vmPath),
                            @"^Ld\d*BoxHeadless\.exe$", RegexOptions.IgnoreCase)
                            ? Path.Combine(Path.GetDirectoryName(vmPath)!, "VBoxManage.exe") : null;
                        recovered |= await RecoverAsync(index, devices, shell, manager, Command, IsListening, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex) { log.Warn($"雷电实例 {index} 刷新未完成：{ex.Message}"); }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { log.Warn($"无法读取雷电运行实例：{ex.Message}"); }
        }
        return recovered;
    }

    private static string? ProcessPath(Process process)
    {
        try { return process.MainModule?.FileName; }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return null; }
    }

    private static bool IsListening(int port) => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
        .Any(e => e.Port == port && (e.Address.Equals(IPAddress.Loopback) || e.Address.Equals(IPAddress.Any) ||
                e.Address.Equals(IPAddress.IPv6Any)));

    internal async Task<bool> RecoverAsync(int index, IReadOnlyList<AdbDevice> devices, string shell, string? manager,
        Run run, Func<int, bool> listening, CancellationToken ct)
    {
        var number = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Task<string> Guest(params string[] args) => run(shell, ["-s", number, .. args], ct);
        if (!Guid.TryParse((await Guest("cat", "/proc/sys/kernel/random/boot_id")).Trim(), out var id) || id == Guid.Empty)
        {
            log.Warn($"雷电实例 {index} 尚未提供启动身份，请等待系统启动后刷新");
            return false;
        }
        if (devices.Any(d => d.IsAvailable && d.BootId == id)) return false;
        var port = 5555 + 2 * index;
        async Task Connect()
        {
            await adb.ConnectAsync("127.0.0.1", port, ct);
            var actual = await adb.GetBootIdAsync($"127.0.0.1:{port}", ct);
            if (!Guid.TryParse(actual, out var connected) || connected != id)
                throw new InvalidOperationException($"端口 {port} 的启动身份与雷电实例不符");
            log.Info($"已恢复雷电实例 {index} 的本机 ADB：127.0.0.1:{port}");
        }

        if (listening(port))
        {
            try { await Connect(); return true; }
            catch (AdbException) { log.Debug($"雷电实例 {index} 的端口已有监听，继续检查实例内调试服务"); }
        }

        // 只有确认 VM 使用独立 NAT 网络才恢复 Android 调试，桥接模式不改变调试开关。
        if (manager is null || !File.Exists(manager))
            throw new InvalidOperationException("未找到当前雷电虚拟机配套的 VBoxManage.exe");
        var info = await run(manager, ["showvminfo", $"leidian{index}", "--machinereadable"], ct);
        var network = Regex.Match(info, "(?m)^nat-network1=\"([A-Za-z0-9_.-]+)\"\\r?$");
        if (!network.Success || !Regex.IsMatch(info, "(?m)^nic1=\"natnetwork\"\\r?$"))
            throw new InvalidOperationException("当前雷电网络未提供可恢复的 NAT Network 配置");
        var config = Path.Combine(Path.GetDirectoryName(shell)!, "vms", "config", $"leidian{index}.config");
        using var settings = JsonDocument.Parse(await File.ReadAllBytesAsync(config, ct));
        if (!settings.RootElement.TryGetProperty("basicSettings.adbDebug", out var mode) || !mode.TryGetInt32(out var value) || value != 1)
            throw new InvalidOperationException("请先在雷电设置中启用本地 ADB 调试");
        var addresses = await Guest("ip", "-o", "-4", "addr", "show", "scope", "global");
        var ips = Regex.Matches(addresses, @"\binet (\d+\.\d+\.\d+\.\d+)/").Select(m => m.Groups[1].Value).Distinct().ToArray();
        if (ips.Length > 1)
        {
            // VPN 等虚拟网卡也会报告全局地址，只接受实例所属 NAT 子网中唯一的候选。
            var listing = await run(manager, ["natnetwork", "list"], ct);
            var name = network.Groups[1].Value;
            var blocks = Regex.Split(listing, @"(?m)(?=^Name:[ \t]*)");
            var block = blocks.SingleOrDefault(b => Regex.IsMatch(b, $@"^Name:[ \t]*{Regex.Escape(name)}[ \t]*\r?$", RegexOptions.Multiline));
            var cidr = Regex.Match(block ?? "", @"(?m)^Network:[ \t]*(\S+)[ \t]*\r?$");
            if (!System.Net.IPNetwork.TryParse(cidr.Groups[1].Value, out var subnet))
                throw new InvalidOperationException("无法确认雷电实例所属的 NAT 子网");
            ips = ips.Where(address => IPAddress.TryParse(address, out var candidate) && subnet.Contains(candidate)).ToArray();
        }
        if (ips.Length != 1 || !IPAddress.TryParse(ips[0], out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            throw new InvalidOperationException("无法确认雷电实例当前的 NAT 地址");
        if ((await Guest("settings", "get", "global", "adb_enabled")).Trim() != "1")
            await Guest("settings", "put", "global", "adb_enabled", "1");

        // 厂商可能在调试服务上线时自行恢复端口。只在缺失时增加回环规则，不替换已有映射。
        if (!listening(port))
        {
            var rule = $"ggea-ld{index}-adb:tcp:[127.0.0.1]:{port}:[{ip}]:5555";
            await run(manager, ["natnetwork", "modify", "--netname", network.Groups[1].Value, "--port-forward-4", rule], ct);
        }
        for (var attempt = 0; ; attempt++)
        {
            try { await Connect(); return true; }
            catch (AdbException) when (attempt < 3) { await Task.Delay(500, ct); }
        }
    }
}
