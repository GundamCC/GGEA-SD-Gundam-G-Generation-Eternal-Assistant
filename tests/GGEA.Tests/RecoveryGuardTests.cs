using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

/// <summary>只替换恢复时钟，不连接模拟器。回放连线错误、返回主页与输入前循环保护。</summary>
public sealed class RecoveryGuardTests
{
    [Fact]
    public async Task ConnectionDialog_OnlyFreshNormalHomeEndsWait()
    {
        using var template = new JapaneseErrorTemplate();
        var error = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Navigation/ja-connection-error.png"));
        var adb = new FakeAdbService(error);
        var log = new TestLog();
        var matcher = new TemplateMatcher();
        var detector = new ConnectionErrorDetector(adb, matcher, log, template.FileName);
        var path = MainScreenDetector.DefaultOptions.ActivatedTemplatePath;
        var home = new MainScreenDetector(adb, matcher, log, MainScreenDetector.DefaultOptions with
        {
            ActivatedTemplatePath = ConfigService.ResolvePath(path)
        });
        var reason = detector.ReadReason(ImageCodec.DecodePng(error), default);
        Assert.Equal(NetworkRecovery.Transient, reason);
        adb.EnqueueScreenshots(ImageCodec.EncodePng(TestImageFactory.CreateBgra(1920, 1080, 20), 1920, 1080),
            TestImageFactory.StageFrame(path, 20, 978));
        var waits = new List<int>();
        var result = await NetworkRecovery.WaitAsync(reason!, async ct =>
        {
            var frame = ImageCodec.DecodePng(await adb.ScreenshotAsync("replay", ct));
            return new NetworkRecovery.Observation(detector.ReadReason(frame, ct, strict: true), home.IsMainScreen(frame, ct));
        }, default, (ms, _) => { waits.Add(ms); return Task.CompletedTask; });
        Assert.Null(result);
        Assert.Equal(new[] { 2000, 5000, 10000 }, waits);
        Assert.Equal(3, adb.ScreenshotCount);
        Assert.Empty(adb.Taps);
    }

    // 放在资源目录外，避免当前语言设置把日文标题解析成中文模板。
    private sealed class JapaneseErrorTemplate : IDisposable
    {
        internal string FileName { get; } = Path.Combine(Path.GetTempPath(), $"ggea-error-{Guid.NewGuid():N}.png");
        internal JapaneseErrorTemplate() =>
            File.Copy(Path.Combine(AppContext.BaseDirectory, "resources/ja/templates/entry/connection_error.png"), FileName);
        public void Dispose() => File.Delete(FileName);
    }

    [Theory]
    [InlineData(null, 4)]
    [InlineData("日期更新", 1)]
    [InlineData("游戏数据更新", 1)]
    public async Task UnknownOrUpdate_DoesNotResume(string? error, int expected)
    {
        var waits = new List<int>();
        // 即便弹窗后方仍露出主页按钮，更新也必须优先于主页。
        var result = await NetworkRecovery.WaitAsync(NetworkRecovery.Transient,
            _ => Task.FromResult(new NetworkRecovery.Observation(error, error is not null)), default,
            (ms, _) => { waits.Add(ms); return Task.CompletedTask; });
        Assert.Equal(error ?? NetworkRecovery.Transient, result);
        Assert.Equal(expected, waits.Count);
        if (error is null) Assert.Equal(new[] { 2000, 5000, 10000, 15000 }, waits);
        else Assert.Equal(error, await NetworkRecovery.WaitAsync(error, _ => throw new InvalidOperationException(),
            default, (_, _) => throw new InvalidOperationException()));
    }

    [Fact]
    public async Task CancellationDuringDelay_DoesNotReadAnotherFrame()
    {
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NetworkRecovery.WaitAsync(
            NetworkRecovery.Transient, _ => throw new InvalidOperationException(), cancel.Token,
            (_, _) => { cancel.Cancel(); return Task.CompletedTask; }));
    }

    [Fact]
    public async Task Tutorial_FirstFrameOkIsUsedOnceAndPlainDialogIsIgnored()
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        DismantleEntryTests.Paste(pixels, "resources/templates/dialog/button_ok.png", 775, 934);
        var plain = ImageCodec.EncodePng(pixels, 1920, 1080);
        TestImageFactory.PasteBlock(pixels, 1920, 1920, 1, 0, 910, 180);
        var tutorial = ImageCodec.EncodePng(pixels, 1920, 1080);
        var reads = 0;
        var taps = 0;
        var handler = new TutorialScreenHandler((_, _) => Task.FromResult(++reads == 1 ? tutorial : plain),
            (_, _, _, _) => { Assert.Equal(0, reads); taps++; return Task.CompletedTask; },
            (_, _) => null, new TestLog());
        Assert.Same(plain, await handler.HandleAsync("s", plain, ImageCodec.DecodePng(plain), default));
        Assert.Same(plain, await handler.HandleAsync("s", tutorial, ImageCodec.DecodePng(tutorial), default));
        Assert.Equal(1, taps);
    }

    private static ExecutionStallMonitor StartMonitor()
    {
        var monitor = new ExecutionStallMonitor((_, _) => Task.FromResult(false), new TestLog());
        monitor.BeginSession();
        return monitor;
    }

    private static byte[] CountFrame(int count)
    {
        using var frame = new Mat(120, 320, MatType.CV_8UC3, Scalar.Black);
        Cv2.PutText(frame, count.ToString(), new Point(20, 30), HersheyFonts.HersheySimplex, 0.5, Scalar.White);
        return frame.ToBytes(".png");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Smoke")]
    public void BeforeTap_BlocksOnlyTwelfthIdenticalOrAlternatingStep(bool alternating)
    {
        var monitor = StartMonitor();
        var a = CountFrame(1);
        var b = CountFrame(2);
        void Tap(int step)
        {
            var second = alternating && step % 2 == 0;
            monitor.BeforeTap("one", second ? 400 : 100, 200, second ? b : a);
        }
        for (var i = 1; i <= 11; i++) Tap(i);
        Assert.Throws<InvalidOperationException>(() => Tap(12));
    }

    [Fact]
    public void SmallNumberChange_AndOtherSerial_DoNotTripGuard()
    {
        var monitor = StartMonitor();
        var fixedFrame = CountFrame(1);
        for (var i = 1; i <= 11; i++)
        {
            monitor.BeforeTap("one", 100, 200, fixedFrame);
            monitor.BeforeTap("two", 100, 200, fixedFrame);
        }
        monitor.ResetTapHistory("two");
        monitor.BeforeTap("two", 100, 200, fixedFrame);
        Assert.Throws<InvalidOperationException>(() => monitor.BeforeTap("one", 100, 200, fixedFrame));
        for (var i = 2; i <= 30; i++) monitor.BeforeTap("two", 100, 200, CountFrame(i));
    }
}
