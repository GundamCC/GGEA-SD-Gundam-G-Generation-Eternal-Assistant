using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>G 复国 NORMAL 16 结束后，系列商品遮住了 HARD 1 准备入口。诊断图只从本地读取。</summary>
public sealed partial class AutoProgressFlowTests
{
    private const string OfferZip = "GGEA_TEST_SERIES_OFFER_ZIP";

    private sealed class OfferReplayAttribute : TheoryAttribute
    {
        public OfferReplayAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(OfferZip)))
                Skip = $"本机回放需设置 {OfferZip}";
        }
    }

    private static byte[] ReadOfferFrame(ZipArchive zip, string name, int width)
    {
        using var stream = (zip.GetEntry(name) ?? throw new InvalidDataException(name)).Open();
        using var png = new MemoryStream();
        stream.CopyTo(png);
        return TestImageFactory.ThroughResolution(png.ToArray(), width);
    }

    private static void AssertOfferClose((int X, int Y) tap)
    {
        Assert.InRange(tap.X, 769, 775);
        Assert.InRange(tap.Y, 991, 997);
    }

    private static AutoFormationService OfferFormation(Scene scene, int polls = 5) =>
        new(scene.Automation, new TemplateMatcher(), scene.Log, AutoFormationTemplates.FromConfig(new AppConfig()),
            (_, _) => Task.CompletedTask, maxPolls: polls);

    private static AutoProgressBattleService OfferBattle(Scene scene) =>
        new(scene.Automation, OfferFormation(scene),
            ConfigService.ResolvePath("resources/templates/stage/sortie/button_sortie_preparations.png"),
            (_, _, _, _) => throw new InvalidOperationException("奖励包和选关页均不应授权出击"),
            ConfigService.ResolvePath("resources/templates/stage/sortie/button_sortie.png"),
            ConfigService.ResolvePath("resources/templates/stage/sortie/watch.png"),
            ConfigService.ResolvePath("resources/templates/dialog/execute.png"));

    [OfferReplay]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task SeriesOffer_ReplaySettlementEntryPreparationAndRecovery(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(OfferZip)!);
        byte[] Read(string name) => ReadOfferFrame(zip, name, width);
        var stage = Read("before-click.png");
        var pressed = Read("after-click.png");
        var offer = Read("frame.png");
        var stale = Read("final.png");

        // 复现结算先露出可用入口、随后才出现奖励包。仅一帧可关，下一帧重新确认选关。
        using (var end = new Scene(replayFrameMs: 1000))
        {
            var story = end.Frame(("story", 1500, 930));
            end.Adb.ScreenshotProvider = () => end.Adb.ScreenshotCount switch
            {
                1 => story, 2 => stage, 3 => offer, _ => stage
            };
            Assert.Equal(SortieFlowResult.ProgressStageCompleted,
                await end.Run(waitForDelayedSeriesReward: true, detectHome: false));
            Assert.Equal(4, end.Adb.ScreenshotCount);
            Assert.Equal(2, end.Adb.Taps.Count);
            Assert.Equal(end.Center("story", 1500, 930), end.Adb.Taps[0]);
            AssertOfferClose(end.Adb.Taps[1]);
        }

        // 原始点击前、点击高亮、出错、遮罩残留。假设关窗后回到选关页，只能请求重新读关。
        using (var entry = new Scene())
        {
            var tapsAt = new List<int>();
            entry.Adb.TapFailure = (_, _) => { tapsAt.Add(entry.Adb.ScreenshotCount); return null; };
            entry.Adb.ScreenshotProvider = () => entry.Adb.ScreenshotCount switch
            {
                1 => stage, 2 => pressed, 3 => offer, 4 => stale, _ => stage
            };
            var result = await OfferBattle(entry).RunAsync("test", new(), WorkStageKind.Hard, _ => { }, default);
            Assert.False(result.Completed);
            Assert.True(result.ResumeRequested);
            Assert.Equal(new[] { 1, 3 }, tapsAt);
            Assert.InRange(entry.Adb.Taps[0].X, 1673, 1679);
            Assert.InRange(entry.Adb.Taps[0].Y, 888, 894);
            AssertOfferClose(entry.Adb.Taps[1]);
            Assert.Empty(entry.Adb.Swipes);
        }

        // 诊断止于商品画面。另一种出口用现有准备页实机裁片，确认会等到新的橙色出击按钮。
        using (var preparation = new Scene())
        {
            var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
            DismantleEntryTests.Paste(pixels, "Fixtures/Sortie/preparation-ground-buttons.png", 870, 810);
            var ready = TestImageFactory.ThroughResolution(ImageCodec.EncodePng(pixels, 1920, 1080), width);
            preparation.Adb.ScreenshotProvider = () => preparation.Adb.ScreenshotCount switch
            {
                1 => offer, 2 => stale, _ => ready
            };
            var match = await OfferFormation(preparation).WaitForSortieAsync("test", default);
            Assert.True(match.CenterX > 1440);
            Assert.Equal(3, preparation.Adb.ScreenshotCount);
            AssertOfferClose(Assert.Single(preparation.Adb.Taps));
        }

        // 严格恢复只关一次。主页用已有激活按钮素材补足，必须在新截图上执行并再次确认。
        var home = TestImageFactory.CreateBgra(1920, 1080, 20);
        DismantleEntryTests.Paste(home, MainScreenDetector.DefaultOptions.ActivatedTemplatePath, 20, 978);
        var active = TestImageFactory.ThroughResolution(ImageCodec.EncodePng(home, 1920, 1080), width);
        var adb = new FakeAdbService(Read("recovery.png"));
        adb.EnqueueScreenshots(stale, active, active);
        var taps = new List<int>();
        adb.TapFailure = (_, _) => { taps.Add(adb.ScreenshotCount); return null; };
        var log = new TestLog();
        using var global = new GlobalScreenHandler(adb, log, textOcr: TapToNextOcrSamples.SharedOcr);
        var navigator = new MainScreenNavigator(new MainScreenDetector(adb, new TemplateMatcher(), log,
            globalScreens: global), adb, log);
        Assert.True(await navigator.RecoverAfterFailureAsync("test", 15000, 0, 165, 1032, default, 1));
        Assert.Equal(new[] { 1, 3 }, taps);
        AssertOfferClose(adb.Taps[0]);
        Assert.Equal((165, 1032), adb.Taps[1]);
        Assert.Equal(4, adb.ScreenshotCount);
    }

    [Fact]
    public async Task SeriesOffer_SeparateTitleAndButtonOrReadOnlyWait_NeverClick()
    {
        using var scene = new Scene();
        var full = scene.DirectSeriesPopupFrame();
        var title = ImageCodec.DecodePng(full);
        TestImageFactory.PasteColoredBlock(title.Bgra, 1920, 380, 140, 580, 930, 0, 0, 0);
        var onlyMove = ImageCodec.EncodePng(title.Bgra, 1920, 1080);
        var onlyClose = scene.SeriesPopupFrame();
        scene.Adb.ScreenshotProvider = () => scene.Adb.ScreenshotCount % 2 == 1 ? onlyMove : onlyClose;
        await Assert.ThrowsAsync<InvalidOperationException>(() => OfferFormation(scene, 4).WaitForSortieAsync("test", default));
        Assert.Empty(scene.Adb.Taps);
        var adb = new FakeAdbService(full);
        adb.EnqueueScreenshots(scene.SeriesHomeFrame());
        var navigator = new MainScreenNavigator(new MainScreenDetector(adb, new TemplateMatcher(), scene.Log), adb, scene.Log);
        Assert.True(await navigator.WaitForMainScreenAsync("test", 10000, 1));
        Assert.Empty(adb.Taps);
    }

    [Fact]
    public async Task SeriesOffer_PersistentEvenOnLastPoll_OnlyOneDismissalAndBoundedWait()
    {
        using var scene = new Scene();
        var blank = scene.Frame();
        var popup = scene.DirectSeriesPopupFrame();
        scene.Adb.ScreenshotProvider = () => scene.Adb.ScreenshotCount == 1 ? blank : popup;
        await Assert.ThrowsAsync<InvalidOperationException>(() => OfferFormation(scene, 2).WaitForSortieAsync("test", default));
        AssertOfferClose(Assert.Single(scene.Adb.Taps));
        Assert.Equal(4, scene.Adb.ScreenshotCount);
    }
}
