using System.IO;
using System.IO.Compression;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>读取本机 MS IGLOO 战后诊断包，保留两帧不同亮度的台座，不将玩家截图入库。</summary>
public sealed class HistoryBrightHaloTests
{
    /// <summary>NORMAL 5 的台座整块发亮。文字仍可见时允许接续，只有亮色底板时不授权。</summary>
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void NormalFive_ReadsLettersOnLitPedestal(int width, int height)
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_IGLOO_NORMAL5");
        if (string.IsNullOrWhiteSpace(path)) return;
        var frame = ResolutionReplay.Screen(File.ReadAllBytes(path), width, height);
        var work = HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json"))
            .Works.Single(w => w.Id == 11).ForHistoryTab(false);
        using var numbers = new OnnxStageNumberRecognizer(TapToNextOcrSamples.SharedOcr);
        using var nodes = new StageNodeRecognizer(new FakeAdbService([]), new TemplateMatcher(), new TestLog(),
            ConfigService.ResolvePath(new AppConfig().StageNodeTemplateDirectory),
            numberRecognizer: numbers, layout: StageNodeLayout.History);
        Assert.Equal(IglooTabState.Locked, new IglooTabRecognizer().Read(frame, default));
        var selected = Assert.IsType<StageNodeRecognition>(nodes.RecognizeSelected(frame, work));
        Assert.Equal(new WorkStagePosition(WorkStageKind.Normal, 5, 5), selected.Position);
        Assert.Equal(WorkStageNodeState.Incomplete, selected.State);
        Assert.Equal(selected.Position, nodes.RecognizeNext(frame, work)?.Position);
        for (int y = 613; y < 651; y++)
        for (int x = 475; x < 546; x++)
        {
            int i = (y * frame.Width + x) * 4;
            frame.Bgra[i] = 90;
            frame.Bgra[i + 1] = 230;
            frame.Bgra[i + 2] = 255;
        }
        Assert.Equal(WorkStageNodeState.Unknown, nodes.RecognizeSelected(frame, work)?.State);
        Assert.Null(nodes.RecognizeNext(frame, work));
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void AnotherOne_RequiresBothArcsAndIndependentUnclearedEvidence(int width, int height)
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_IGLOO_ANOTHER_ZIP");
        if (string.IsNullOrWhiteSpace(path)) return;
        using var report = ZipFile.OpenRead(path);
        var work = HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json"))
            .Works.Single(w => w.Id == 11).ForHistoryTab(true);
        var first = new WorkStagePosition(WorkStageKind.Normal, 1, 1);
        using var numbers = new OnnxStageNumberRecognizer(TapToNextOcrSamples.SharedOcr);
        using var nodes = new StageNodeRecognizer(new FakeAdbService([]), new TemplateMatcher(), new TestLog(),
            ConfigService.ResolvePath(new AppConfig().StageNodeTemplateDirectory),
            numberRecognizer: numbers, layout: StageNodeLayout.History);
        foreach (var entry in new[] { "frame.png", "recovery.png" })
        {
            using var stream = report.GetEntry(entry)!.Open();
            using var data = new MemoryStream();
            stream.CopyTo(data);
            var frame = ResolutionReplay.Screen(data.ToArray(), width, height);
            var selected = Assert.IsType<StageNodeRecognition>(nodes.RecognizeSelected(frame, work));
            Assert.Equal(first, selected.Position);
            Assert.NotNull(selected.NumberRegion);
            Assert.Equal(WorkStageNodeState.Incomplete, selected.State);
            Assert.Equal(first, nodes.RecognizeNext(frame, work)?.Position);

            // 保留 NEXT、编号与 NEW，遮住左弧后不能沿用选中位置。
            var hidden = (byte[])frame.Bgra.Clone();
            TestImageFactory.PasteBlock(hidden, frame.Width, 90, 110, 92, 510, 0);
            Assert.Null(nodes.RecognizeSelected(new ScreenImage
                { Width = frame.Width, Height = frame.Height, Bgra = hidden }, work));

            // 反过来，双弧和编号仍在，丢失台座和 NEW 时不能凭 NEXT 判未通关。
            TestImageFactory.PasteBlock(frame.Bgra, frame.Width, 128, 170, 160, 480, 0);
            Assert.Equal(WorkStageNodeState.Unknown, nodes.RecognizeSelected(frame, work)?.State);
            Assert.Null(nodes.RecognizeNext(frame, work));
        }
    }
}
