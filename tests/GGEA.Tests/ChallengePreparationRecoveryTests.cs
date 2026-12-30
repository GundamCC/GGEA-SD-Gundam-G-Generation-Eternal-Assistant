using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed class ChallengePreparationRecoveryTests
{
    private const string PreparationZip = "GGEA_TEST_CHALLENGE_PREPARATION_ZIP";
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

    [Fact]
    public async Task ReadOnlyWaitNeverReturnsAndExpiredPageCannotAuthorizeNavigation()
    {
        var ready = Frame(1920, (Back, 40, 14), (Sortie + "button_sortie.png", 1492, 927),
            (Sortie + "button_auto-form.png", 1148, 973));
        var noBack = Frame(1920, (Sortie + "button_sortie.png", 1492, 927), (Sortie + "button_auto-form.png", 1148, 973));
        var other = Frame(1920, (Back, 40, 14), (Sortie + "sortie.png", 1491, 924), (Sortie + "button_auto-form.png", 1148, 973));
        var home = Frame(1920, (Activated, 20, 978));
        var readOnly = new FakeAdbService(ready);
        readOnly.EnqueueScreenshots(home);
        Assert.True(await Navigator(readOnly).WaitForMainScreenAsync("s", 10000, 1));
        Assert.Empty(readOnly.Taps);

        var adb = new FakeAdbService(noBack);
        adb.EnqueueScreenshots(other, ready);
        var detector = new MainScreenDetector(adb, new TemplateMatcher(), new TestLog());
        using var path = new HomeRecoveryPath(null);
        async Task<HomeRecoveryPath.Exit?> Next() => path.Next(await detector.ObserveAsync("s", true, default), true, null, default);
        Assert.Null(await Next());
        Assert.Null(await Next());
        var exit = Assert.IsType<HomeRecoveryPath.Exit>(await Next());
        Assert.Equal(HomeRecoveryPath.Page.ChallengePreparation, exit.Page);
        Assert.False(path.StillOnPage(exit, ImageCodec.DecodePng(other), default));
        Assert.True(path.StillOnPage(exit, ImageCodec.DecodePng(noBack), default));
        Assert.NotNull(await Next());
        path.Sent(exit);
        Assert.Null(await Next());
    }
}
