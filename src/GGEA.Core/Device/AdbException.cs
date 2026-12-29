namespace GGEA.App.Device;

internal enum ScreenshotFault { Frame, Transport, Terminal }

/// <summary>
/// ADB 相关错误，消息会直接展示给用户。
/// </summary>
public sealed class AdbException : Exception
{
    public string? MemoryWarning { get; init; }
    internal ScreenshotFault Fault { get; init; }
    // 只由精确拖动进程的明确拒绝信号设置。超时、断连或回执丢失不能授权改用其他输入。
    internal bool DragRejected { get; init; }

    internal static AdbException Terminal(string message) => new(message) { Fault = ScreenshotFault.Terminal };

    public AdbException(string message) : base(message)
    {
    }

    public AdbException(string message, Exception innerException) : base(message, innerException)
    {
        Fault = innerException switch
        {
            AdbException adb => adb.Fault,
            TimeoutException or System.IO.IOException => ScreenshotFault.Transport,
            _ => ScreenshotFault.Frame
        };
    }
}
