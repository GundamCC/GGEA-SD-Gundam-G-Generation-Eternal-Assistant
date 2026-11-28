using System.IO;
using GGEA.App.Automation;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public class UpgradeMaterialTests
{
    [Fact]
    public void Allocate_UsesAvailableBronzeBeforeSilverAndGold()
    {
        MaterialStack[] stocks = [new(0, 2, true), new(1, 2, true), new(0, 4, true)];
        Assert.Equal(new[] { 2, 2, 1 }, UpgradeMaterialService.Allocate(stocks, 5));
        stocks[0] = new(0, 2, false);
        Assert.Equal(new[] { 0, 2, 3 }, UpgradeMaterialService.Allocate(stocks, 5));
        stocks[2] = new(0, 0, false);
        Assert.Null(UpgradeMaterialService.Allocate(stocks, 5));
    }

    [Fact]
    public void ReadStacks_RecognizesDimmedZeroAndFiveSelectedSilver()
    {
        var frame = ImageCodec.DecodePng(FiveSilverPreview());
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(new FakeAdbService([]), new TemplateMatcher(), new TestLog(), textOcr: ocr);
        var result = new UpgradeMaterialService(automation, ocr).ReadStacks(frame, default);
        Assert.Equal(new MaterialStack[] { new(0, 0, false), new(5, 465, true), new(0, 30, true) }, result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Apply_SubmitsOnceAndOnlyAdvancesTheLevelUpScreen(bool levelUp)
    {
        var preview = FiveSilverPreview();
        var initial = FiveSilverPreview(emptySilver: true);
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/title_unit_info.png", 220, 25);
        DismantleEntryTests.Paste(pixels, "resources/templates/common/back.png", 10, 10);
        var unit = ImageCodec.EncodePng(pixels, 1920, 1080);
        DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/title_lv_up_complete.png", 810, 240);
        TapToNextOcrSamples.Paste(pixels, 1920, 300, 60, 810, 948);
        var result = ImageCodec.EncodePng(pixels, 1920, 1080);
        TapToNextOcrSamples.Paste(pixels, 1920, 300, 60, 811, 949);
        var shiftedResult = ImageCodec.EncodePng(pixels, 1920, 1080);
        var resultFrames = 0;
        var adb = new FakeAdbService(initial);
        var remainingPreviewFrames = 2;
        adb.ScreenshotProvider = () =>
        {
            if (adb.Taps.Count == 0) return initial;
            // 同档连点之间不应重新进入三栏 OCR 等待。
            Assert.True(adb.Taps.Count >= 5);
            if (adb.Taps.Count == 5 || remainingPreviewFrames-- > 0) return preview;
            if (levelUp && adb.Taps.Count == 6) return ++resultFrames % 2 == 0 ? shiftedResult : result;
            return unit;
        };
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog(), textOcr: ocr);
        Assert.True(await new UpgradeMaterialService(automation, ocr).ApplyAsync("test", 5, default));
        Assert.Equal(levelUp ? 7 : 6, adb.Taps.Count);
        Assert.All(adb.Taps.Take(5), tap => Assert.Equal((770, 345), tap));
        Assert.InRange(adb.Taps[5].X, 1030, 1270);
        if (levelUp) Assert.InRange(adb.Taps[6].X, 810, 1110);
    }

    [Fact]
    public async Task Apply_ObservesMissedSelectionWithoutSubmittingOrRepeating()
    {
        var initial = FiveSilverPreview(emptySilver: true);
        var adb = new FakeAdbService(initial);
        using var cancel = new CancellationTokenSource();
        var staleFrames = 0;
        adb.ScreenshotProvider = () =>
        {
            if (adb.Taps.Count >= 5 && ++staleFrames == 3) cancel.Cancel();
            return initial;
        };
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog(), textOcr: ocr);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new UpgradeMaterialService(automation, ocr).ApplyAsync("test", 5, cancel.Token));
        Assert.Equal(5, adb.Taps.Count);
        Assert.All(adb.Taps, tap => Assert.Equal((770, 345), tap));
    }

    private static byte[] FiveSilverPreview(bool emptySilver = false)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/title_lv_materials.png", 884, 64);
        DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/button_apply_lv.png", 1080, 960);
        var patch = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Upgrade", "material_counts.png")));
        // 用同一张实机样本中金材料的 0 字形替换银材料已选数量，保留库存 465。
        if (emptySilver)
            for (var y = 124; y < 153; y++)
                Buffer.BlockCopy(patch.Bgra, (y * patch.Width + 55) * 4, patch.Bgra, (y * patch.Width + 236) * 4, 18 * 4);
        for (var y = 0; y < patch.Height; y++)
            Buffer.BlockCopy(patch.Bgra, y * patch.Width * 4, pixels, ((260 + y) * 1920 + 492) * 4, patch.Width * 4);
        return ImageCodec.EncodePng(pixels, 1920, 1080);
    }
}
