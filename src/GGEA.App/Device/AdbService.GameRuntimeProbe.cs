using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using GGEA.App.Config;

namespace GGEA.App.Device;

/// <summary>探测失败的字段保持未知。只有观察过同一次任务的游戏进程，才可能报告它已退出。</summary>
internal readonly record struct GameRuntimeSample(int? Pid, bool Exited, bool LowMemoryExit,
    ulong? HostAvailableBytes, ulong? HostTotalBytes, ulong? GuestAvailableBytes, ulong? GuestTotalBytes);

public sealed partial class AdbService
{
    /// <summary>单次执行内顺序采样，不跨任务复用 PID。后台运行的游戏仍存活，无需检查焦点或切换显示屏。</summary>
    internal sealed class GameRuntimeProbe(AdbService transport, string serial, string gamePackage)
    {
        private const int BudgetMs = 1500;
        private int? _originalPid;
        private DateTime? _lastAlive;

        // 启动 ADB 客户端及等待应答均在后台完成。每轮最多一次常规查询，只有原进程消失才补读退出原因。
        internal Task<GameRuntimeSample> ReadAsync(CancellationToken ct) =>
            Task.Run(() => ReadCoreAsync(ct), ct);

        private async Task<GameRuntimeSample> ReadCoreAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var host = transport.ReadHostMemory();
            var sample = new GameRuntimeSample(null, false, false, host?.Available, host?.Total, null, null);
            if (string.IsNullOrWhiteSpace(serial) || gamePackage is not (GameProfiles.WorldwidePackage or GameProfiles.JapanPackage))
                return sample;

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(BudgetMs);
            try
            {
                // 保留 pidof 的退出码及报错。仅在正常报告“没有进程”且原 /proc 目录也消失时认定退出。
                var checkOld = _originalPid is int pid ? $"if [ -d /proc/{pid} ]; then old=1; else old=0; fi" : "old=-";
                var output = await QueryAsync("cat /proc/meminfo; date +GGEA_TIME:%Y-%m-%dT%H:%M:%S; " +
                    $"p=$(pidof {gamePackage} 2>&1); rc=$?; {checkOld}; " +
                    "echo \"GGEA_PID:$rc:$old:$p\"", budget.Token);
                var (available, total) = GuestMemory(output);
                sample = sample with { GuestAvailableBytes = available, GuestTotalBytes = total };
                var result = Regex.Match(output, @"(?:^|\n)GGEA_PID:([01]):([01-]):([0-9]*)\s*\z");
                if (!result.Success) return sample;
                var time = Regex.Match(output, @"(?m)^GGEA_TIME:([0-9T:-]{19})\r?$");
                DateTime? now = DateTime.TryParseExact(time.Groups[1].Value, "yyyy-MM-dd'T'HH:mm:ss",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock) ? clock : null;
                if (result.Groups[1].Value == "0")
                {
                    if (!int.TryParse(result.Groups[3].Value, out var current) || current <= 0) return sample;
                    sample = sample with { Pid = current };
                    _originalPid ??= current;
                    if (current == _originalPid)
                    {
                        _lastAlive = now;
                        return sample;
                    }
                }
                else if (result.Groups[3].Length != 0) return sample;

                if (_originalPid is not int previous || result.Groups[2].Value != "0") return sample;
                // 原 PID 消失后，即便游戏已重启或系统不支持 exit-info，也不能沿用原战斗继续点击。
                sample = sample with { Exited = true };
                if (_lastAlive is DateTime start && now is DateTime end && end >= start)
                {
                    var details = await QueryAsync($"dumpsys activity exit-info {gamePackage}", budget.Token);
                    sample = sample with { LowMemoryExit = IsLowMemoryExit(details, previous, start, end) };
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or AdbException or IOException or TimeoutException)
            {
                // 诊断超时、旧安卓权限不足不等于游戏退出。保留已证实的状态，任务取消和原设备租约失效仍向上传播。
                ct.ThrowIfCancellationRequested();
                transport.BoundTarget?.CheckAddress(serial);
            }
            ct.ThrowIfCancellationRequested();
            return sample;
        }

        private async Task<string> QueryAsync(string script, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            // sh 会经过 RunTextAsync 的启动身份守卫，查询与 boot_id 核对在同一个设备命令内执行。
            var output = await transport.DeviceTextAsync(["-s", serial, "shell", "sh", "-c", BlueStacksShell.Quote(script)],
                BudgetMs, ct);
            ct.ThrowIfCancellationRequested();
            return output;
        }

        private static (ulong? Available, ulong? Total) GuestMemory(string output)
        {
            static ulong? Bytes(string text, string key)
            {
                var match = Regex.Match(text, $@"(?m)^{key}:[ \t]+([0-9]+)[ \t]+kB\r?$");
                return ulong.TryParse(match.Groups[1].Value, out var kb) && kb <= ulong.MaxValue / 1024 ? kb * 1024 : null;
            }

            var total = Bytes(output, "MemTotal");
            var available = Bytes(output, "MemAvailable");
            return total > 0 && available <= total ? (available, total) : (null, null);
        }

        // exit-info 按进程分组。只认主游戏进程最新一条，使用同一台 Android 的时钟排除上次启动留下的同 PID 记录。
        private bool IsLowMemoryExit(string details, int pid, DateTime start, DateTime end)
        {
            foreach (var record in Regex.Split(details, @"(?m)(?=^[ \t]*ApplicationExitInfo #\d+:)").Skip(1))
            {
                if (!record.TrimStart().StartsWith("ApplicationExitInfo #0:", StringComparison.Ordinal)) continue;
                var process = Regex.Match(record, @"(?m)^[ \t]*process=(\S+)[ \t]+reason=(\d+)[ \t]+\(([^)]+)\)");
                if (process.Groups[1].Value != gamePackage) continue;
                var stamp = Regex.Match(record, @"(?m)^[ \t]*timestamp=([\d-]+ [\d:.]+)[ \t]+pid=(\d+)\b");
                return int.TryParse(stamp.Groups[2].Value, out var exitedPid) && exitedPid == pid
                    && DateTime.TryParseExact(stamp.Groups[1].Value, "yyyy-MM-dd HH:mm:ss.FFF",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                    && at >= start && at - end < TimeSpan.FromSeconds(1)
                    && process.Groups[2].Value == "3" && process.Groups[3].Value == "LOW_MEMORY";
            }
            return false;
        }
    }
}
