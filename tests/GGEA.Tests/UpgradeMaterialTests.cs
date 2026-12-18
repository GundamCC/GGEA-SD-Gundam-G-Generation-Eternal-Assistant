using System.IO;
using GGEA.App.Automation;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public class UpgradeMaterialTests
{
    // 只保留故障数量行的灰度值。本机可另外回放完整弹窗，不将玩家截图放入仓库。
    internal static byte[] TwoBronzePreview(bool useLocalFrame = true)
    {
        if (useLocalFrame && Environment.GetEnvironmentVariable("GGEA_TEST_MATERIAL_FRAME") is { Length: > 0 } path)
            return File.ReadAllBytes(path);
        var frame = ImageCodec.DecodePng(FiveSilverPreview(0));
        DismantleEntryTests.Paste(frame.Bgra, "Fixtures/Upgrade/material_pair_2_of_47.png", 890, 382);
        DismantleEntryTests.Paste(frame.Bgra, "resources/templates/dialog/cancel.png", 589, 936);
        return ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height);
    }

    [Fact]
    public void ShortMaterialPairNeedsTwoMatchingReadsAndRetainsStock()
    {
        var frame = ImageCodec.DecodePng(TwoBronzePreview());
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(new FakeAdbService([]), new TemplateMatcher(), new TestLog(), textOcr: ocr);
        var service = new UpgradeMaterialService(automation, ocr);
        var roi = new Roi(890, 384, 140, 29);
        Assert.Null(UpgradeNumbers.Read(ocr, frame, roi, false, default, out _));
        Assert.Null(UpgradeNumbers.Read(ocr, frame, roi with { Y = 382 }, false, default, out _));
        Assert.Equal("2/47", UpgradeNumbers.Read(ocr, frame, roi with { Y = 386 }, false, default, out _));
        Assert.Equal("2/47", UpgradeNumbers.Read(ocr, frame, roi, false, default, out _, trimLeft: true));
        var stacks = Assert.IsType<MaterialStack[]>(service.ReadStacks(frame, default));
        Assert.Equal(new MaterialStack(2, 47, true), stacks[0]);
        Assert.Equal(0, stacks[1].Selected);
        Assert.Equal(0, stacks[2].Selected);
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GGEA_TEST_MATERIAL_FRAME")))
            Assert.Equal((17780, 4160), (stacks[1].Stock, stacks[2].Stock));
        Assert.True(service.TryReadPreview(frame, default, out var cancel));
        Assert.InRange(cancel!.Value.CenterX, 760, 780);
        TestImageFactory.PasteBlock(frame.Bgra, frame.Width, 140, 33, 890, 382, 20);
        Assert.Null(service.ReadStacks(frame, default));
        Assert.True(service.TryReadPreview(frame, default, out var stillCancelable));
        Assert.Equal(cancel, stillCancelable);
    }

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
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Apply_SubmitsOnceAndOnlyAdvancesTheLevelUpScreen(bool levelUp, bool missingBack, bool neverArrives)
    {
        var offset = levelUp ? 190 : 0;
        var preview = FiveSilverPreview(offset: offset);
        var initial = FiveSilverPreview(selected: 3, offset: offset);
        var four = FiveSilverPreview(selected: 4, offset: offset);
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        var transition = ImageCodec.EncodePng(pixels, 1920, 1080);
        DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/title_unit_info.png", 220, 25);
        var unitWithoutBack = ImageCodec.EncodePng(pixels, 1920, 1080);
        DismantleEntryTests.Paste(pixels, "resources/templates/common/back.png", 10, 10);
        var unit = ImageCodec.EncodePng(pixels, 1920, 1080);
        DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/title_lv_up_complete.png", 810, 240);
        TapToNextOcrSamples.Paste(pixels, 1920, 300, 60, 810, 948);
        var result = ImageCodec.EncodePng(pixels, 1920, 1080);
        var resultFrames = 0;
        var adb = new FakeAdbService(initial);
        var remainingPreviewFrames = 2;
        adb.ScreenshotProvider = () =>
        {
            if (adb.Taps.Count == 0) return initial;
            if (adb.Taps.Count == 1) return four;
            if (adb.Taps.Count == 2 || remainingPreviewFrames-- > 0) return preview;
            if (levelUp && adb.Taps.Count == 3 && ++resultFrames == 1) return result;
            return neverArrives ? transition : missingBack ? unitWithoutBack : unit;
        };
        using var ocr = new OnnxTextRecognizer();
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log, textOcr: ocr);
        var directory = Directory.CreateTempSubdirectory("ggea-upgrade-observation-");
        try
        {
            var materials = new UpgradeMaterialService(automation, ocr, new RecognitionEvidence(directory.FullName, log));
            if (neverArrives)
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => materials.ApplyAsync("test", 5, default));
                Assert.Contains("点击 TAP TO NEXT 后确认单位资料页", error.Message);
                Assert.Contains("未识别页面", error.Message);
                using var zip = System.IO.Compression.ZipFile.OpenRead(Assert.Single(directory.GetFiles("*.zip")).FullName);
                using var frame = zip.GetEntry("frame.png")!.Open();
                using var copy = new MemoryStream();
                frame.CopyTo(copy);
                Assert.Equal(ImageCodec.DecodePng(transition).Bgra, ImageCodec.DecodePng(copy.ToArray()).Bgra);
                using var metadata = zip.GetEntry("diagnostic.json")!.Open();
                using var json = System.Text.Json.JsonDocument.Parse(metadata);
                Assert.Equal("未识别页面", json.RootElement.GetProperty("context").GetProperty("page").GetString());
                Assert.Equal(4, adb.Taps.Count);
                return;
            }
            Assert.True(await materials.ApplyAsync("test", 5, default));
            Assert.Empty(directory.GetFiles());
            Assert.Equal(levelUp ? 1 : 0, log.Entries.Count(e => e.Message.Contains("已发送 TAP TO NEXT 点击")));
            Assert.Contains(log.Entries, e => e.Message.Contains("已确认单位资料页"));
        }
        finally { directory.Delete(recursive: true); }
        Assert.Equal(levelUp ? 4 : 3, adb.Taps.Count);
        Assert.All(adb.Taps.Take(2), tap => Assert.Equal((770 + offset, 345), tap));
        Assert.InRange(adb.Taps[2].X, 1030, 1270);
        if (levelUp) Assert.InRange(adb.Taps[3].X, 810, 1110);
    }

    [Fact]
    public async Task ReturnUsesArrowOnFirstVisibleFrameAfterMiss()
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/title_unit_info.png", 220, 25);
        var waiting = ImageCodec.EncodePng(pixels, 1920, 1080);
        DismantleEntryTests.Paste(pixels, "resources/templates/stage/history_back.png", 80, 27);
        var ready = ImageCodec.EncodePng(pixels, 1920, 1080);
        pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        DismantleEntryTests.Paste(pixels, UpgradeListService.TitleTemplate, 220, 25);
        DismantleEntryTests.Paste(pixels, "resources/templates/common/back.png", 10, 10);
        var list = ImageCodec.EncodePng(pixels, 1920, 1080);
        var adb = new FakeAdbService(waiting);
        var frames = new Queue<byte[]>([waiting, ready, list]);
        adb.ScreenshotProvider = frames.Dequeue;
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog(), textOcr: ocr);
        await new UpgradeMaterialService(automation, ocr).ReturnFromUnitAsync("test", default);
        Assert.Empty(frames);
        Assert.Equal(2, adb.Taps.Count);
        Assert.InRange(adb.Taps[0].X, 115, 132);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReturnHandlesDelayedLevelUpBeforeOrAfterBack(bool sawUnitFirst)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/title_unit_info.png", 220, 25);
        DismantleEntryTests.Paste(pixels, "resources/templates/common/back.png", 10, 10);
        var unit = ImageCodec.EncodePng(pixels, 1920, 1080);
        var result = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Upgrade/mumu-late-level-up.png"));
        pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        DismantleEntryTests.Paste(pixels, UpgradeListService.TitleTemplate, 220, 25);
        DismantleEntryTests.Paste(pixels, "resources/templates/common/back.png", 10, 10);
        var list = ImageCodec.EncodePng(pixels, 1920, 1080);
        var frames = new Queue<byte[]>();
        if (sawUnitFirst) frames.Enqueue(unit);
        foreach (var frame in new[] { result, result, unit, unit, list }) frames.Enqueue(frame);
        var adb = new FakeAdbService(unit) { ScreenshotProvider = frames.Dequeue };
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog(), textOcr: ocr);
        await new UpgradeMaterialService(automation, ocr).ReturnFromUnitAsync("test", default);
        Assert.Empty(frames);
        Assert.Equal(sawUnitFirst ? 4 : 3, adb.Taps.Count);
        Assert.InRange(adb.Taps[^3].X, 810, 1110);
        Assert.InRange(adb.Taps[^3].Y, 930, 1030);
        Assert.InRange(adb.Taps[^1].X, 0, 220);
        if (sawUnitFirst) Assert.Equal(adb.Taps[0], adb.Taps[^1]);
    }

    [Fact]
    public async Task Apply_ObservesMissedSelectionWithoutSubmittingOrRepeating()
    {
        var initial = FiveSilverPreview(selected: 0);
        var adb = new FakeAdbService(initial);
        using var cancel = new CancellationTokenSource();
        var staleFrames = 0;
        adb.ScreenshotProvider = () =>
        {
            if (adb.Taps.Count >= 1 && ++staleFrames == 3) cancel.Cancel();
            return initial;
        };
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog(), textOcr: ocr);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new UpgradeMaterialService(automation, ocr).ApplyAsync("test", 5, cancel.Token));
        Assert.Single(adb.Taps);
        Assert.All(adb.Taps, tap => Assert.Equal((770, 345), tap));
    }

    internal static byte[] FiveSilverPreview(int selected = 5, int offset = 0)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/title_lv_materials.png", 884, 64);
        DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/button_apply_lv.png", 1080, 960);
        var patch = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Upgrade", "material_counts.png")));
        // 从同一张实机样本取 0、3 或 4 的字形替换银材料已选数量，保留库存 465。
        var source = selected switch { 0 => 55, 3 => 86, 4 => 266, _ => 236 };
        if (selected != 5)
            for (var y = 124; y < 153; y++)
                Buffer.BlockCopy(patch.Bgra, (y * patch.Width + source) * 4, patch.Bgra, (y * patch.Width + 236) * 4, 18 * 4);
        for (var y = 0; y < patch.Height; y++)
            Buffer.BlockCopy(patch.Bgra, y * patch.Width * 4, pixels, ((260 + y) * 1920 + 492 + offset) * 4, patch.Width * 4);
        return ImageCodec.EncodePng(pixels, 1920, 1080);
    }
}
