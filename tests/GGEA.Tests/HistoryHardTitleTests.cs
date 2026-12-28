using System.IO;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>历史关卡详情标题独立于选中光圈，只有唯一完整的 HARD-n 可以提供编号。</summary>
public sealed class HistoryHardTitleTests
{
    /// <summary>0080 的轨道在点选后缺少光圈，右侧标题已从 HARD-3 切换为 HARD-2。</summary>
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void HistoryReplay_TitleChangesOnClickAndRemainsStable(int width, int height)
    {
        foreach (var (entry, expected) in new[] { ("before-click.png", 3), ("after-click.png", 2),
                     ("frame.png", 2), ("recovery.png", 2) })
        {
            var png = HistoryHardReplay.Frame(entry, width, height);
            if (png is null) return;
            Assert.Equal(expected, Read(ImageCodec.DecodePng(png)));
        }
    }

    /// <summary>无外部诊断包时，用同版式的活动标题覆盖完整后缀、缺首字母、缺横线和缺编号。</summary>
    [Theory]
    [InlineData(1427, 25)]
    [InlineData(1539, 13)]
    [InlineData(1553, 28)]
    public void IncompleteSuffix_CannotConfirmSelection(int x, int width)
    {
        var screen = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "Navigation", "limited-daily-hard2.png")));
        Assert.Equal(2, Read(screen));
        for (var y = 115; y < 156; y++)
            Array.Clear(screen.Bgra, (screen.Width * y + x) * 4, width * 4);
        Assert.Null(Read(screen));
    }

    /// <summary>普通难度、非法编号或低置信度均不得作为选关依据。</summary>
    [Theory]
    [InlineData("NORMAL-2", .99, .99)]
    [InlineData("HARD-12", .99, .99)]
    [InlineData("HARD-2", .89, .88)]
    [InlineData("HARD-2", .99, .84)]
    public void WrongDifficultyAmbiguousOrUncertainSuffix_IsRejected(string text, double average, double minimum)
        => Assert.Null(OcrStageTitleDecoder.Decode(new(text, average, minimum), eventSuffix: true));

    private static int? Read(ScreenImage screen)
        => HistoryHardTitleRecognizer.Read(screen, TapToNextOcrSamples.SharedOcr, default);
}
