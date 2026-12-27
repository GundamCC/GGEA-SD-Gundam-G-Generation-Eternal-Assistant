using GGEA.App.Automation;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public class UpgradeMaterialEdgeTests
{
    [Fact]
    public void OnlyAnIsolatedSlopingCardCornerCanTriggerARecheck()
    {
        var frame = ImageCodec.DecodePng(UpgradeMaterialTests.FiveSilverPreview());
        var area = new Roi(700, 384, 140, 29);
        var pixels = NumericOcr.PrepareLine(frame, area, false, out _)!;
        bool Corner() => UpgradeNumbers.HasMaterialCorner(pixels, area.Width, area.Height);
        Assert.True(Corner());
        // 库存末位与边框间没有足够空白，不能假定末位完整。
        pixels[15 * area.Width + area.Width - 8] = 255;
        Assert.False(Corner());
        Array.Clear(pixels);
        Assert.False(Corner());
        // 真正印在字行内的句点、贴边的竖笔画都不能按卡片斜边处理。
        for (int y = 23; y < 27; y++)
            Array.Fill(pixels, (byte)255, y * area.Width + 132, 4);
        Assert.False(Corner());
        Array.Clear(pixels);
        for (int y = 3; y < area.Height; y++)
            Array.Fill(pixels, (byte)255, y * area.Width + 136, 4);
        Assert.False(Corner());
    }

    [Theory]
    [InlineData("5/465.", "5/465", "5/465", true)]
    [InlineData("5/465.", null, "5/465", false)]
    [InlineData("5/465.", "5/465", "5/466", false)]
    [InlineData("5/465.", "5/46", "5/46", false)]
    [InlineData("5/465.", "0/465", "0/465", false)]
    [InlineData("5/465..", "5/465", "5/465", false)]
    [InlineData("5/46.5", "5/465", "5/465", false)]
    [InlineData("5/46S.", "5/465", "5/465", false)]
    [InlineData("5/46.5.", "5/46.5", "5/46.5", false)]
    [InlineData("5/4.", "5/4", "5/4", false)]
    public void CornerNeedsBothCompleteRereadsAndAllOriginalDigits(string first, string? upper, string? lower, bool expected)
    {
        Assert.False(UpgradeNumbers.TryReadPair(first, out _, out _));
        Assert.Equal(expected, UpgradeNumbers.ConfirmMaterialPairAtCorner(first, upper, lower, out var selected, out var stock));
        if (expected) Assert.Equal((5, 465), (selected, stock));
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void ReplaysMaterialPreviewWithAPeriodAtTheSilverCardEdge(int width, int height)
    {
        var png = RequestDiagnosticReplay.Frame("frame.png", width, height);
        if (png is null) return;
        var frame = ImageCodec.DecodePng(png);
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(new FakeAdbService([]), new TemplateMatcher(), new TestLog(), textOcr: ocr);
        var trace = new List<string>();
        Assert.True(UpgradeNumbers.TryReadMaterialPair(ocr, frame, new(700, 384, 140, 29), default,
            out var selected, out var stock, out _, trace.Add), string.Join("\n", trace));
        Assert.Equal((0, 49624), (selected, stock));
        Assert.Contains("0/49624.", trace[0]);
        var stacks = new UpgradeMaterialService(automation, ocr).ReadStacks(frame, default);
        Assert.Equal(new MaterialStack[] { new(1, 8836, true), new(0, 49624, true), new(0, 24242, true) }, stacks);
    }
}
