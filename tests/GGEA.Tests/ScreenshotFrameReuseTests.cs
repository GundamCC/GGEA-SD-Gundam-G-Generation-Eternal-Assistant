using GGEA.App.Automation;
using GGEA.App.Device;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>仅替换进程 I/O，验证归一化、会话观察与业务取帧共享同一张新截图。</summary>
public sealed class ScreenshotFrameReuseTests
{
    private static ScreenshotCapture CreateCapture(ExecutionStallMonitor monitor, Func<string, byte[]> read)
    {
        var log = new TestLog();
        var transport = new AdbService("unused-adb", log)
        {
            DeviceTextAsync = (_, _, _) => Task.FromResult(string.Empty),
            DeviceBytesAsync = (args, _, _) => Task.FromResult(read(args[1]))
        };
        monitor.BeginSession();
        return new ScreenshotCapture(new AutomationDevice(transport) { ExecutionObserver = monitor }, log);
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task NormalizedPixels_AreSharedOnlyWithinOneObservation(int width, int height)
    {
        var png = ImageCodec.EncodePng(TestImageFactory.CreateBgra(width, height, 40), width, height);
        ScreenImage? observed = null;
        var monitor = new ExecutionStallMonitor((_, _) => Task.FromResult(false), new TestLog(),
            handleTutorial: (_, data, frame, _) => { observed = frame; return Task.FromResult(data); });
        var reads = 0;
        var capture = CreateCapture(monitor, _ => { reads++; return png; });
        var first = await capture.CaptureAsync("a");
        Assert.Equal((1920, 1080), (first.Screen.Width, first.Screen.Height));
        Assert.Same(observed, first.Screen);

        // 即使回放设备总是返回同一个 PNG 数组，也不能跳过下一次读取或沿用上一帧像素。
        var next = await capture.CaptureAsync("a");
        Assert.Same(observed, next.Screen);
        Assert.NotSame(first.Screen, next.Screen);
        var other = await capture.CaptureAsync("b");
        Assert.Same(observed, other.Screen);
        Assert.NotSame(next.Screen, other.Screen);
        Assert.Equal(3, reads);
    }

    [Fact]
    public async Task LegacyObserver_ReplacingPngDiscardsOriginalPixels()
    {
        var first = TestImageFactory.CreateStageMenuPng();
        var replacement = ImageCodec.EncodePng(TestImageFactory.CreateBgra(1920, 1080, 85), 1920, 1080);
        var monitor = new ExecutionStallMonitor((_, _) => Task.FromResult(false), new TestLog(),
            handleTutorial: (_, _, _, _) => Task.FromResult(replacement));
        var result = await CreateCapture(monitor, _ => first).CaptureAsync("a");
        Assert.Same(replacement, result.Png);
        Assert.Equal((byte)85, result.Screen.Bgra[0]);
    }

    [Fact]
    public async Task Tutorial_OneFrameButtonReturnsPixelsOfFinalCapture()
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        DismantleEntryTests.Paste(pixels, "resources/templates/dialog/button_ok.png", 775, 934);
        TestImageFactory.PasteBlock(pixels, 1920, 1920, 1, 0, 910, 180);
        var tutorial = ImageCodec.EncodePng(pixels, 1920, 1080);
        var transition = ImageCodec.EncodePng(TestImageFactory.CreateBgra(1920, 1080, 35), 1920, 1080);
        var next = TestImageFactory.CreateStageMenuPng();
        var reads = 0;
        var taps = 0;
        ScreenImage? observed = null;
        var handler = new TutorialScreenHandler((_, _) => Task.FromResult(++reads == 1 ? transition : next),
            (_, _, _, _) => { Assert.Equal(0, reads); taps++; return Task.CompletedTask; },
            (frame, _) => { observed = frame; return null; }, new TestLog());
        var monitor = new ExecutionStallMonitor((_, _) => Task.FromResult(false), new TestLog(),
            handleTutorialFrame: handler.HandleFrameAsync);
        var result = await CreateCapture(monitor, _ => tutorial).CaptureAsync("a");
        Assert.Equal(1, taps);
        Assert.Equal(2, reads);
        Assert.Same(next, result.Png);
        Assert.Same(observed, result.Screen);
        Assert.Equal((byte)20, result.Screen.Bgra[0]);
    }

    [Fact]
    public async Task InputBaseline_DoesNotReadOldPngOrOldPixelsAgain()
    {
        var clock = new ManualProgressTime();
        var checks = 0;
        var monitor = new ExecutionStallMonitor((_, _) => { checks++; return Task.FromResult(false); }, new TestLog(), clock);
        monitor.BeginSession();
        var old = ImageCodec.EncodePng(TestImageFactory.CreateBgra(320, 180, 20), 320, 180);
        var frame = await monitor.ObserveFrameAsync("a", old, default);
        monitor.OnInputCompleted("a");
        // 模拟调用方释放旧图数据。基准必须已经独立采样，不能回头读取这些数组。
        Array.Clear(old);
        Array.Clear(frame.Screen!.Bgra);
        clock.Advance(120);
        var sameScene = ImageCodec.EncodePng(TestImageFactory.CreateBgra(320, 180, 20), 320, 180);
        await monitor.OnScreenshotAsync("a", sameScene, default);
        Assert.Equal(1, checks);
    }

    [Theory]
    [InlineData(57, 46, false)]
    [InlineData(58, 45, false)]
    [InlineData(58, 46, true)]
    public void SparseSample_PreservesOriginalSceneChangeBoundaries(int count, byte delta, bool expected)
    {
        var a = new ScreenImage { Width = 32, Height = 18, Bgra = TestImageFactory.CreateBgra(32, 18, 0) };
        var b = new ScreenImage { Width = 32, Height = 18, Bgra = new byte[a.Bgra.Length] };
        for (var i = 0; i < count; i++) b.Bgra[i * 4] = delta;
        Assert.Equal(expected, ExecutionStallMonitor.HasSceneChange(a, b));
    }
}
