using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>主线 NORMAL 的 NEW 受选中流光影响。诊断原图仅在本机回放。</summary>
public sealed class MainNormalSelectionReplayTests
{
    private const string ReplayVariable = "GGEA_TEST_NORMAL6_ZIP";
    private static readonly string Templates = Path.Combine(AppContext.BaseDirectory, "resources/common/templates/stage/node_states");

    private sealed class ReplayTheoryAttribute : TheoryAttribute
    {
        public ReplayTheoryAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ReplayVariable)))
                Skip = $"本机回放需设置 {ReplayVariable}";
        }
    }

    private static byte[] Read(ZipArchive zip, string name, int width)
    {
        using var stream = (zip.GetEntry(name) ?? throw new InvalidDataException(name)).Open();
        using var png = new MemoryStream();
        stream.CopyTo(png);
        return TestImageFactory.ThroughResolution(png.ToArray(), width);
    }

    [ReplayTheory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task Reconguista_Normal6_ChangingLightKeepsSameUnclearedSelection(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var frame = Read(zip, "frame.png", width);
        var lit = Read(zip, "recovery.png", width);
        var adb = new FakeAdbService(frame);
        adb.ScreenshotProvider = () => adb.ScreenshotCount % 2 == 0 ? lit : frame;
        var log = new TestLog();
        var matcher = new TemplateMatcher();
        var ocr = TapToNextOcrSamples.SharedOcr;
        using var automation = new AutomationService(adb, matcher, log, textOcr: ocr);
        using var numbers = new OnnxStageNumberRecognizer(ocr);
        using var nodes = new StageNodeRecognizer(adb, matcher, log, Templates, (_, _) => Task.CompletedTask, numbers);
        var stage = new StageService(automation, new FakeStageWorkRecognizer(), log,
            new StageNavigationOptions { TitlePollIntervalMs = 1 }, nodeRecognizer: nodes);
        var work = new HardStageEntry { Id = 21, Work = "Reconguista in G", NormalNumberLimit = 16, HardCount = 4, HasExpert = true };
        var position = new WorkStagePosition(WorkStageKind.Normal, 6, 6);
        var readings = new List<StageNodeRecognition>();
        foreach (var png in new[] { frame, lit })
        {
            var selected = nodes.RecognizeSelected(ImageCodec.DecodePng(png), work);
            Assert.Equal(position, selected?.Position);
            Assert.Equal(WorkStageNodeState.Incomplete, selected?.State);
            readings.Add(selected!);
        }
        if (width == 1280)
        {
            // 两张图的光圈外接框漂移超过 8 像素，编号框仍精确重合。
            Assert.True(Math.Abs(readings[0].CenterX - readings[1].CenterX) > 8);
            Assert.NotNull(readings[0].NumberRegion);
            Assert.Equal(readings[0].NumberRegion, readings[1].NumberRegion);
        }
        var observed = await stage.ReadCurrentWorkForProgressAsync("test", work, default);
        Assert.Equal(position, observed.Position);
        Assert.Equal(WorkStageNodeState.Incomplete, observed.State);
        Assert.Empty(adb.Taps);
        Assert.Empty(adb.Swipes);
    }

    [ReplayTheory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task ExpandedStoryMenu_TapsActualSkipOnce(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        using var scene = new AutoProgressFlowTests.Scene(replayFrameMs: 500);
        var skip = Read(zip, "before-click.png", width);
        var story = scene.Frame(("story", 1500, 930));
        var stage = scene.Frame(("title", 200, 20));
        scene.Adb.ScreenshotProvider = () => scene.Adb.ScreenshotCount switch { 1 => skip, 2 => story, _ => stage };
        Assert.Equal(SortieFlowResult.ProgressStageCompleted, await scene.Run(detectHome: false));
        Assert.Equal(2, scene.Adb.Taps.Count);
        Assert.InRange(scene.Adb.Taps[0].X, 1794, 1798);
        Assert.InRange(scene.Adb.Taps[0].Y, 429, 433);
        Assert.Equal(scene.Center("story", 1500, 930), scene.Adb.Taps[1]);
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public void BrightNew_NeedsLettersInCurrentSlot(int width)
    {
        using var numbers = new OnnxStageNumberRecognizer(TapToNextOcrSamples.SharedOcr);
        using var nodes = new StageNodeRecognizer(new FakeAdbService([]), new TemplateMatcher(), new TestLog(), Templates,
            numberRecognizer: numbers);
        var badge = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(Templates, "new_badge.png")));
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 25);
        WorkStageNodeState Observe()
        {
            var png = TestImageFactory.ThroughResolution(ImageCodec.EncodePng(pixels, 1920, 1080), width);
            return nodes.RecognizeState(ImageCodec.DecodePng(png), new Roi(400, 745, 220, 175), WorkStageKind.Normal);
        }

        // 模拟橙色底板被照亮，保持原字形。随后只留下同位置、同尺寸的黄光。
        for (var i = 1; i < badge.Bgra.Length; i += 4)
            badge.Bgra[i] = (byte)Math.Min(255, badge.Bgra[i] + 40);
        for (var y = 0; y < badge.Height; y++)
            Buffer.BlockCopy(badge.Bgra, y * badge.Width * 4, pixels, ((813 + y) * 1920 + 475) * 4, badge.Width * 4);
        Assert.Equal(WorkStageNodeState.Incomplete, Observe());
        TestImageFactory.PasteColoredBlock(pixels, 1920, badge.Width, badge.Height, 475, 813, 255, 220, 80);
        Assert.Equal(WorkStageNodeState.Unknown, Observe());
    }
}
