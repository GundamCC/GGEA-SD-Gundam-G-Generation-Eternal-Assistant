using System.IO;
using GGEA.App.Automation;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public class UpgradeMaterialTests
{
    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task UnitInfoReplay_AfterSubmitOrCancelWaitsUntilPreviewIsGone(int width)
    {
        var unit = UnitInfoTitleTests.Frame(width);
        var preview = ImageCodec.DecodePng(FiveSilverPreview());
        DismantleEntryTests.Paste(preview.Bgra, "resources/templates/dialog/cancel.png", 589, 936);
        // 材料窗口仍遮在上方时，底下透出的单位资料标题不能证明提交或取消已生效。
        var source = ImageCodec.DecodePng(unit);
        for (var y = 0; y < 108; y++)
            Buffer.BlockCopy(source.Bgra, y * 1920 * 4, preview.Bgra, y * 1920 * 4, 570 * 4);
        var covered = ImageCodec.EncodePng(preview.Bgra, 1920, 1080);
        using var ocr = new OnnxTextRecognizer();
        foreach (var current in new[] { true, false })
        {
            // 刷新期变化只取消，仍在有效期内只提交一次。操作后的旧帧不允许重发。
            var after = new Queue<byte[]>([covered, unit]);
            var adb = new FakeAdbService(covered);
            adb.ScreenshotProvider = () => adb.Taps.Count == 0 ? covered : after.Dequeue();
            using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog(), textOcr: ocr);
            var materials = new UpgradeMaterialService(automation, ocr);
            Assert.Equal(current, await materials.ApplyAsync("test", 5, default, () => current));
            Assert.Empty(after);
            var tap = Assert.Single(adb.Taps);
            Assert.InRange(tap.X, current ? 1030 : 760, current ? 1270 : 780);
            Assert.InRange(tap.Y, 930, 1050);
            Assert.Empty(adb.Swipes);
        }
    }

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
    [InlineData(false, false, false, 0)]
    [InlineData(false, false, false, 380)]
    [InlineData(true, false, false, 190)]
    [InlineData(true, true, false, 190)]
    [InlineData(true, true, true, 190)]
    public async Task Apply_SubmitsOnceAndOnlyAdvancesTheLevelUpScreen(bool levelUp, bool missingBack, bool neverArrives, int offset)
    {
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
        Assert.Empty(adb.Swipes);
        Assert.Equal(levelUp ? 4 : 3, adb.Taps.Count);
        Assert.All(adb.Taps.Take(2), tap => Assert.Equal((770 + offset, 345), tap));
        Assert.InRange(adb.Taps[2].X, 1030, 1270);
        if (levelUp) Assert.InRange(adb.Taps[3].X, 810, 1110);
    }

    [Theory]
    [InlineData(3, 3)]
    [InlineData(4, 3)]
    [InlineData(5, 1)]
    [InlineData(6, 1)]
    public async Task Apply_FindsPreselectedBronzeBelowSpecialsAndSubmitsOnFirstButton(int specials, int expectedSwipes)
    {
        var source = ImageCodec.DecodePng(TwoBronzePreview(useLocalFrame: false));
        var entry = TestImageFactory.StageFrame("resources/templates/upgrade/title_lv_materials.png", 884, 64);
        var upper = MaterialPage(source, specials, bottom: false);
        var lower = MaterialPage(source, specials, bottom: true);
        var submit = MaterialPage(source, specials, bottom: true, confirm: true);
        var fading = ImageCodec.DecodePng(submit);
        DismantleEntryTests.Paste(fading.Bgra, "resources/templates/upgrade/title_unit_info.png", 220, 25);
        var stale = ImageCodec.EncodePng(fading.Bgra, 1920, 1080);
        var unit = TestImageFactory.StageFrame("resources/templates/upgrade/title_unit_info.png", 220, 25);
        var adb = new FakeAdbService(entry);
        int lastSwipe = 0, finalReads = 0, afterSubmit = 0;
        adb.ScreenshotProvider = () =>
        {
            if (adb.Taps.Count > 0) return ++afterSubmit == 1 ? stale : unit;
            int count = adb.Swipes.Count;
            if (count == 0) return adb.ScreenshotCount == 1 ? entry : upper;
            Assert.InRange(count, 1, expectedSwipes);
            // 每次滑动先返回旧页。三档跨行时，提交前仍需回看上页，不能只靠下页铜的 2/47。
            if (count != lastSwipe)
            {
                lastSwipe = count;
                return count % 2 == 1 ? upper : lower;
            }
            if (count < expectedSwipes) return count % 2 == 1 ? lower : upper;
            // 标题只在入场帧出现。最后一页按钮仅亮一帧，再取图就错过了提交机会。
            Assert.True(finalReads < 2);
            return ++finalReads == 2 ? submit : lower;
        };
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog(), textOcr: ocr);
        Assert.True(await new UpgradeMaterialService(automation, ocr).ApplyAsync("test", 2, default));
        Assert.Equal(expectedSwipes, adb.Swipes.Count);
        for (int i = 0; i < adb.Swipes.Count; i++)
        {
            var (x1, y1, x2, y2, _) = adb.Swipes[i];
            Assert.Equal(i % 2 == 0 ? (865, 475, 865, 275) : (865, 275, 865, 475), (x1, y1, x2, y2));
        }
        Assert.Equal(2, finalReads);
        Assert.Equal(2, afterSubmit);
        var tap = Assert.Single(adb.Taps);
        Assert.InRange(tap.X, 1030, 1270);
        Assert.InRange(tap.Y, 930, 1050);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Apply_DoesNotGuessOrReswipeWhenMissingEvidence(bool unreadableSilver, bool reachedBottom)
    {
        var source = ImageCodec.DecodePng(TwoBronzePreview(useLocalFrame: false));
        var upper = ImageCodec.DecodePng(MaterialPage(source, 3, bottom: false, title: true, confirm: true));
        if (unreadableSilver) TestImageFactory.PasteBlock(upper.Bgra, 1920, 140, 33, 1270, 382, 20);
        var entry = ImageCodec.EncodePng(upper.Bgra, 1920, 1080);
        var lower = ImageCodec.DecodePng(MaterialPage(source, 3, bottom: true, confirm: true));
        // 已到底时只留下铜的数量，不提供图标。强化按钮一直可见也不能点击。
        TestImageFactory.PasteBlock(lower.Bgra, 1920, 140, 122, 510, 260, 20);
        var missing = ImageCodec.EncodePng(lower.Bgra, 1920, 1080);
        var adb = new FakeAdbService(entry);
        using var cancel = new CancellationTokenSource();
        adb.ScreenshotProvider = () =>
        {
            if (adb.ScreenshotCount == 4) cancel.Cancel();
            return reachedBottom && adb.Swipes.Count > 0 ? missing : entry;
        };
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog(), textOcr: ocr);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new UpgradeMaterialService(automation, ocr).ApplyAsync("test", 2, cancel.Token));
        Assert.Empty(adb.Taps);
        if (unreadableSilver) Assert.Empty(adb.Swipes);
        else Assert.Single(adb.Swipes);
    }

    [Theory]
    [InlineData(3, 1340)]
    [InlineData(4, 580)]
    public async Task Apply_AddsSilverOnlyOnItsVerifiedRowWhenBronzeIsEmpty(int specials, int silverX)
    {
        var pages = Enumerable.Range(3, 3).Select(selected =>
        {
            var source = ImageCodec.DecodePng(FiveSilverPreview(selected));
            return new[] { MaterialPage(source, specials, false, title: true),
                MaterialPage(source, specials, true, confirm: true) };
        }).ToArray();
        var unit = TestImageFactory.StageFrame("resources/templates/upgrade/title_unit_info.png", 220, 25);
        var adb = new FakeAdbService(pages[0][0]);
        adb.ScreenshotProvider = () => adb.Taps.Count == 3 ? unit : pages[adb.Taps.Count][adb.Swipes.Count % 2];
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog(), textOcr: ocr);
        Assert.True(await new UpgradeMaterialService(automation, ocr).ApplyAsync("test", 5, default));
        Assert.Equal(3, adb.Taps.Count);
        Assert.All(adb.Taps.Take(2), tap => Assert.Equal((silverX, 345), tap));
        Assert.InRange(adb.Taps[^1].Y, 930, 1050);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    public async Task Apply_CoversThreeRowsIncludingOffsetMiddleRow(int specials)
    {
        var source = ImageCodec.DecodePng(TwoBronzePreview(useLocalFrame: false));
        var top = MaterialPage(source, specials, false, title: true);
        var middle = MaterialPage(source, specials, false, middle: true);
        var bottom = MaterialPage(source, specials, true, confirm: true);
        var unit = TestImageFactory.StageFrame("resources/templates/upgrade/title_unit_info.png", 220, 25);
        var adb = new FakeAdbService(top);
        adb.ScreenshotProvider = () => adb.Taps.Count > 0 ? unit : adb.Swipes.Count switch
        {
            0 => top, 1 or 3 => middle, 2 or 4 => bottom,
            _ => throw new InvalidOperationException("重复滚动材料栏")
        };
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog(), textOcr: ocr);
        Assert.True(await new UpgradeMaterialService(automation, ocr).ApplyAsync("test", 2, default));
        Assert.Equal(specials == 10 ? 2 : 4, adb.Swipes.Count);
        Assert.InRange(Assert.Single(adb.Taps).Y, 930, 1050);
    }

    [Fact]
    public async Task Apply_DoesNotSpendPreselectedSpecialOrRepeatMinusOnOldFrame()
    {
        // 本机可用同一次提升 LV 预览的两行原图回放。仓库只保留复用公开测试夹具的场景。
        byte[] upper, lower;
        if (Environment.GetEnvironmentVariable("GGEA_TEST_MATERIAL_ROWS") is { Length: > 0 } folder)
        {
            upper = File.ReadAllBytes(Path.Combine(folder, "initial.png"));
            lower = File.ReadAllBytes(Path.Combine(folder, "bottom.png"));
        }
        else
        {
            var source = ImageCodec.DecodePng(TwoBronzePreview(useLocalFrame: false));
            var page = ImageCodec.DecodePng(MaterialPage(source, 3, false, title: true, confirm: true));
            DismantleEntryTests.Paste(page.Bgra, "Fixtures/Upgrade/material_pair_2_of_47.png", 510, 382);
            DismantleEntryTests.Paste(page.Bgra, "resources/templates/upgrade/material_minus.png", 611, 271);
            upper = ImageCodec.EncodePng(page.Bgra, 1920, 1080);
            lower = MaterialPage(source, 3, true, confirm: true);
        }
        var adb = new FakeAdbService(upper);
        using var cancel = new CancellationTokenSource();
        adb.ScreenshotProvider = () =>
        {
            if (adb.ScreenshotCount == 6) cancel.Cancel();
            return adb.Swipes.Count % 2 == 0 ? upper : lower;
        };
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog(), textOcr: ocr);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new UpgradeMaterialService(automation, ocr).ApplyAsync("test", 2, cancel.Token));
        Assert.Equal(2, adb.Swipes.Count);
        var minus = Assert.Single(adb.Taps);
        Assert.InRange(minus.X, 630, 638);
        Assert.InRange(minus.Y, 282, 292);
    }

    // 每行五格。特殊格只复用金色素材的 0/30 数量行，避免把活动素材伪装成通用图标。
    internal static byte[] MaterialPage(ScreenImage source, int specials, bool bottom, bool title = false,
        bool confirm = false, bool middle = false)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        if (title) DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/title_lv_materials.png", 884, 64);
        if (confirm) DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/button_apply_lv.png", 1080, 960);
        DismantleEntryTests.Paste(pixels, "resources/templates/dialog/cancel.png", 589, 936);
        int rows = (specials + 7) / 5;
        int row = middle ? 1 : bottom ? rows - 1 : 0;
        for (int col = 0; col < 5; col++)
        {
            int index = row * 5 + col - specials;
            if (index >= 3) break;
            int from = 510 + Math.Max(0, index) * 190, to = 510 + col * 190;
            for (int y = index < 0 ? 382 : 260; y < 415; y++)
                Buffer.BlockCopy(source.Bgra, (y * 1920 + from) * 4, pixels, ((y + (middle ? 7 : 0)) * 1920 + to) * 4, 140 * 4);
        }
        TestImageFactory.PasteColoredBlock(pixels, 1920, 9, 238, 1436, 258, 143, 155, 175);
        int height = rows == 3 ? 76 : 113;
        TestImageFactory.PasteColoredBlock(pixels, 1920, 9, height, 1436, middle ? 337 : bottom ? 496 - height : 258, 224, 246, 255);
        return ImageCodec.EncodePng(pixels, 1920, 1080);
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
        for (int x = 510; x < 510 + offset; x += 190)
            for (int y = 382; y < 415; y++)
                Buffer.BlockCopy(pixels, (y * 1920 + 510 + offset) * 4, pixels, (y * 1920 + x) * 4, 140 * 4);
        return ImageCodec.EncodePng(pixels, 1920, 1080);
    }
}
