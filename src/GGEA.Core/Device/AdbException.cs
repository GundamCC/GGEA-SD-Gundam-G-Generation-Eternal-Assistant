namespace GGEA.App.Device;

internal enum ScreenshotFault { Frame, Transport, Terminal }

/// <summary>
/// ADB 相关错误，消息会直接展示给用户。
/// </summary>
public sealed class AdbException : Exception
{
    public string? MemoryWarning { get; init; }
    internal ScreenshotFault Fault { get; init; }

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
