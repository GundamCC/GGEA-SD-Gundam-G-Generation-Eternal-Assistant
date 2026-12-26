using System.IO;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>列表卡片只授权选中，中央作品身份和当帧按钮才授权前往。导航回放不实际操作设备。</summary>
public sealed class HistoryListNavigationRegressionTests
{
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1920, 1080)]
    public void ListLogos_LocateSmallPrintAndRejectTheOtherSubtitle(int width, int height)
    {
        var catalog = HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json"));
        var stage = ConfigService.ResolvePath("resources/templates/stage");
        using var vision = new HistoryStageVision(catalog, stage);
        var upper = ListFrame("view0");
        var lower = ListFrame("view1");
        foreach (var (id, y) in new[] { (10, 200), (9, 355), (7, 665), (6, 818), (4, 383), (2, 700), (1, 853) })
        {
            var frame = id > 5 ? upper : lower;
            var candidate = Assert.IsType<Roi>(vision.Inspect(frame, id, default).Candidate);
            Assert.InRange(candidate.CenterX, 230, 310);
            Assert.InRange(candidate.CenterY, y - 10, y + 10);
            // 同系列另一部不能仅靠共用标题成为可点候选。
            if (catalog.ConfusableWith(id).Count > 0)
                Assert.Null(vision.Inspect(id > 5 ? lower : upper, id, default).Candidate);
        }

        ScreenImage ListFrame(string name)
        {
            // 沿用实机裁剪的原始坐标，整帧经过设备尺寸和生产归一化，不对缩略图单独插值。
            var pixels = TestImageFactory.CreateBgra(1920, 1080, 0);
            var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures/Navigation");
            Paste(Path.Combine(fixtures, $"history-{name}.png"), 0, 120);
            Paste(Path.Combine(fixtures, "history-08th-overview.png"), 0, 0, 120);
            Paste(Path.Combine(stage, "history_go.png"), 1603, 875);
            return ResolutionReplay.Screen(ImageCodec.EncodePng(pixels, 1920, 1080), width, height);

            void Paste(string path, int x, int y, int? rows = null)
            {
                var source = ImageCodec.DecodePng(File.ReadAllBytes(path));
                for (var row = 0; row < (rows ?? source.Height); row++)
                    Buffer.BlockCopy(source.Bgra, row * source.Width * 4, pixels, ((row + y) * 1920 + x) * 4, source.Width * 4);
            }
        }
    }

    private static HistoryStageObservation List(int selected, ulong fingerprint = 0, int? cardY = null) =>
        new(true, null, new(new(1603, 875, 144, 40), .99),
            cardY is { } y ? new Roi(190, y - 25, 140, 50) : null, selected, null)
        { Page = HistoryPageKind.List, ListFingerprint = fingerprint };

    private static readonly HistoryStageObservation Overview =
        new(true, null, null, null, null, 6) { Page = HistoryPageKind.Overview };

    [Fact]
    public async Task MissingTitle_CannotStartNavigationWithContinuationEvidence()
    {
        var obscured = new HistoryStageObservation(false, null, null, null, null, null)
            { ListContinuation = (List(6).Go!, 6, new Roi(190, 405, 140, 50)) };
        var run = new Replay(_ => obscured);
        Assert.False((await run.Open()).Success);
        Assert.Empty(run.Taps);
        Assert.Empty(run.Scrolls);
    }

    [Fact]
    public async Task InitialList_VisibleTargetAndGoDoNotRequireASecondButtonFrame()
    {
        var run = new Replay(n => n == 1 ? List(6, cardY: 430) : Overview);
        Assert.True((await run.Open()).Success);
        Assert.Equal(new[] { (1675, 895) }, run.Taps);
        Assert.Empty(run.Scrolls);
    }

    [Fact]
    public async Task ScrollUp_WaitsForTheCardToStopAndUsesTheOnlyGoFrameAfterTitleDisappears()
    {
        var run = new Replay(n => n switch
        {
            <= 3 => List(5), // 滑动后仍是上一帧。
            4 => List(5, 0xff),
            5 => List(5, 0xffff),
            6 => List(5, 0xffffff, 380),
            7 or 8 => List(5, 0xffffffff, 430),
            9 => List(5, 0xffffffff, 430), // 点击后旧预览未消失，不能点错前往。
            10 => new HistoryStageObservation(false, null, null, null, null, null)
                { ListContinuation = (List(6).Go!, 6, null) },
            _ => Overview
        });
        Assert.True((await run.Open()).Success);
        Assert.Equal(new[] { false }, run.Scrolls);
        Assert.Equal(new[] { (260, 430), (1675, 895) }, run.Taps);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnchangedEdge_ReversesOnceAndStopsIfTheTargetNeverAppears(bool available)
    {
        Replay? run = null;
        run = new Replay(_ => !available || run!.Scrolls.Count < 2 ? List(5) :
            run.Taps.Count switch { 0 => List(5, 0xffff, 430), 1 => List(6), _ => Overview });
        Assert.Equal(available, (await run.Open()).Success);
        Assert.Equal(new[] { false, true }, run.Scrolls);
        if (available) Assert.Equal(new[] { (260, 430), (1675, 895) }, run.Taps);
        else Assert.Empty(run.Taps);
    }

    private sealed class Replay(Func<int, HistoryStageObservation> observe)
    {
        private int _reads;
        public List<(int X, int Y)> Taps { get; } = [];
        public List<bool> Scrolls { get; } = [];

        public Task<StageNavigationResult> Open() => new HistoryStageNavigationService(
            (_, _) => Task.FromResult(observe(++_reads)),
            (x, y, _) => { Taps.Add((x, y)); return Task.CompletedTask; },
            (down, _) => { Scrolls.Add(down); return Task.CompletedTask; },
            new TestLog(), (_, _) => Task.CompletedTask).OpenAsync(new HardStageEntry { Id = 6, Work = "0080" }, 11);
    }
}
