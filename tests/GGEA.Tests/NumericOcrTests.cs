using System.IO;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

/// <summary>只复用已脱敏的游戏字行。缩放与平移模拟归一化及对齐差异，不根据目标数字制造笔画。</summary>
public sealed class NumericOcrTests
{
    private static string Fixture(string path) => Path.Combine(AppContext.BaseDirectory, "Fixtures", path);
    private static readonly Roi Balance = new(1711, 31, 126, 32);

    [Fact]
    public void RightAlignedApIsReadAtEverySupportedSizeWithoutRelaxingTheParser()
    {
        var bgra = new byte[1920 * 1080 * 4];
        DismantleEntryTests.Paste(bgra, "Fixtures/ApConsumption/ap-7-of-157.png", Balance.X, Balance.Y);
        var png = ImageCodec.EncodePng(bgra, 1920, 1080);
        using var ocr = new OnnxTextRecognizer();
        var budget = new StageSkipBudget(ocr, ConfigService.Resources);
        foreach (var height in new[] { 720, 900, 1080, 1440 })
        {
            var image = ResolutionReplay.Screen(png, height * 16 / 9, height);
            var readings = new List<string>();
            Assert.Equal("7/157", NumericOcr.Read(ocr, image, Balance, false, NumericFormat.ApBalance, default, readings.Add));
            Assert.Equal((7, false), budget.ReadBalance(image, default));
            // 900p 和 1440p 的整行可能多读前导逗号。必须有两次新读数，正常画面只推理一次。
            Assert.Equal(height is 900 or 1440 ? 3 : 1, readings.Count);
        }
        Assert.Null(StageSkipBudget.ParseBalance(",7/157"));
        Assert.False(NumericOcr.HasShape("999+/157", NumericFormat.Pair));
        Assert.True(NumericOcr.HasShape("999+/157", NumericFormat.ApBalance));
        Assert.False(NumericOcr.HasShape("998+/157", NumericFormat.ApBalance));
    }

    [Fact]
    public void HighConfidenceDisagreementOnTheSameApLineCannotAuthorizeSpending()
    {
        using var source = Cv2.ImRead(Fixture("Base/capture_hard3.png"));
        using var small = source.Resize(new Size(1227, 651), interpolation: InterpolationFlags.Area);
        using var restored = small.Resize(source.Size(), interpolation: InterpolationFlags.Linear);
        var frame = ImageCodec.DecodePng(restored.ToBytes(".png"));
        using var ocr = new OnnxTextRecognizer();
        var pixels = NumericOcr.PrepareLine(frame, Balance, false, out _)!;
        var bounds = new Roi(0, 0, Balance.Width, Balance.Height);
        var original = ocr.RecognizeField(pixels, Balance.Width, bounds, NumericFormat.ApBalance, default);
        Assert.Equal("168/158", original.Text);

        // 模拟相同首读分数不足。灰度读出 168，二值读出 160，两者均在 97% 以上，不能按最高分猜。
        var weak = original with { MinimumConfidence = .65 };
        var attempts = new List<string>();
        var result = NumericOcr.Recheck(ocr, pixels, Balance.Width, bounds, weak, NumericFormat.ApBalance,
            default, trace: attempts.Add);
        Assert.Same(weak, result);
        Assert.Collection(attempts, gray => Assert.Contains("168/158", gray), binary => Assert.Contains("160/158", binary));
        Assert.True(result.MinimumConfidence < .80);
    }

    [Fact]
    public void MaterialCountsRetainBothSidesAcrossHorizontalOffsets()
    {
        var source = File.ReadAllBytes(Fixture("Upgrade/material_pair_2_of_47.png"));
        using var ocr = new OnnxTextRecognizer();
        var area = new Roi(0, 2, 140, 29);
        for (int offset = -6; offset <= 6; offset++)
        {
            var frame = ImageCodec.DecodePng(source);
            for (int y = 0; y < frame.Height; y++)
                Array.Copy(frame.Bgra, (y * frame.Width + Math.Max(-offset, 0)) * 4,
                    frame.Bgra, (y * frame.Width + Math.Max(offset, 0)) * 4, (frame.Width - Math.Abs(offset)) * 4);
            var trace = new List<string>();
            Assert.True(UpgradeNumbers.TryReadMaterialPair(ocr, frame, area, default,
                out int selected, out int stock, out _, trace.Add), $"偏移 {offset}，{string.Join("，", trace)}");
            Assert.Equal((2, 47), (selected, stock));
            if (offset == 6) Assert.Contains(trace, entry => entry.Contains("二值"));
        }
        Assert.False(UpgradeNumbers.TryReadPair("47/2", out _, out _));
        Assert.False(UpgradeNumbers.TryReadPair("2/4/7", out _, out _));
    }

    [Fact]
    public void BlankClippedAndMalformedLinesStayUnknownAndRespectCancellation()
    {
        using var ocr = new OnnxTextRecognizer();
        var frame = ImageCodec.DecodePng(File.ReadAllBytes(Fixture("ApConsumption/ap-7-of-157.png")));
        var area = new Roi(0, 0, frame.Width, frame.Height);
        Assert.Null(NumericOcr.Read(ocr, frame, area with { X = -1 }, false, NumericFormat.ApBalance, default));
        Array.Clear(frame.Bgra);
        Assert.Null(NumericOcr.Read(ocr, frame, area, false, NumericFormat.Integer, default));
        Assert.Throws<OperationCanceledException>(() =>
            NumericOcr.Read(ocr, frame, area, false, NumericFormat.Integer, new CancellationToken(true)));
        Assert.False(NumericOcr.HasShape("+1", NumericFormat.Integer));
        Assert.False(NumericOcr.HasShape("−1", NumericFormat.Integer));
        Assert.False(NumericOcr.HasShape("1O", NumericFormat.Integer));
        Assert.False(NumericOcr.HasShape("10", NumericFormat.Level));
        Assert.False(NumericOcr.HasShape("90", NumericFormat.Percent));
        Assert.False(NumericOcr.HasShape("0/6", NumericFormat.Percent));
        Assert.True(NumericOcr.HasShape("LV100", NumericFormat.Level));
        Assert.True(NumericOcr.HasShape("90%", NumericFormat.Percent));
        Assert.Equal(1234567, MedalPoolReader.ParseBalance("1,234,567"));
        Assert.Equal(1234567, MedalPoolReader.ParseBalance("1234567"));
        Assert.Null(MedalPoolReader.ParseBalance("1234,567"));
        Assert.Null(MedalPoolReader.ParseBalance("1,23"));
        Assert.Null(MedalPoolReader.ParseBalance("2,,000"));
    }
}
