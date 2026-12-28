using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed class HistoryThinHaloTests
{
    /// <summary>实机黄环去掉左弧后，右弧和下沿仍有 140 像素以上，不能独立授权选中。</summary>
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void ConnectedLowerEdge_RequiresBothSidesAndRejectsTwoPedestals(int width, int height)
    {
        var png = TestImageFactory.StageFrame("Fixtures/StageNodes/event-hard1-unlocked-rail.png", 0, 160);
        var source = ImageCodec.DecodePng(png);
        var work = new HardStageEntry { NormalCount = 7, HardCount = 4 };
        using var numbers = new OnnxStageNumberRecognizer(TapToNextOcrSamples.SharedOcr);
        using var nodes = CreateNodes(numbers);
        var single = nodes.RecognizeSelected(ResolutionReplay.Screen(png, width, height), work);
        Assert.InRange(Assert.IsType<StageNodeRecognition>(single).CenterX, 506, 514);

        // 在另一台座保留一份完整黄环，两者均有双侧证据时仍须拒绝。
        var duplicate = (byte[])source.Bgra.Clone();
        for (var y = 520; y < 606; y++)
            Buffer.BlockCopy(source.Bgra, (y * source.Width + 390) * 4,
                duplicate, (y * source.Width + 770) * 4, 240 * 4);
        Assert.Null(Read(duplicate));

        TestImageFactory.PasteBlock(source.Bgra, source.Width, 130, 105, 345, 515, 0);
        Assert.Null(Read(source.Bgra));

        StageNodeRecognition? Read(byte[] pixels) => nodes.RecognizeSelected(ResolutionReplay.Screen(
            ImageCodec.EncodePng(pixels, source.Width, source.Height), width, height), work);
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void HistoryReplay_SelectionChangesFromHardThreeToPassedHardTwo(int width, int height)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GGEA_TEST_HISTORY_HARD_ZIP"))) return;
        using var numbers = new OnnxStageNumberRecognizer(TapToNextOcrSamples.SharedOcr);
        using var nodes = CreateNodes(numbers);
        var work = HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json"))
            .Works.Single(item => item.Id == 6);
        foreach (var (entry, expected) in new[] { ("before-click.png", 3), ("after-click.png", 2),
                     ("frame.png", 2), ("recovery.png", 2) })
        {
            var png = HistoryHardReplay.Frame(entry, width, height);
            Assert.NotNull(png);
            var screen = ImageCodec.DecodePng(png);
            var node = nodes.RecognizeSelected(screen, work);
            Assert.True(node is { Kind: WorkStageKind.Hard, HasPassed: true } && node.Number == expected,
                $"{entry} {width}×{height} {node?.Message ?? "未找到选中光圈"}");
            var track = ((IHardStageTrackReader)nodes).ReadHardTrack(screen, work, expected, default);
            Assert.Equal(expected, track.Selected);
            Assert.NotNull(track.PassedTarget);
        }
    }

    /// <summary>用已有实机台座的两个窄片模拟细环，保留相邻编号，移除或干扰光圈后不得沿用选择。</summary>
    [Theory]
    [InlineData("pair", 2)]
    [InlineData("single", null)]
    [InlineData("dim", null)]
    [InlineData("bars", null)]
    [InlineData("twoNodes", null)]
    public void OnlyUniqueBrightCurvedPairCanSelectANode(string variant, int? expected)
    {
        var screen = HistoryPipelineTests.Frame(("history-08th-hard3-nodes.png", 0, 290));
        var stride = screen.Width * 4;
        // 从 HARD 3 的亮环截出两侧各 28 像素，移至 HARD 2 下方。单片无法达到连通域最小宽度。
        foreach (var offset in new[] { -106, 79 })
        {
            if (variant == "single" && offset > 0) continue;
            for (var dy = -14; dy <= 14; dy++)
                Buffer.BlockCopy(screen.Bgra, (625 + dy) * stride + (790 + offset) * 4,
                    screen.Bgra, (565 + dy) * stride + (600 + offset) * 4, 28 * 4);
        }
        if (variant != "twoNodes") Array.Clear(screen.Bgra, 590 * stride, 110 * stride);
        if (variant == "dim")
            for (var i = 530 * stride; i < 590 * stride; i++) screen.Bgra[i] /= 2;
        if (variant == "bars")
        {
            Array.Clear(screen.Bgra, 530 * stride, 60 * stride);
            foreach (var x in new[] { 496, 700 })
                TestImageFactory.PasteColoredBlock(screen.Bgra, screen.Width, 5, 29, x, 551, 255, 230, 30);
        }

        using var numbers = new OnnxStageNumberRecognizer(TapToNextOcrSamples.SharedOcr);
        using var nodes = CreateNodes(numbers);
        var work = new HardStageEntry { NormalCount = 8, HardCount = 3 };
        var selected = nodes.RecognizeSelected(screen, work);
        if (expected is null) Assert.Null(selected);
        else Assert.Equal(expected, selected?.Number);
        Assert.Equal(expected, ((IHardStageTrackReader)nodes).ReadHardTrack(screen, work, 2, default).Selected);
    }

    private static StageNodeRecognizer CreateNodes(OnnxStageNumberRecognizer numbers) =>
        new(new FakeAdbService([]), new TemplateMatcher(), new TestLog(),
            ConfigService.ResolvePath(new AppConfig().StageNodeTemplateDirectory), numberRecognizer: numbers,
            layout: StageNodeLayout.History);
}
