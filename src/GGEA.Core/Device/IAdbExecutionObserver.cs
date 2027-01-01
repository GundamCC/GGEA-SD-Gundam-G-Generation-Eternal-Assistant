using GGEA.App.Vision;

namespace GGEA.App.Device;

/// <summary>只随当前取帧调用返回。观察器未解码或旧接口仅返回 PNG 时，由上层完成解码。</summary>
internal readonly record struct ObservedScreenshot(byte[] Png, ScreenImage? Screen = null)
{
    // 仅标记本次取帧实际处理并离开了教程。普通换帧、画面慢或传输重试都不算。
    internal bool TutorialCompleted { get; init; }
}

/// <summary>让任务接收设备观察器已核验的同帧像素，不通过缓存或“上一次截图”传递。</summary>
internal interface IObservedScreenshotSource : IRecoverableScreenshotSource
{
    Task<ObservedScreenshot> CaptureObservedAsync(string serial, CancellationToken ct, bool retry, bool alternateChannel);
}

/// <summary>设备执行层的只读观察边界；不参与 ADB 协议，也不能自行发送输入。</summary>
internal interface IAdbExecutionObserver
{
    /// <summary>所有截图通道完成后统一观察；异常须传播给任务，不能伪装成成功截图。</summary>
    Task<byte[]> OnScreenshotAsync(string serial, byte[] png, CancellationToken ct);

    /// <summary>兼容只处理 PNG 的观察器，不能假定回调返回的仍是输入画面。</summary>
    async Task<ObservedScreenshot> ObserveFrameAsync(string serial, byte[] png, CancellationToken ct)
        => new(await OnScreenshotAsync(serial, png, ct));

    /// <summary>输入命令完成只记作一次尝试，不能直接宣告业务已经推进。</summary>
    void OnInputCompleted(string serial);

    /// <summary>在普通点击发出之前，用本次输入核对显示屏时已获取的原始画面阻断循环。</summary>
    void BeforeTap(string serial, int x, int y, byte[] png) { }
    void OnInputCompleted(string serial, string action, int x, int y) => OnInputCompleted(serial);
}
