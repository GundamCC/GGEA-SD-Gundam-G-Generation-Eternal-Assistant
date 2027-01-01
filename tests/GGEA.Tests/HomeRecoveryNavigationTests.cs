using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Device;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>从导航入口回放旧页、切页和已误入资料页的路径，核对实际出手的帧与落点。</summary>
public sealed class HomeRecoveryNavigationTests
{
    private const string Stage = "resources/templates/stage/title_stage.png";
    private static readonly string Back = MainScreenDetector.DefaultOptions.BackTemplatePath;
    private static readonly string Inactive = MainScreenDetector.DefaultOptions.InactiveTemplatePath;
    private static readonly string Activated = MainScreenDetector.DefaultOptions.ActivatedTemplatePath;

    private static byte[] Frame(int width, params (string Path, int X, int Y)[] assets)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        foreach (var (path, x, y) in assets) DismantleEntryTests.Paste(pixels, path, x, y);
        return TestImageFactory.ThroughResolution(ImageCodec.EncodePng(pixels, 1920, 1080), width);
    }

    private static MainScreenNavigator Navigator(IAdbService adb)
    {
        var log = new TestLog();
        return new MainScreenNavigator(new MainScreenDetector(adb, new TemplateMatcher(), log), adb, log);
    }

    private static async Task<List<int>> Run(FakeAdbService adb, bool strict = false)
    {
        var taps = new List<int>();
        adb.TapFailure = (_, _) => { taps.Add(adb.ScreenshotCount); return null; };
        var navigator = Navigator(adb);
        Assert.True(strict
            ? await navigator.RecoverAfterFailureAsync("s", 15000, 0, 165, 1032, default, 1)
            : await navigator.RecoverAsync("s", 15000, 0, 165, 1032, pollIntervalMs: 1));
        return taps;
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task FailureRecoveryCancelsDevelopmentLayersBeforeLeavingMap(int width, int height)
    {
        // 诊断包只记录了开发确认和警告，按取消后的退回顺序回放。未指定本地包时沿用上锁警告样本。
        var warning = RequestDiagnosticReplay.MultiPrototypeFrame("final.png", width, height)
            ?? Frame(width, ("Fixtures/Develop/locked_off.png", 0, 0));
        var confirm = RequestDiagnosticReplay.MultiPrototypeFrame("before-click.png", width, height)
            ?? Frame(width, ("Fixtures/Develop/locked_confirm.png", 0, 0));
        var detail = Frame(width, ("resources/templates/develop/delivery/unit_detail.png", 108, 32),
            ("resources/templates/develop/delivery/cancel.png", 718, 960));
        var map = Frame(width, ("resources/templates/develop/title_develop.png", 219, 19), (Back, 30, 12));
        var home = Frame(width, (Activated, 20, 978));
        var adb = new FakeAdbService(warning);
        adb.EnqueueScreenshots(warning, Frame(width), confirm, confirm, detail, detail, map, home, home);
        Assert.Equal(new[] { 1, 4, 6, 8, 9 }, await Run(adb, strict: true));
        Assert.All(adb.Taps.Take(3), tap =>
        {
            Assert.InRange(tap.X, 740, 790);
            Assert.InRange(tap.Y, 965, 1015);
        });
        Assert.InRange(adb.Taps[3].X, 0, 225);
        Assert.Equal((165, 1032), adb.Taps[4]);
        Assert.Equal(10, adb.ScreenshotCount);
    }

    [Fact]
    public async Task DevelopmentWarningBlocksUnderlyingNavigationAndReadOnlyWaitNeverCancels()
    {
        var home = Frame(1920, (Activated, 20, 978));
        var warning = Frame(1920, ("Fixtures/Develop/locked_on.png", 0, 0));
        var readOnly = new FakeAdbService(warning);
        readOnly.EnqueueScreenshots(home);
        Assert.True(await Navigator(readOnly).WaitForMainScreenAsync("s", 10000, 1));
        Assert.Empty(readOnly.Taps);

        // 只有通用按钮不能判定开发页。警告取消键尚未亮起或点击后旧帧重现时，底栏也不可点。
        var obscured = ImageCodec.DecodePng(warning);
        TestImageFactory.PasteBlock(obscured.Bgra, 1920, 425, 160, 555, 911, 20);
        DismantleEntryTests.Paste(obscured.Bgra, Inactive, 27, 984);
        var loading = ImageCodec.EncodePng(obscured.Bgra, 1920, 1080);
        var adb = new FakeAdbService(Frame(1920, ("resources/templates/common/button_cancel.png", 587, 934),
            ("resources/templates/develop/button/button_execute.png", 965, 934)));
        adb.EnqueueScreenshots(loading, warning, loading, Frame(1920, (Back, 30, 12)), home, home);
        Assert.Equal(new[] { 3, 6 }, await Run(adb));
        Assert.InRange(adb.Taps[0].X, 740, 790);
        Assert.InRange(adb.Taps[0].Y, 965, 1015);
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task FailureRecoveryCancelsPendingSkipOnOnlyActionableFrame(int width, int height)
    {
        var pending = RequestDiagnosticReplay.SkipFrame("final.png", width, height)
            ?? Frame(width, ("Fixtures/Base/capture_preview.png", 0, 0));
        var adb = new FakeAdbService(Frame(width));
        var home = Frame(width, (Activated, 20, 978));
        adb.EnqueueScreenshots(pending, Frame(width), Frame(width, (Inactive, 27, 984)), home, home);
        Assert.Equal(new[] { 2, 4, 5 }, await Run(adb, strict: true));
        Assert.InRange(adb.Taps[0].X, 766, 778);
        Assert.InRange(adb.Taps[0].Y, 844, 856);
        Assert.All(adb.Taps.Skip(1), tap => Assert.True(tap.Y > 950));
        Assert.Equal(6, adb.ScreenshotCount);
    }

    [Fact]
    public async Task PendingSkipNeedsQuantityControlsAndApArrowAndActiveRecovery()
    {
        var home = Frame(1920, (Activated, 20, 978));
        var pending = Frame(1920, ("Fixtures/Base/capture_preview.png", 0, 0));
        var readOnly = new FakeAdbService(pending);
        readOnly.EnqueueScreenshots(home);
        Assert.True(await Navigator(readOnly).WaitForMainScreenAsync("s", 10000, 1));
        Assert.Empty(readOnly.Taps);

        // 第一帧有双按钮和余额但没有次数控件。第二帧只有 AP 下降箭头缺失。
        var other = Frame(1920, ("Fixtures/ApConsumption/sortie_dialog.png", 561, 206));
        var noArrow = ImageCodec.DecodePng(pending);
        for (var y = 592; y <= 638; y++) Array.Clear(noArrow.Bgra, (y * 1920 + 1250) * 4, 192 * 4);
        var adb = new FakeAdbService(other);
        adb.EnqueueScreenshots(ImageCodec.EncodePng(noArrow.Bgra, 1920, 1080), pending, pending, home, home);
        Assert.Equal(new[] { 3, 5 }, await Run(adb));
        Assert.InRange(adb.Taps[0].X, 766, 778);
        Assert.InRange(adb.Taps[0].Y, 844, 856);
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task UpgradeStageFadesWithoutSendingBackToAvatar(int width, int height)
    {
        var adb = new FakeAdbService(Frame(width, (Inactive, 27, 984)));
        var before = HomeRecoveryReplay.Frame("before-click.png", width, height) ??
            Frame(width, ("resources/templates/stage/upgrade_stage.png", 218, 16), (Back, 40, 12));
        var transition = HomeRecoveryReplay.Frame("after-click.png", width, height) ?? Frame(width);
        var home = Frame(width, (Activated, 20, 978));
        adb.EnqueueScreenshots(before, transition, home, home);
        Assert.Equal(new[] { 1, 4 }, await Run(adb));
        Assert.All(adb.Taps, tap => Assert.True(tap.Y > 950));
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task ProfileNeedsArrowAndReturnsOnlyOnceAfterTransition(int width, int height)
    {
        var profile = HomeRecoveryReplay.Frame("frame.png", width, height);
        if (profile is null) return;
        var masked = ImageCodec.DecodePng(profile);
        for (var y = 0; y < 112; y++) Array.Clear(masked.Bgra, y * masked.Width * 4, 225 * 4);
        var adb = new FakeAdbService(ImageCodec.EncodePng(masked.Bgra, masked.Width, masked.Height));
        var home = Frame(width, (Activated, 20, 978));
        adb.EnqueueScreenshots(HomeRecoveryReplay.Frame("after-click.png", width, height)!, profile,
            HomeRecoveryReplay.Frame("final.png", width, height)!, home, home);
        Assert.Equal(new[] { 3, 5 }, await Run(adb, strict: true));
        // 资料页命中的是 history_back 的箭头中心，通用返回按钮的外框在本页未命中。
        Assert.Equal((122, 48), adb.Taps[0]);
        Assert.Equal((165, 1032), adb.Taps[1]);
        Assert.Equal(6, adb.ScreenshotCount);
    }

    [Fact]
    public async Task SamePageWithFooterGoneDoesNotInterruptHome()
    {
        var adb = new FakeAdbService(Frame(1920, (Stage, 219, 12), (Inactive, 27, 984)));
        var home = Frame(1920, (Activated, 20, 978));
        adb.EnqueueScreenshots(Frame(1920, (Stage, 219, 12), (Back, 30, 12)), home, home);
        Assert.Equal(new[] { 1, 3 }, await Run(adb));
    }

    [Fact]
    public async Task ExpiredCaptureCannotConsumeThePagesOnlyReturn()
    {
        var menu = Frame(1920, (Stage, 219, 12), (Back, 30, 12));
        var home = Frame(1920, (Activated, 20, 978));
        var adb = new FakeAdbService(menu)
        {
            BeforeScreenshotAsync = (n, ct) => n == 1 ? Task.Delay(2100, ct) : Task.CompletedTask
        };
        adb.EnqueueScreenshots(menu, home, home);
        Assert.Equal(new[] { 2, 3 }, await Run(adb));
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task SlowBackFromPreparationUsesOneFreshDeviceFrame(int width)
    {
        // 从准备页取图到设备预检约 2.2 秒。故障包止于准备页，回到主页后的画面复用已有素材。
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_SLOW_BACK_ZIP");
        var original = Environment.GetEnvironmentVariable("GGEA_TEST_SLOW_BACK_PNG");
        byte[] Raw(byte[] png) => TestImageFactory.DevicePng(png, width);
        byte[] Preparation(string entry)
        {
            if (width == 1280 && !string.IsNullOrWhiteSpace(original)) return File.ReadAllBytes(original);
            if (string.IsNullOrWhiteSpace(path)) return Raw(Frame(1920, (Back, 40, 14),
                ("resources/templates/stage/sortie/sortie.png", 1491, 927),
                ("resources/templates/stage/sortie/button_auto-form.png", 1148, 973)));
            using var zip = ZipFile.OpenRead(path);
            using var stream = (zip.GetEntry(entry) ?? throw new InvalidDataException(entry)).Open();
            using var png = new MemoryStream();
            stream.CopyTo(png);
            return Raw(png.ToArray());
        }
        var home = Raw(Frame(1920, (Activated, 20, 978)));
        var inputs = await RunDevice([Preparation("frame.png"), Preparation("recovery.png"),
            Preparation("final.png"), home, home, home], slowFrame: 2, strict: true);
        Assert.Equal(new[] { 3, 5 }, inputs.Select(input => input.Frame));
        var point = new GameResolution(width, width * 9 / 16).ToDevice(122, 51);
        var command = inputs[0].Command.Split(' ');
        Assert.InRange(int.Parse(command[^2]), point.X - 2, point.X + 2);
        Assert.InRange(int.Parse(command[^1]), point.Y - 2, point.Y + 2);
    }

    [Theory]
    [InlineData("home")]
    [InlineData("missing-arrow")]
    [InlineData("other-page")]
    public async Task SlowBackDiscardsExpiredInputOnAnUnconfirmedDestination(string destination)
    {
        var menu = Frame(1920, (Stage, 219, 12), (Back, 30, 12));
        var home = Frame(1920, (Activated, 20, 978));
        var fresh = destination switch
        {
            "home" => Frame(1920, (Stage, 219, 12), (Back, 30, 12), (Activated, 20, 978)),
            "missing-arrow" => Frame(1920, (Stage, 219, 12)),
            _ => Frame(1920, ("resources/templates/develop/title_develop.png", 219, 19), (Back, 30, 12))
        };
        var inputs = await RunDevice([menu, menu, fresh, home, home, home], slowFrame: 2, strict: true);
        Assert.EndsWith("input tap 165 1032", Assert.Single(inputs).Command);
    }

    [Fact]
    public async Task DeviceVetoesPageChangesWithoutRequiringTwoFramesOfTheArrow()
    {
        var menu = Frame(1920, (Stage, 219, 12), (Back, 30, 12));
        var home = Frame(1920, (Activated, 20, 978));
        var transition = HomeRecoveryReplay.Frame("after-click.png", 1920, 1080) ?? Frame(1920);
        // 两次预检分别见到主页和过渡帧。第三次预检只有原标题，箭头已消失。
        byte[][] frames = [menu, home, menu, transition, menu, Frame(1920, (Stage, 219, 12)), home, home, home];
        var inputs = await RunDevice(frames);
        Assert.Equal(new[] { 6, 8 }, inputs.Select(input => input.Frame));
        Assert.Contains("input tap 112 ", inputs[0].Command);
        Assert.EndsWith("input tap 165 1032", inputs[1].Command);
    }

    [Theory]
    [InlineData(1280, 720, 81, 32)]
    [InlineData(1600, 900, 102, 40)]
    [InlineData(1920, 1080, 122, 48)]
    [InlineData(2560, 1440, 163, 64)]
    public async Task DeviceUsesProfileArrowOnlyAfterRealTransition(int width, int height, int x, int y)
    {
        var profile = HomeRecoveryReplay.Frame("frame.png", 1920, 1080);
        if (profile is null) return;
        byte[] Raw(byte[] png) => width == 1920 ? png : ResolutionReplay.DevicePng(png, width, height);
        var start = Raw(Frame(1920, (Inactive, 27, 984)));
        var before = Raw(HomeRecoveryReplay.Frame("before-click.png", 1920, 1080)!);
        var transition = Raw(HomeRecoveryReplay.Frame("after-click.png", 1920, 1080)!);
        var masked = ImageCodec.DecodePng(profile);
        for (var row = 0; row < 112; row++) Array.Clear(masked.Bgra, row * masked.Width * 4, 225 * 4);
        var noArrow = Raw(ImageCodec.EncodePng(masked.Bgra, masked.Width, masked.Height));
        var player = Raw(profile);
        var home = Raw(Frame(1920, (Activated, 20, 978)));
        // 发送前的预检只能看到资料页标识，按钮仅第一帧可见。发送后资料页残留不重发。
        var inputs = await RunDevice([start, start, before, transition, player, noArrow, player, home, home, home]);
        Assert.Equal(new[] { 2, 6, 9 }, inputs.Select(input => input.Frame));
        Assert.Equal($"-s s shell input tap {x} {y}", inputs[1].Command);
    }

    private static async Task<List<(int Frame, string Command)>> RunDevice(byte[][] frames,
        int slowFrame = 0, bool strict = false)
    {
        var i = 0;
        var inputs = new List<(int Frame, string Command)>();
        var transport = new AdbService("adb.exe", new TestLog())
        {
            DeviceBytesAsync = async (_, _, ct) =>
            {
                if (i + 1 == slowFrame) await Task.Delay(2100, ct);
                return frames[i++];
            },
            DeviceTextAsync = (args, _, _) =>
            {
                if (args.Contains("input")) inputs.Add((i, string.Join(" ", args)));
                return Task.FromResult("");
            }
        };
        var navigator = Navigator(new AutomationDevice(transport));
        Assert.True(strict
            ? await navigator.RecoverAfterFailureAsync("s", 15000, 0, 165, 1032, default, 1)
            : await navigator.RecoverAsync("s", 15000, 0, 165, 1032, pollIntervalMs: 1));
        Assert.Equal(frames.Length, i);
        return inputs;
    }
}
