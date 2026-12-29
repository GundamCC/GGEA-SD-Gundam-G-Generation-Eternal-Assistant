using GGEA.App.Localization;

namespace GGEA.App.Device;

/// <summary>执行租约认领的原始地址与启动身份。刷新列表发现的别名只用于展示，不能接管正在进行的操作。</summary>
internal sealed class BoundAdbTarget(string serial, Guid bootId)
{
    private volatile bool _invalid;
    internal Guid BootId => bootId;
    internal const string Rejected = "GGEA_TARGET_CHANGED";

    internal AdbException Invalidate()
    {
        _invalid = true;
        return AdbException.Terminal(L.Text("设备启动身份已变化或无法确认，已停止操作。请刷新并重新选择目标设备。"));
    }

    internal void CheckAddress(string address)
    {
        if (_invalid || address != serial) throw Invalidate();
    }

    internal void CheckSelection(AdbDevice? selected)
    {
        if (_invalid || selected is not { IsAvailable: true } ||
            (bootId != Guid.Empty ? selected.BootId != bootId : selected.Serial != serial))
            throw Invalidate();
    }

    internal async Task VerifyAsync(AdbService adb, string address, CancellationToken ct, string? managerAddress = null)
    {
        ct.ThrowIfCancellationRequested();
        CheckAddress(address);
        // 无法提供启动 ID 的旧设备仍按原地址互斥，不能凭空建立别名关系。
        if (bootId == Guid.Empty)
        {
            if (managerAddress is not null && managerAddress != address) throw Invalidate();
            return;
        }

        async Task<bool> MatchesAsync(string endpoint)
        {
            var actual = await adb.GetBootIdAsync(endpoint, ct);
            return Guid.TryParse(actual, out var id) && id == bootId;
        }
        bool matches;
        try
        {
            matches = await MatchesAsync(address) &&
                (managerAddress is null || managerAddress == address || await MatchesAsync(managerAddress));
        }
        catch (AdbException)
        {
            ct.ThrowIfCancellationRequested();
            throw Invalidate();
        }
        ct.ThrowIfCancellationRequested();
        if (!matches || _invalid) throw Invalidate();
    }

    /// <summary>把核验和输入放在同一次远端 shell 内，消除主机预检到发送之间端口被复用的窗口。</summary>
    internal string Guard(string address, string command)
    {
        CheckAddress(address);
        if (bootId == Guid.Empty) return command;
        return $"if [ \"$(cat /proc/sys/kernel/random/boot_id 2>/dev/null)\" = '{bootId:D}' ]; then {command}\nelse echo {Rejected}; fi";
    }
}
