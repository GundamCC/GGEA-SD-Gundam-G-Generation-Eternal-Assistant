using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed class SortieRequestTrackTests
{
    // 还原实机轨道裁图在标准画面中的位置。原始委托诊断记录停在 NORMAL 2，点选后的 NORMAL 3 用已有裁图补充。
    private static byte[] Rail(string name)
    {
        var rail = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures/StageNodes", name + ".png")));
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 0);
        for (var row = 0; row < rail.Height; row++)
            Buffer.BlockCopy(rail.Bgra, row * rail.Width * 4, pixels,
                (980 - rail.Height + row) * 1920 * 4, rail.Width * 4);
        return ImageCodec.EncodePng(pixels, 1920, 1080);
    }

    private static StageNodeRecognizer Nodes(FakeAdbService adb, TestLog log) =>
        new(adb, new TemplateMatcher(), log, ConfigService.ResolvePath("resources/templates/stage/node_states"),
            delay: (_, _) => Task.CompletedTask);

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task HathawayAfterHardOneCorrectsNormalTwoFromTheDiagnostic(int width, int height)
    {
        var source = RequestDiagnosticReplay.Frame("followup-1/frame.png", width, height);
        if (source is null) return;
        var selected = ResolutionReplay.Png(Rail("normal3-1-mumu16416"), width, height);
        var adb = new FakeAdbService(source);
        adb.ScreenshotProvider = () => adb.Taps.Count == 0 ? source : selected;
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        using var nodes = Nodes(adb, log);
        var nav = new StageService(auto, new FakeStageWorkRecognizer(), log, nodeRecognizer: nodes);
        var work = new HardStageEntry { Id = 6, NormalCount = 3, HardCount = 1 };
        Assert.Equal(2, nodes.RecognizeSelected(ImageCodec.DecodePng(source), work)?.Position?.OverallIndex);
        var confirmed = await nav.SelectRequestStageAsync("replay", work, 3, default);
        Assert.NotNull(confirmed);
        Assert.True(confirmed.HasPassed);
        Assert.Equal(3, confirmed.Position?.OverallIndex);
        var tap = Assert.Single(adb.Taps);
        Assert.InRange(tap.X, 590, 610);
        Assert.InRange(tap.Y, 715, 740);
        Assert.Empty(adb.Swipes);
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    public void MainTrackCannotRecoverSelectionFromOneBrightArc(int width, int height)
    {
        var frame = ResolutionReplay.Screen(Rail("normal3-1-mumu16416"), width, height);
        using var nodes = Nodes(new FakeAdbService([]), new TestLog());
        var work = new HardStageEntry { NormalCount = 3, HardCount = 1 };
        var selected = Assert.IsType<StageNodeRecognition>(nodes.RecognizeSelected(frame, work));
        Assert.Equal(3, selected.Position?.OverallIndex);

        // 仅压低右弧的亮黄像素，保留可被锐化重新点亮的暗边、完整编号和通关标记。
        for (var y = 800; y < 980; y++)
            for (var x = selected.CenterX; x < 1015; x++)
            {
                var offset = (y * frame.Width + x) * 4;
                var b = frame.Bgra[offset];
                var g = frame.Bgra[offset + 1];
                var r = frame.Bgra[offset + 2];
                if (r >= 235 && g >= 200 && b <= 180 && r - b >= 55)
                    frame.Bgra[offset + 2] = 234;
            }
        Assert.Null(nodes.RecognizeSelected(frame, work));
        Assert.False(nodes.HasSelectedNode(frame));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnconfirmedSelectionRechecksActualDigitsAtMostOnceAndNeverSkips(bool refreshed)
    {
        var initial = Rail("normal10-mumu5556");
        var shifted = Rail("normal10-shifted-mumu5556");
        var adb = new FakeAdbService(initial);
        adb.ScreenshotProvider = () => adb.Taps.Count == 0 ? initial : shifted;
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        using var nodes = Nodes(adb, log);
        var nav = new StageService(auto, new FakeStageWorkRecognizer(), log,
            new StageNavigationOptions { PageSettleMs = 0 }, nodeRecognizer: nodes);
        var work = new HardStageEntry { NormalCount = 15, HardCount = 3 };
        var selection = nav.SelectRequestStageAsync("replay", work, 9, default, () => !refreshed || adb.Taps.Count == 0);
        if (refreshed) Assert.Null(await selection);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => selection);
        Assert.Equal(refreshed ? 1 : 2, adb.Taps.Count);
        Assert.InRange(adb.Taps[0].X, 355, 375);
        if (!refreshed) Assert.InRange(adb.Taps[1].X, 310, 330);
        Assert.Empty(adb.Swipes);
    }

    [Fact]
    public void SameNumberOnASideStoryUsesItsOwnPositionBeforeHardOne()
    {
        var stage = ImageCodec.DecodePng(Rail("normal3-1-mumu16416"));
        var label = ImageCodec.DecodePng(File.ReadAllBytes(ConfigService.ResolvePath(
            "resources/templates/stage/node_states/label_side_story.png")));
        for (int row = 0; row < label.Height; row++)
            Buffer.BlockCopy(label.Bgra, row * label.Width * 4, stage.Bgra,
                ((630 + row) * 1920 + 603 - label.Width / 2) * 4, label.Width * 4);
        var work = new HardStageEntry { NormalCount = 23, SideStories = 3, HardCount = 5 };
        using var nodes = Nodes(new FakeAdbService([]), new TestLog());
        Assert.NotNull(nodes.FindVisiblePosition(stage, work, 26, default, requirePassed: true));
        Assert.Null(nodes.FindVisiblePosition(stage, work, 3, default, requirePassed: true));
        Assert.Equal(WorkStageKind.SideStory, nodes.RecognizeSelected(stage, work)?.Kind);
    }

    [Fact]
    public async Task OrdinaryFinalStageNeedsItsOwnPassedBadgeAndSelection()
    {
        var frame = ImageCodec.DecodePng(Rail("normal3-2-mumu16416"));
        var adb = new FakeAdbService(ImageCodec.EncodePng(frame.Bgra, 1920, 1080));
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        using var nodes = Nodes(adb, log);
        var nav = new StageService(auto, new FakeStageWorkRecognizer(), log, nodeRecognizer: nodes);
        var work = new HardStageEntry { NormalCount = 3, HardCount = 1 };
        Assert.NotNull(nodes.FindVisiblePosition(frame, work, 3, default, requirePassed: true));
        var selected = await nav.SelectRequestStageAsync("replay", work, 3, default);
        Assert.Equal(3, selected?.Position?.OverallIndex);
        Assert.Empty(adb.Taps);
        // 保留其他关卡的 COMPLETE 和目标的编号，仅遮住目标台座，不能借用相邻关卡的通关状态。
        for (int y = 825; y < 972; y++) Array.Clear(frame.Bgra, (y * 1920 + 510) * 4, 185 * 4);
        Assert.Null(nodes.FindVisiblePosition(frame, work, 3, default, requirePassed: true));
    }
}
