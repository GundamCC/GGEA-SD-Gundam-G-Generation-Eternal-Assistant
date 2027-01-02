using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Device;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>入口回放只替换设备传输。用户诊断包保留在本机，未指定时用项目原有字形组成测试帧。</summary>
public sealed class AnnouncementReplayTests
{
    private const string Close = "resources/templates/common/close.png";
    private const string Move = "resources/templates/base/character_requests/source_move.png";
    private const string Title = "resources/templates/home/announcement.png";

    private static byte[] Frame(byte background, params (string Path, int X, int Y)[] controls)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, background);
        foreach (var (path, x, y) in controls) DismantleEntryTests.Paste(pixels, path, x, y);
        return ImageCodec.EncodePng(pixels, 1920, 1080);
    }

    private static byte[] Promotion(byte background) => Frame(background, (Close, 591, 933), (Move, 1018, 955));
    private static byte[] Home() => Frame(20, (MainScreenDetector.DefaultOptions.ActivatedTemplatePath, 20, 978));

    private static byte[] Read(string name, int width)
    {
        if (Environment.GetEnvironmentVariable("GGEA_TEST_ANNOUNCEMENT_ZIP") is not { Length: > 0 } path)
            return TestImageFactory.DevicePng(name switch
            {
                "before-click.png" => Promotion(20),
                "frame.png" => Promotion(90),
                _ => Frame(20)
            }, width);
        using var archive = ZipFile.OpenRead(path);
        using var entry = (archive.GetEntry(name) ?? throw new InvalidDataException(name)).Open();
        using var data = new MemoryStream();
        entry.CopyTo(data);
        return TestImageFactory.DevicePng(data.ToArray(), width);
    }

    private static AnnouncementSequence Notices(AutomationService automation, int waitMs = 0) =>
        new GameEntryService(automation, automation.Log).CreateAnnouncements(Close, Title, waitMs)!;

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task DailyEntry_ClosesBothPromotionsOnTheirOnlyActionableFrame(int width)
    {
        var first = Read("before-click.png", width);
        var connecting = Read("after-click.png", width);
        var second = Read("frame.png", width);
        // 包中最后一帧仍在福袋页，第二次关闭后的主页由现有激活按钮补足。
        var home = TestImageFactory.DevicePng(Home(), width);
        // 真实设备层每次下发前另取一帧核对显示屏和分辨率。遮掉预检帧的按钮，不能借它二次识别。
        byte[] Preflight(byte[] png)
        {
            var frame = ImageCodec.DecodePng(png);
            Array.Clear(frame.Bgra, frame.Width * (frame.Height * 5 / 6) * 4, frame.Width * (frame.Height / 6) * 4);
            return ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height);
        }
        var frames = new[] { first, Preflight(first), connecting, second, Preflight(second), home, home, home };
        var reads = 0;
        var taps = new List<(int Frame, int X, int Y)>();
        var log = new TestLog();
        var transport = new AdbService("adb.exe", log)
        {
            DeviceBytesAsync = (_, _, _) => Task.FromResult(frames[reads++]),
            DeviceTextAsync = (args, _, _) =>
            {
                if (args.Contains("tap")) taps.Add((reads, int.Parse(args[^2]), int.Parse(args[^1])));
                return Task.FromResult("");
            }
        };
        var device = new AutomationDevice(transport);
        using var automation = new AutomationService(device, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
        var navigator = new MainScreenNavigator(automation.NavigationHome, device, log);
        Assert.True(await navigator.EnterHomeAsync("replay", 15000, 0, (165, 1032), Notices(automation),
            default, pollIntervalMs: 1));
        Assert.Equal(8, reads);
        var size = new GameResolution(width, width * 9 / 16);
        var close = size.ToDevice(772, 994);
        var activate = size.ToDevice(165, 1032);
        Assert.Equal(new[] { (2, close.X, close.Y), (5, close.X, close.Y), (7, activate.X, activate.Y) }, taps);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Entrance_StaleFramesAndTransientHome_DoNotRepeatOrFinishEarly(bool login)
    {
        var first = Read("before-click.png", 1920);
        var second = Read("frame.png", 1920);
        var home = Home();
        var adb = new FakeAdbService(first);
        adb.EnqueueScreenshots(first, home, second, second, home, home, home);
        // 旧帧、短暂露出的主页、另一张同位置宣传页，再等网络加载完成。
        long[] ticks = [0, 200, 900, 1400, 1800, 4300, 5500, 5800];
        adb.ReadActiveTick = () => ticks[Math.Max(0, adb.ScreenshotCount - 1)];
        var clicks = new List<int>();
        adb.TapFailure = (_, _) => { clicks.Add(adb.ScreenshotCount); return null; };
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
        var navigator = new MainScreenNavigator(automation.NavigationHome, adb, log);
        Assert.True(await navigator.EnterHomeAsync("s", 15000, 0, login ? null : (165, 1032), Notices(automation, 4000),
            default, pollIntervalMs: 1));
        Assert.Equal(login ? new[] { 1, 4 } : new[] { 1, 4, 7 }, clicks);
        Assert.Equal(login ? 7 : 8, adb.ScreenshotCount);
    }

    [Fact]
    public async Task DailyEntry_LateOfferAfterHomeTap_ClosesWithoutRepeatingHome()
    {
        var home = Home();
        var adb = new FakeAdbService(home);
        adb.EnqueueScreenshots(Promotion(20), Promotion(100), home);
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
        var navigator = new MainScreenNavigator(automation.NavigationHome, adb, log);
        Assert.True(await navigator.EnterHomeAsync("s", 15000, 0, (165, 1032), Notices(automation), default, pollIntervalMs: 1));
        Assert.Equal(new[] { (165, 1032), (772, 994), (772, 994) }, adb.Taps);
        Assert.Equal(4, adb.ScreenshotCount);
    }

    [Fact]
    public async Task Preflight_ReturnToHomeRevokesPromotionTap()
    {
        var first = Read("before-click.png", 1920);
        var log = new TestLog();
        var home = Frame(105, (MainScreenDetector.DefaultOptions.ActivatedTemplatePath, 20, 978));
        var transport = new AdbService("adb.exe", log)
        {
            DeviceBytesAsync = (_, _, _) => Task.FromResult(home),
            DeviceTextAsync = (args, _, _) =>
            {
                Assert.DoesNotContain("tap", args);
                return Task.FromResult("");
            }
        };
        using var automation = new AutomationService(new AutomationDevice(transport), new TemplateMatcher(), log);
        var result = await Notices(automation).HandleAsync("replay", ImageCodec.DecodePng(first), false, default);
        Assert.Equal(GlobalScreenResult.Blocked, result);
    }

    [Fact]
    public async Task DailyEntry_AnnouncementsStillAllowedAfterLeavingSubpage()
    {
        var home = Home();
        var adb = new FakeAdbService(Frame(20, (MainScreenDetector.DefaultOptions.InactiveTemplatePath, 27, 984)));
        adb.EnqueueScreenshots(Promotion(20), Promotion(100), home, home);
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
        var navigator = new MainScreenNavigator(automation.NavigationHome, adb, log);
        Assert.True(await navigator.EnterHomeAsync("s", 15000, 0, (165, 1032), Notices(automation), default, pollIntervalMs: 1));
        Assert.Equal(new[] { (155, 1030), (772, 994), (772, 994), (165, 1032) }, adb.Taps);
        Assert.Equal(5, adb.ScreenshotCount);
    }

    [Fact]
    public async Task Login_HomeBeforeDelayedPromotion_MustStillCheckNextFrame()
    {
        var home = Frame(171, (MainScreenDetector.DefaultOptions.ActivatedTemplatePath, 20, 978));
        var adb = new FakeAdbService(home);
        adb.EnqueueScreenshots(Promotion(20), home);
        adb.ReadActiveTick = () => adb.ScreenshotCount < 3 ? 0 : 5000;
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
        var navigator = new MainScreenNavigator(automation.NavigationHome, adb, log);
        Assert.True(await navigator.EnterHomeAsync("s", 15000, 0, null, Notices(automation, 4000), default, pollIntervalMs: 1));
        Assert.Equal((772, 994), Assert.Single(adb.Taps));
        Assert.Equal(3, adb.ScreenshotCount);
    }

    [Fact]
    public async Task NeverAuthorizesAnIsolatedCloseWrongLabelOrWrongRow()
    {
        var adb = new FakeAdbService(Frame(20));
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        var notices = Notices(automation);
        foreach (var png in new[]
        {
            Frame(20, (Close, 591, 933)),
            Frame(20, (Title, 891, 30), (Close, 591, 933)),
            Frame(20, (Close, 591, 933), (Move, 1018, 730)),
            Frame(20, (Close, 591, 933), (Close, 967, 933)),
            Frame(20, (Move, 1018, 955)),
            Frame(171, (Close, 779, 933)),
            Frame(20, (Close, 779, 933))
        })
            Assert.NotEqual(GlobalScreenResult.ActionSent, await notices.HandleAsync("s", ImageCodec.DecodePng(png), false, default));
        Assert.Empty(adb.Taps);
    }

    [Fact]
    public async Task Login_VerificationAndCancellationTakePrecedence_ReadOnlyWaitNeverCloses()
    {
        var ad = Promotion(20);
        var adb = new FakeAdbService(ad);
        adb.EnqueueScreenshots(ad, Home());
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
        var navigator = new MainScreenNavigator(automation.NavigationHome, adb, log);
        Assert.False(await navigator.EnterHomeAsync("s", 15000, 0, null, Notices(automation), default,
            (_, _) => Task.FromResult(true)));
        Assert.True(await navigator.WaitForMainScreenAsync("s", 15000, 1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Notices(automation).HandleAsync("s", ImageCodec.DecodePng(ad), false, new CancellationToken(true)));
        Assert.Equal(3, adb.ScreenshotCount);
        Assert.Empty(adb.Taps);
    }
}
