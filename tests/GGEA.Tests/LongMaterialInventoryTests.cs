using System.IO;
using GGEA.App.Automation;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

public sealed class LongMaterialInventoryTests
{
    [Theory]
    [InlineData(1280, 502324)]
    [InlineData(1600, 502324)]
    [InlineData(1920, 502324)]
    [InlineData(2560, 502324)]
    [InlineData(1280, 5502324)]
    [InlineData(1600, 5502324)]
    [InlineData(1920, 5502324)]
    [InlineData(2560, 5502324)]
    public void LastFourNearSilverCornerNeedsBothFullReadings(int width, int expected)
    {
        var preview = SilverPreview(sevenDigits: expected == 5502324);
        var frame = ImageCodec.DecodePng(TestImageFactory.ThroughResolution(preview, width));
        var line = new Roi(700, 384, 140, 29);
        using var ocr = new OnnxTextRecognizer();
        var trace = new List<string>();
        Assert.True(UpgradeNumbers.TryReadMaterialPair(ocr, frame, line, default,
            out var selected, out var stock, out _, trace.Add), string.Join("\n", trace));
        Assert.Equal((0, expected), (selected, stock));
        Assert.Contains($"0/{expected}.", trace[0]);
        var adb = new FakeAdbService([]);
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog(), textOcr: ocr);
        var stacks = Assert.IsType<MaterialStack[]>(new UpgradeMaterialService(automation, ocr).ReadStacks(frame, default));
        Assert.Equal(new MaterialStack(0, expected, true), stacks[1]);
        Assert.Empty(adb.Taps);
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public void FullSizeSevenDigitStockMustFitInsideTheSameCard(int width)
    {
        var preview = SilverPreview(sevenDigits: true, fullSize: true);
        var frame = ImageCodec.DecodePng(TestImageFactory.ThroughResolution(preview, width));
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(new FakeAdbService([]), new TemplateMatcher(), new TestLog(), textOcr: ocr);
        var materials = new UpgradeMaterialService(automation, ocr);
        var stacks = Assert.IsType<MaterialStack[]>(materials.ReadStacks(frame, default));
        Assert.Equal(new MaterialStack(0, 5502324, true), stacks[1]);
        // 放宽到卡片内缘仍被切断时，不得再使用中间 140 像素的部分读数。
        TestImageFactory.PasteBlock(frame.Bgra, frame.Width, 1, 14, 694, 390, 255);
        Assert.Null(materials.ReadStacks(frame, default));
    }

    [Fact]
    public void LongStockNeedsBrightDigitsAndDarkBackingToResolveUncertainContrast()
    {
        var frame = ImageCodec.DecodePng(SilverPreview(true));
        var roi = new Roi(700, 384, 140, 29);
        Assert.True(UpgradeMaterialService.HasBrightMaterialDigits(frame, roi));
        for (int y = roi.Y; y < roi.Y + roi.Height; y++)
        for (int x = roi.X + 6; x < roi.X + roi.Width - 6; x++)
        for (int c = 0; c < 3; c++)
            frame.Bgra[(y * frame.Width + x) * 4 + c] /= 2;
        Assert.False(UpgradeMaterialService.HasBrightMaterialDigits(frame, roi));
        TestImageFactory.PasteBlock(frame.Bgra, frame.Width, 140, 29, 700, 384, 250);
        Assert.False(UpgradeMaterialService.HasBrightMaterialDigits(frame, roi));
    }

    // 用已有材料卡字形拼成 0/502324，银卡右下斜边保留原像素。
    // 末位 4 的横画接近右边，和斜边同时出现的竖画则相隔较远。
    private static byte[] SilverPreview(bool sevenDigits, bool fullSize = false)
    {
        var frame = ImageCodec.DecodePng(UpgradeMaterialTests.FiveSilverPreview());
        var cards = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(
            AppContext.BaseDirectory, "Fixtures", "Upgrade", "material_counts.png")));
        var two = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(
            AppContext.BaseDirectory, "Fixtures", "Upgrade", "material_pair_2_of_47.png")));
        Copy(cards, 55, 122, 32, 0);    // 0/
        Copy(cards, 237, 122, 17, 32);  // 5
        Copy(cards, 55, 122, 17, 49);   // 0
        Copy(two, 40, 0, 16, 66);       // 2
        Copy(cards, 86, 122, 17, 83);   // 3
        Copy(two, 40, 0, 16, 100);      // 2
        Copy(cards, 266, 122, 18, 117); // 4
        if (sevenDigits)
        {
            // 将首位 5 重复一次，分别模拟按原字号居中和压缩到卡片内侧两种排版。
            using var pixels = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Bgra);
            using var row = pixels[new Rect(700, 382, 135, 33)];
            using var prefix = row[new Rect(0, 0, 49, 33)];
            using var stock = row[new Rect(32, 0, 103, 33)];
            using var wide = new Mat();
            Cv2.HConcat(prefix, stock, wide);
            if (fullSize)
            {
                using var full = pixels[new Rect(694, 382, 152, 33)];
                wide.CopyTo(full);
            }
            else
            {
                row.SetTo(new Scalar(50, 50, 50, 255));
                using var compact = row[new Rect(1, 0, 131, 33)];
                Cv2.Resize(wide, compact, compact.Size(), interpolation: InterpolationFlags.Area);
            }
        }
        return ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height);

        // 29 像素数字行上下各保留两行，供生产代码在同帧偏移复核。
        void Copy(ScreenImage source, int x, int y, int length, int offset)
        {
            for (var row = 0; row < 33; row++)
                Buffer.BlockCopy(source.Bgra, ((y + row) * source.Width + x) * 4,
                    frame.Bgra, ((382 + row) * frame.Width + 700 + offset) * 4, length * 4);
        }
    }
}
