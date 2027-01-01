using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed class ChallengePreparationRecoveryTests
{
    private const string PreparationZip = "GGEA_TEST_CHALLENGE_PREPARATION_ZIP";
    private const string ExpertZip = "GGEA_TEST_EXPERT_PREPARATION_ZIP";
    private const string Sortie = "resources/templates/stage/sortie/";
    private static readonly string Back = MainScreenDetector.DefaultOptions.BackTemplatePath;
    private static readonly string Activated = MainScreenDetector.DefaultOptions.ActivatedTemplatePath;
    private static readonly string Inactive = MainScreenDetector.DefaultOptions.InactiveTemplatePath;

    private static byte[] Frame(int width, params (string Path, int X, int Y)[] assets)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        foreach (var (path, x, y) in assets) DismantleEntryTests.Paste(pixels, path, x, y);
        return TestImageFactory.ThroughResolution(ImageCodec.EncodePng(pixels, 1920, 1080), width);
    }

    private static byte[]? Replay(string variable, string file, int width)
    {
        var path = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(path)) return null;
        using var zip = ZipFile.OpenRead(path);
        using var stream = (zip.GetEntry(file) ?? throw new InvalidDataException(file)).Open();
        using var png = new MemoryStream();
        stream.CopyTo(png);
        return TestImageFactory.ThroughResolution(png.ToArray(), width);
    }

    private static MainScreenNavigator Navigator(FakeAdbService adb)
    {
        var log = new TestLog();
        return new MainScreenNavigator(new MainScreenDetector(adb, new TemplateMatcher(), log), adb, log);
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task ActiveRecoveryLeavesPreparationOnceAndUsesStageFooter(int width)
    {
        var ready = Replay(PreparationZip, "frame.png", width) ?? Frame(width,
            (Back, 40, 14), (Sortie + "button_sortie.png", 1492, 927), (Sortie + "button_auto-form.png", 1148, 973));
        var page = new ChallengePreparationPage();
        foreach (var name in new[] { "before-click.png", "first-failure.png", "recovery.png", "final.png" })
        {
            var frame = ImageCodec.DecodePng(Replay(PreparationZip, name, width) ?? ready);
            var hit = Assert.IsType<TemplateMatchResult>(page.Read(frame, default));
            Assert.InRange(hit.CenterX, 1672, 1676);
            Assert.InRange(hit.CenterY, 988, 992);
        }
        if (Replay(PreparationZip, "after-click.png", width) is { } flash)
            Assert.Null(page.Read(ImageCodec.DecodePng(flash), default));

        // 故障包止于准备页。退出后的选关页用另一份真实挑战截图或对应底栏模拟。
        var stage = Replay("GGEA_TEST_CHALLENGE_BADGE_ZIP", "frame.png", width) ?? Frame(width, (Inactive, 27, 981));
        var home = Frame(width, (Activated, 20, 978));
        var adb = new FakeAdbService(ready);
        adb.EnqueueScreenshots(ready, Frame(width, (Back, 40, 14)), stage, stage, home, home);
        var sent = new List<int>();
        adb.TapFailure = (_, _) => { sent.Add(adb.ScreenshotCount); return null; };
        Assert.True(await Navigator(adb).RecoverAfterFailureAsync("s", 15000, 0, 165, 1032, default, 1));
        Assert.Equal(new[] { 1, 4, 6 }, sent);
        Assert.InRange(adb.Taps[0].X, 120, 124);
        Assert.InRange(adb.Taps[0].Y, 49, 53);
        Assert.InRange(adb.Taps[1].X, 150, 160);
        Assert.True(adb.Taps[1].Y > 975);
        Assert.Equal((165, 1032), adb.Taps[2]);
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public void PreparationNeedsBothLiveLabelsAndAnEmptyCostArea(int width)
    {
        var sortie = (Sortie + "button_sortie.png", 1492, 927);
        var auto = (Sortie + "button_auto-form.png", 1148, 973);
        var page = new ChallengePreparationPage();
        ScreenImage Read(params (string, int, int)[] buttons) => ImageCodec.DecodePng(Frame(width, buttons));
        Assert.NotNull(page.Read(Read(sortie, auto), default));
        Assert.Null(page.Read(Read(auto), default));
        Assert.Null(page.Read(Read(sortie), default));
        Assert.Null(page.Read(Read((Sortie + "sortie.png", 1491, 924), auto), default));
        Assert.Null(page.Read(Read((Sortie + "button_sortie_preparations.png", 1492, 932), auto), default));

        var masked = Read(sortie, auto);
        for (var i = 0; i < masked.Bgra.Length; i++) if (i % 4 != 3) masked.Bgra[i] /= 2;
        Assert.Null(page.Read(masked, default));
        var cost = Read(sortie, auto);
        TestImageFactory.PasteBlock(cost.Bgra, 1920, 32, 32, 1594, 1000, 40);
        Assert.Null(page.Read(cost, default));
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task ApPreparationReturnsOnceWithoutGrantingSortieRetry(int width)
    {
        var auto = (Sortie + "button_auto-form.png", 1148, 973);
        var paid = (Sortie + "sortie.png", 1491, 927);
        var ready = Replay(ExpertZip, "recovery.png", width) ?? Frame(width, (Back, 40, 14), paid, auto);
        var page = new ChallengePreparationPage();
        foreach (var name in new[] { "before-click.png", "frame.png", "recovery.png", "final.png" })
        {
            var frame = ImageCodec.DecodePng(Replay(ExpertZip, name, width) ?? ready);
            Assert.True(page.IsApPreparation(frame, default), name);
            Assert.Null(ChallengeSortieRetry.Create(frame, default));
        }
        // 诊断包里的按压光效不能授权操作。无返回箭头的准备页、只有箭头的过渡页也不能授权。
        var pressed = Replay(ExpertZip, "after-click.png", width) ?? Frame(width, (Back, 40, 14), auto);
        Assert.False(page.IsApPreparation(ImageCodec.DecodePng(pressed), default));
        var noBack = Frame(width, paid, auto);
        var arrow = Frame(width, (Back, 40, 14));
        var stage = Frame(width, (Inactive, 27, 981));
        var home = Frame(width, (Activated, 20, 978));
        var adb = new FakeAdbService(pressed);
        // 包内未录到成功返回，使用随包按钮模拟后续底栏。首次可操作帧只出现一次，随后箭头消失。
        adb.EnqueueScreenshots(noBack, ready, noBack, arrow, stage, home, home);
        var sent = new List<int>();
        adb.TapFailure = (_, _) => { sent.Add(adb.ScreenshotCount); return null; };
        Assert.True(await Navigator(adb).RecoverAfterFailureAsync("s", 15000, 0, 165, 1032, default, 1));
        Assert.Equal(new[] { 3, 6, 7 }, sent);
        Assert.InRange(adb.Taps[0].X, 120, 124);
        Assert.InRange(adb.Taps[0].Y, 49, 53);
        Assert.InRange(adb.Taps[1].X, 150, 160);
        Assert.Equal((165, 1032), adb.Taps[2]);
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task DepartureKeepsLoadBudgetAndChecksStageWithoutSpendingAgain(int width)
    {
        var ready = Replay(ExpertZip, "frame.png", width) ?? Frame(width, (Back, 40, 14),
            (Sortie + "sortie.png", 1491, 927), (Sortie + "button_auto-form.png", 1148, 973));
        var pressed = Replay(ExpertZip, "after-click.png", width) ?? Frame(width);
        var late = Replay(ExpertZip, "recovery.png", width) ?? ready;
        var last = Replay(ExpertZip, "final.png", width) ?? late;
        foreach (var hard in new[] { true, false })
        {
            using var scene = new AutoProgressFlowTests.Scene();
            var clock = new ManualProgressTime();
            var adb = scene.Adb;
            var frames = new Queue<byte[]>([pressed, ready, Frame(width), late, last, ready]);
            adb.ScreenshotProvider = () => { clock.Advance(10); return frames.Dequeue(); };
            var result = hard
                ? await scene.Flow.ExecuteAfterSortieAsync("test", true, true, false,
                    forAutoProgress: true, pollIntervalMs: 1, recoveryTimeProvider: clock)
                : await scene.Run(recoveryTime: clock, confirmPreparation:
                    (screen, ct) => Task.FromResult(new ChallengePreparationPage().IsApPreparation(screen, ct)));
            Assert.Equal(SortieFlowResult.ProgressPreparationStalled, result);
            Assert.Empty(frames);
            Assert.Empty(adb.Taps);
            // 包中没有成功退出后的帧。用原有选关按钮补齐迟到的目标页，中间的旧帧不得再次返回。
            frames.Enqueue(last);
            frames.Enqueue(late);
            frames.Enqueue(Frame(width));
            frames.Enqueue(Frame(width, (Sortie + "button_sortie_preparations.png", 1494, 834)));
            Assert.Equal(SortieFlowResult.ProgressResumeStage, await scene.Flow.VerifyDepartureAsync(
                "test", Navigator(adb), (_, _) => false, default, pollIntervalMs: 1));
            Assert.Empty(frames);
            Assert.InRange(Assert.Single(adb.Taps).X, 120, 124);
        }
    }

    [Fact]
    public async Task DepartureDelayedArrowThenOldPage_DoesNotRepeatBack()
    {
        using var scene = new AutoProgressFlowTests.Scene();
        var auto = (Sortie + "button_auto-form.png", 1148, 973);
        var paid = (Sortie + "sortie.png", 1491, 927);
        var ready = Frame(1920, (Back, 40, 14), paid, auto);
        var noArrow = Frame(1920, paid, auto);
        scene.Adb.ScreenshotProvider = () => scene.Adb.ScreenshotCount == 1 ? noArrow : ready;
        scene.Adb.ReadActiveTick = () => scene.Adb.ScreenshotCount > 2 ? GameTiming.RecognitionTimeoutMs : 0;
        var result = await scene.Flow.VerifyDepartureAsync("test", Navigator(scene.Adb), (_, _) => false, default, 1);
        Assert.Equal(SortieFlowResult.ProgressExitUnconfirmed, result);
        var battle = AutoProgressBattleService.ObservedResult(result)!;
        Assert.True(battle.KeepScreen);
        Assert.False(battle.Completed);
        Assert.InRange(Assert.Single(scene.Adb.Taps).X, 120, 124);
    }

    [Fact]
    public async Task UnknownOpeningNeverTapsCenterOrBack()
    {
        using var scene = new AutoProgressFlowTests.Scene();
        var clock = new ManualProgressTime();
        var unknown = Frame(1920, (Back, 40, 14));
        scene.Adb.ScreenshotProvider = () => { clock.Advance(61); return unknown; };
        Assert.Equal(SortieFlowResult.TapToNextTimeout, await scene.Flow.ExecuteAfterSortieAsync(
            "test", true, true, false, forAutoProgress: true, pollIntervalMs: 1, recoveryTimeProvider: clock));
        Assert.False(await Navigator(scene.Adb).TryLeaveApPreparationAsync("test", default));
        Assert.Empty(scene.Adb.Taps);
    }

    [Fact]
    public async Task ApPreparationRequiresCostIconAndEnabledFormation()
    {
        var page = new ChallengePreparationPage();
        var paid = (Sortie + "sortie.png", 1491, 927);
        var auto = (Sortie + "button_auto-form.png", 1148, 973);
        var back = (Back, 40, 14);
        var missing = ImageCodec.DecodePng(Frame(1920, back, paid, auto));
        TestImageFactory.PasteBlock(missing.Bgra, 1920, 44, 50, 1591, 987, 155);
        Assert.False(page.IsApPreparation(missing, default));
        var masked = ImageCodec.DecodePng(Frame(1920, back, paid, auto));
        for (var i = 0; i < masked.Bgra.Length; i++) if (i % 4 != 3) masked.Bgra[i] /= 2;
        Assert.False(page.IsApPreparation(masked, default));
        var home = Frame(1920, (Activated, 20, 978));
        var adb = new FakeAdbService(Frame(1920, paid, auto));
        adb.EnqueueScreenshots(Frame(1920, back, paid), ImageCodec.EncodePng(missing.Bgra, 1920, 1080),
            ImageCodec.EncodePng(masked.Bgra, 1920, 1080), Frame(1920, back, auto), Frame(1920, back), home, home);
        Assert.True(await Navigator(adb).RecoverAfterFailureAsync("s", 15000, 0, 165, 1032, default, 1));
        Assert.Equal((165, 1032), Assert.Single(adb.Taps));
        Assert.Equal(8, adb.ScreenshotCount);
    }

    [Fact]
    public async Task ReadOnlyWaitNeverReturnsAndExpiredPageCannotAuthorizeNavigation()
    {
        var ready = Frame(1920, (Back, 40, 14), (Sortie + "button_sortie.png", 1492, 927),
            (Sortie + "button_auto-form.png", 1148, 973));
        var noBack = Frame(1920, (Sortie + "button_sortie.png", 1492, 927), (Sortie + "button_auto-form.png", 1148, 973));
        var other = Frame(1920, (Back, 40, 14), (Sortie + "sortie.png", 1491, 924), (Sortie + "button_auto-form.png", 1148, 973));
        var home = Frame(1920, (Activated, 20, 978));
        var readOnly = new FakeAdbService(ready);
        readOnly.EnqueueScreenshots(other, home);
        Assert.True(await Navigator(readOnly).WaitForMainScreenAsync("s", 10000, 1));
        Assert.Empty(readOnly.Taps);

        var adb = new FakeAdbService(noBack);
        adb.EnqueueScreenshots(other, ready);
        var detector = new MainScreenDetector(adb, new TemplateMatcher(), new TestLog());
        using var path = new HomeRecoveryPath(null);
        async Task<HomeRecoveryPath.Exit?> Next() => path.Next(await detector.ObserveAsync("s", true, default), true, null, default);
        Assert.Null(await Next());
        // 两种页面各自允许主动返回，设备预检时彼此不能替代。
        var paidExit = Assert.IsType<HomeRecoveryPath.Exit>(await Next());
        Assert.Equal(HomeRecoveryPath.Page.ApPreparation, paidExit.Page);
        Assert.False(path.StillOnPage(paidExit, ImageCodec.DecodePng(noBack), default));
        Assert.True(path.StillOnPage(paidExit, ImageCodec.DecodePng(other), default));
        using var alreadyLeft = new HomeRecoveryPath(null);
        alreadyLeft.Sent(paidExit);
        var stale = new MainScreenDetector(new FakeAdbService(other), new TemplateMatcher(), new TestLog());
        Assert.Null(alreadyLeft.Next(await stale.ObserveAsync("s", true, default), true, null, default));
        var exit = Assert.IsType<HomeRecoveryPath.Exit>(await Next());
        Assert.Equal(HomeRecoveryPath.Page.ChallengePreparation, exit.Page);
        Assert.False(path.StillOnPage(exit, ImageCodec.DecodePng(other), default));
        Assert.True(path.StillOnPage(exit, ImageCodec.DecodePng(noBack), default));
        Assert.NotNull(await Next());
        path.Sent(exit);
        Assert.Null(await Next());
    }
}
