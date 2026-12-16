using System.IO;
using GGEA.App.Automation;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed class UpgradeListTests
{
    [Theory]
    [InlineData("ascending", UpgradeSortDirection.Ascending)]
    [InlineData("descending", UpgradeSortDirection.Ascending)]
    [InlineData("ascending", UpgradeSortDirection.Descending)]
    public async Task EnsureDirection_UsesCurrentDirectionAndConfirmsTarget(string initial, UpgradeSortDirection target)
    {
        var before = ListFrame(initial);
        var targetName = target.ToString().ToLowerInvariant();
        var after = ListFrame(targetName);
        var adb = new FakeAdbService(before);
        adb.ScreenshotProvider = () => adb.Taps.Count == 0 ? before : after;
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        Assert.True(await new UpgradeListService(automation).EnsureDirectionAsync("device", target));
        if (initial == targetName) Assert.Empty(adb.Taps);
        else Assert.Equal((1784, initial == "ascending" ? 901 : 899), Assert.Single(adb.Taps));
    }

    [Theory]
    [InlineData("filtered_ld720.png")]
    [InlineData("filtered_ld1080_lv1.png")]
    public async Task RequestOpensFirstFilteredCard(string fixture)
    {
        var png = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Upgrade", fixture));
        var normalized = GameResolution.ReadPng(png).Normalize(png);
        var adb = new FakeAdbService(normalized);
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        var service = new UnitUpgradeService(automation, ocr);
        await service.SelectFirstUnitAsync("device", default);
        Assert.Equal((428, 434), Assert.Single(adb.Taps));
    }

    [Theory]
    [InlineData("filtered_ld720.png", 140, 7, 102, 53)]
    [InlineData("filtered_ld720.png", 250, 273, 73, 32)]
    [InlineData("filtered_ld720.png", 1081, 566, 68, 63, true)]
    [InlineData("filtered_ld1080_lv1.png", 381, 417, 95, 34)]
    [InlineData("filtered_ld1080_lv1.png", 1610, 846, 130, 113, true)]
    public void RequestRequiresListTitleAndFirstCard(string fixture, int x, int y, int width, int height, bool visible = false)
    {
        var png = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Upgrade", fixture));
        var native = ImageCodec.DecodePng(png);
        for (var row = y; row < y + height; row++)
            Array.Clear(native.Bgra, 4 * (row * native.Width + x), 4 * width);
        var masked = ImageCodec.EncodePng(native.Bgra, native.Width, native.Height);
        var frame = ImageCodec.DecodePng(GameResolution.ReadPng(masked).Normalize(masked));
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(new FakeAdbService([]), new TemplateMatcher(), new TestLog());
        Assert.Equal(visible, new UnitUpgradeService(automation, ocr).FindFirstUnit(frame, default) is not null);
    }

    [Theory]
    [InlineData(0, 70, 70)]
    [InlineData(1, 1, 60)]
    [InlineData(2, 1, 90)]
    public void UnitDetailReadsTwoNumericLevelsBeforeChoosingButton(int sample, int current, int cap)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/title_unit_info.png", 217, 18);
        DismantleEntryTests.Paste(pixels, "resources/templates/common/back.png", 40, 14);
        DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/button_lv_upgrade.png", 1590, 315);
        var levels = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Upgrade/unit_levels.png")));
        for (int y = 0; y < 66; y++)
            Buffer.BlockCopy(levels.Bgra, (sample * 66 + y) * 180 * 4, pixels,
                ((306 + y) * 1920 + 1328) * 4, 180 * 4);
        var frame = new ScreenImage { Width = 1920, Height = 1080, Bgra = pixels };
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(new FakeAdbService([]), new TemplateMatcher(), new TestLog());
        var upgrade = new UnitUpgradeService(automation, ocr);
        var result = Assert.IsType<UnitUpgradeService.UnitLevel>(upgrade.ReadUnit(frame, default));
        Assert.Equal((current, cap), (result.Current, result.Maximum));
        Assert.Equal(current == cap, result.Button.CenterX < 220);
        for (int y = 326; y < 368; y++) Array.Clear(pixels, (y * 1920 + 1448) * 4, 56 * 4);
        Assert.Null(upgrade.ReadUnit(frame, default));
    }

    [Theory]
    [InlineData("1", 2, true)]
    [InlineData("113", 2, true)]
    [InlineData("-13", 3, false)]
    [InlineData("−13", 3, true)]
    [InlineData("13", 2, false)]
    public void LevelRejectsHighScoreWhenGlyphsDisagree(string text, int count, bool whole)
    {
        var read = new UpgradeNumbers.LevelReading(180, count, whole, new(text, 1, 1));
        Assert.Null(read.Value);
    }

    [Fact]
    public void LdUnitDetailsRecognizeOneOfSeventyFromSavedEvidence()
    {
        var file = Environment.GetEnvironmentVariable("GGEA_TEST_LD_LEVEL_EVIDENCE");
        if (string.IsNullOrEmpty(file)) return;
        using var archive = System.IO.Compression.ZipFile.OpenRead(file);
        using var source = archive.GetEntry("frame.png")!.Open();
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        using var automation = new AutomationService(new FakeAdbService([]), new TemplateMatcher(), new TestLog());
        using var ocr = new OnnxTextRecognizer();
        var unit = new UnitUpgradeService(automation, ocr).ReadUnit(ImageCodec.DecodePng(buffer.ToArray()), default);
        Assert.NotNull(unit);
        Assert.Equal((1, 70), (unit.Current, unit.Maximum));
    }

    [Fact]
    public void LevelCountsRepeatedDigitsAndRejectsVisibleMinus()
    {
        var levels = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Upgrade/unit_levels.png")));
        var screen = new ScreenImage { Width = 100, Height = 59, Bgra = TestImageFactory.CreateBgra(100, 59, 20) };
        for (var y = 0; y < screen.Height; y++)
        {
            // 现有实机数字 1 和 0 拼成三位数，重复的零必须各占一个字形。
            Buffer.BlockCopy(levels.Bgra, ((69 + y) * 180 + 81) * 4, screen.Bgra, (y * 100 + 17) * 4, 17 * 4);
            foreach (var x in new[] { 36, 67 })
                Buffer.BlockCopy(levels.Bgra, ((3 + y) * 180 + 70) * 4, screen.Bgra, (y * 100 + x) * 4, 28 * 4);
        }
        using var ocr = new OnnxTextRecognizer();
        var area = new Roi(0, 0, 100, 59);
        var read = UpgradeNumbers.ReadLevel(ocr, screen, area, default);
        Assert.Equal(3, read.GlyphCount);
        Assert.Equal(100, read.Value);
        // 用一行低亮度像素连接两个零，复现低分辨率放大后的粘连。
        var joined = new ScreenImage { Width = 100, Height = 59, Bgra = (byte[])screen.Bgra.Clone() };
        Array.Fill(joined.Bgra, (byte)100, (30 * 100 + 48) * 4, 28 * 4);
        Assert.Equal(3, UpgradeNumbers.ReadLevel(ocr, joined, area, default).GlyphCount);
        for (var y = 29; y < 33; y++)
            Array.Fill(screen.Bgra, (byte)245, (y * 100 + 1) * 4, 12 * 4);
        var signed = UpgradeNumbers.ReadLevel(ocr, screen, area, default);
        Assert.False(signed.WholeGlyphs);
        Assert.Null(signed.Value);
    }

    [Fact]
    public async Task UnitTitleCanAppearBeforeLevelsAndButton()
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        var transition = ImageCodec.EncodePng(pixels, 1920, 1080);
        DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/title_unit_info.png", 217, 18);
        var title = ImageCodec.EncodePng(pixels, 1920, 1080);
        Array.Clear(pixels);
        var levels = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Upgrade/unit_levels.png")));
        for (var y = 0; y < 66; y++)
            Buffer.BlockCopy(levels.Bgra, (66 + y) * 180 * 4, pixels, ((306 + y) * 1920 + 1328) * 4, 180 * 4);
        var waiting = ImageCodec.EncodePng(pixels, 1920, 1080);
        DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/button_lv_upgrade.png", 1590, 315);
        var frames = new Queue<byte[]>([transition, title, waiting, waiting, ImageCodec.EncodePng(pixels, 1920, 1080)]);
        var adb = new FakeAdbService(transition) { ScreenshotProvider = frames.Dequeue };
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog(), textOcr: ocr);
        var hit = await new UnitUpgradeService(automation, ocr).WaitForUnitAsync("test", default);
        Assert.Equal((1, 60), (hit.Current, hit.Maximum));
        Assert.Empty(frames);
        Assert.Empty(adb.Taps);
    }

    [Fact]
    public async Task UnitVerificationFailureSavesLevelsAndMatchesBeforeRecovery()
    {
        var list = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Upgrade/filtered_ld1080_lv1.png"));
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/title_unit_info.png", 217, 18);
        DismantleEntryTests.Paste(pixels, "resources/templates/common/back.png", 40, 14);
        var levels = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Upgrade/unit_levels.png")));
        for (var y = 0; y < 66; y++)
            Buffer.BlockCopy(levels.Bgra, ((66 + y) * 180) * 4, pixels, ((306 + y) * 1920 + 1328) * 4, 180 * 4);
        var failed = ImageCodec.EncodePng(pixels, 1920, 1080);
        var adb = new FakeAdbService(list);
        adb.ScreenshotProvider = () => adb.Taps.Count == 0 ? list : failed;
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log, textOcr: ocr);
        var dir = Directory.CreateTempSubdirectory("ggea-level-test-");
        try
        {
            var upgrade = new UnitUpgradeService(automation, ocr, new RecognitionEvidence(dir.FullName, log));
            await Assert.ThrowsAsync<InvalidOperationException>(() => upgrade.ApplyFromFilteredListAsync("test", 1, default));
            Assert.Single(adb.Taps);
            using var zip = System.IO.Compression.ZipFile.OpenRead(Assert.Single(dir.GetFiles("*.zip")).FullName);
            using var png = zip.GetEntry("frame.png")!.Open();
            using var copy = new MemoryStream();
            png.CopyTo(copy);
            Assert.Equal(ImageCodec.DecodePng(failed).Bgra, ImageCodec.DecodePng(copy.ToArray()).Bgra);
            using var metadata = zip.GetEntry("diagnostic.json")!.Open();
            using var json = System.Text.Json.JsonDocument.Parse(metadata);
            var context = json.RootElement.GetProperty("context");
            Assert.Equal("1", context.GetProperty("current").GetProperty("Ocr").GetProperty("Text").GetString());
            Assert.Equal("60", context.GetProperty("maximum").GetProperty("Ocr").GetProperty("Text").GetString());
            Assert.True(context.GetProperty("current").GetProperty("Ocr").GetProperty("MinimumConfidence").GetDouble() >= .80);
            Assert.True(context.GetProperty("title").GetProperty("best").GetProperty("Confidence").GetDouble() >= .90);
            Assert.True(context.GetProperty("backButton").GetProperty("Confidence").GetDouble() >= .90);
            Assert.False(context.GetProperty("lvButton").GetProperty("accepted").GetBoolean());
            Assert.True(context.GetProperty("lvButton").GetProperty("best").GetProperty("Confidence").GetDouble() < .90);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task MissingFilteredCard_SavesLastFrameWithoutSelectingOrAssumingMaxLevel()
    {
        var list = ListFrame("ascending");
        var adb = new FakeAdbService(list);
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log, textOcr: ocr);
        var dir = Directory.CreateTempSubdirectory("ggea-filtered-card-");
        try
        {
            var upgrade = new UnitUpgradeService(automation, ocr, new RecognitionEvidence(dir.FullName, log));
            await Assert.ThrowsAsync<InvalidOperationException>(() => upgrade.ApplyFromFilteredListAsync("test", 5, default));
            Assert.Empty(adb.Taps);
            using var zip = System.IO.Compression.ZipFile.OpenRead(Assert.Single(dir.GetFiles("*.zip")).FullName);
            using var metadata = zip.GetEntry("diagnostic.json")!.Open();
            using var json = System.Text.Json.JsonDocument.Parse(metadata);
            Assert.True(json.RootElement.GetProperty("context").GetProperty("onList").GetBoolean());
            using var png = zip.GetEntry("frame.png")!.Open();
            using var copy = new MemoryStream();
            png.CopyTo(copy);
            Assert.Equal(ImageCodec.DecodePng(list).Bgra, ImageCodec.DecodePng(copy.ToArray()).Bgra);
        }
        finally { dir.Delete(true); }
    }

    // 两个正例来自独立实机帧，仅保留右下角按钮以隔离背景和模板来源。
    private static byte[] ListFrame(string direction)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        DismantleEntryTests.Paste(pixels, UpgradeListService.TitleTemplate, 217, 18);
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Upgrade", $"sort_{direction}.png");
        var icon = ImageCodec.DecodePng(File.ReadAllBytes(path));
        for (var y = 0; y < icon.Height; y++)
            Buffer.BlockCopy(icon.Bgra, y * icon.Width * 4, pixels, ((858 + y) * 1920 + 1742) * 4, icon.Width * 4);
        return ImageCodec.EncodePng(pixels, 1920, 1080);
    }
}
