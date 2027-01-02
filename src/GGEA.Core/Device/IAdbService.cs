namespace GGEA.App.Device;

/// <summary>仅供普通截图在失败后复核原设备并重取新帧，输入预检与单次取证不使用此接口。</summary>
internal interface IRecoverableScreenshotSource
{
    Task<byte[]> RetryScreenshotAsync(string serial, bool alternateChannel, CancellationToken ct);
}

/// <summary>借用设备输入前本来就要取的原帧撤销已切页的导航，不再取图或重新定位按钮。</summary>
internal interface INavigationTapGuard
{
    Task<bool> TryTapNavigationAsync(string serial, int x, int y, long expiresAt,
        Func<Vision.ScreenImage, bool> pageStillVisible, CancellationToken ct);
}

/// <summary>除 Sent 外都表示确定未下发。下发异常不能转换成可重试结果。</summary>
internal enum FrameTapResult { NotFound, Expired, Rejected, Sent }

/// <summary>在输入预检的新帧上独立定位。调用者不传旧坐标，识别和输入排队共用收图后的有效期。</summary>
internal interface IFreshFrameTapGuard
{
    Task<FrameTapResult> TryTapFreshAsync(string serial, long deadline, int lifetimeMs,
        Func<Vision.ScreenImage, (int X, int Y)?> locate, CancellationToken ct);
}

/// <summary>
/// ADB 操作接口，方便测试时用假实现替换。
/// </summary>
public interface IAdbService
{
    /// <summary>当前实例的有效执行时间，用于不应计入诊断暂停的识别预算。</summary>
    long ActiveTickCount => Environment.TickCount64;

    /// <summary>列出所有 ADB 设备。</summary>
    Task<IReadOnlyList<AdbDevice>> ListDevicesAsync(CancellationToken ct = default);

    /// <summary>业务自动化截图统一返回 1920×1080 PNG，包含 OCR 与模板匹配所用的同一坐标空间。</summary>
    Task<byte[]> ScreenshotAsync(string serial, CancellationToken ct = default);

    /// <summary>最近一次截图归一化前的像素尺寸，未记录原图时为空。</summary>
    GGEA.App.Vision.GameResolution? LastCaptureResolution(string serial) => null;

    /// <summary>在指定设备上点击坐标。</summary>
    Task TapAsync(string serial, int x, int y, CancellationToken ct = default);

    /// <summary>只在证据有效期内下发。返回 false 表示未发出输入，发送结果不明时仍抛出异常。</summary>
    async Task<bool> TryTapBeforeAsync(string serial, int x, int y, long expiresAt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Environment.TickCount64 > expiresAt) return false;
        await TapAsync(serial, x, y, ct);
        return true;
    }

    /// <summary>以 1920×1080 基准像素为单位精确拖动画布，移动结束后在终点停留再抬起。</summary>
    Task DragAsync(string serial, int x1, int y1, int x2, int y2, int durationMs, CancellationToken ct = default);

    /// <summary>在指定设备上滑动。</summary>
    Task SwipeAsync(string serial, int x1, int y1, int x2, int y2, int durationMs, CancellationToken ct = default);

    /// <summary>在指定设备上执行一次双指向内捏合，用于缩小可缩放画布。</summary>
    Task PinchInAsync(string serial, int durationMs = 500, CancellationToken ct = default);

    /// <summary>向指定设备发送按键事件（如 KEYCODE_HOME）。</summary>
    Task KeyEventAsync(string serial, string keyCode, CancellationToken ct = default);

    /// <summary>读取设备系统属性（如 sys.boot_completed）。</summary>
    Task<string> GetSystemPropertyAsync(string serial, string property, CancellationToken ct = default);

    /// <summary>读取本次 Android 启动的唯一标识，用于确认多个 ADB 地址是否指向同一实例。</summary>
    Task<string> GetBootIdAsync(string serial, CancellationToken ct = default);

    /// <summary>在所选设备上激活游戏标签，或通过指定包名的桌面入口打开应用。</summary>
    Task LaunchAppAsync(string serial, string package, CancellationToken ct = default);

    /// <summary>通过 adb connect 连接指定 host:port 设备，返回 adb 输出。</summary>
    Task<string> ConnectAsync(string host, int port, CancellationToken ct = default);
}
