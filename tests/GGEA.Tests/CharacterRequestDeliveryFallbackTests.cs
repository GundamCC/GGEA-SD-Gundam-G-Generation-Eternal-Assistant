using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using System.IO;
using System.Text.Json;

namespace GGEA.Tests;

public partial class CharacterRequestPageTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestDevelopment_TimeoutContinuesOrRefreshRestartsFromFirstSlot(bool refresh)
    {
        var request = WorkerRequest();
        var list = Encode(CreateList(false, true, true));
        var back = ConfigService.ResolvePath("resources/templates/common/back.png");
        var frame = Empty();
        PasteTemplate(frame, "title_character_requests.png", 216, 17);
        PasteTemplate(frame, "button_next_character.png", 1869, 502);
        Paste(frame, back, 40, 14);
        var next = ImageCodec.DecodePng(Encode(frame));
        PasteTemplate(frame, "title_deliver_unit.png", 1403, 246);
        PasteTemplate(frame, "button_obtain.png", 1554, 839);
        Paste(frame, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/delivery_number1.png"), 1538, 243);
        Paste(frame, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/delivery_scirocco_portrait.png"), 544, 467);
        var obtain = Encode(frame);

        // 后续栏位用同一款手动委托，只有返回按钮，不会产生第二次交付或补开发。
        PasteTemplate(next, "label_special_request.png", 1423, 172);
        PasteTemplate(next, "title_special_request.png", 1472, 247);
        PasteManualFive(next);
        var manual = Encode(next);
        var cancel = ConfigService.ResolvePath("resources/templates/develop/delivery/cancel.png");
        var preview = Empty();
        Paste(preview, ConfigService.ResolvePath("resources/templates/develop/delivery/preview.png"), 879, 65);
        Paste(preview, cancel, 718, 960);
        var detail = Empty();
        Paste(detail, ConfigService.ResolvePath("resources/templates/develop/delivery/unit_detail.png"), 108, 32);
        Paste(detail, cancel, 718, 960);
        Paste(detail, request.DevelopAllTemplatePath, 1598, 935);
        var frames = new List<byte[]> { list, obtain, Encode(preview), Encode(detail), WorkerMap(request), obtain, list };
        for (int slot = refresh ? 0 : 1; slot < 3; slot++) frames.AddRange([manual, list]);
        var adb = new FakeAdbService(list);
        var old = -1;
        adb.ScreenshotProvider = () =>
        {
            var count = adb.Taps.Count;
            // 各层取消后先回传一次旧帧，防止重复点击同一个取消按钮。
            if (count is >= 3 and <= 6 && old != count) { old = count; return frames[count - 1]; }
            return frames[count];
        };
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        long period = 1;
        int calls = 0;
        using var service = new CharacterRequestService(automation, log, ocr, development: request)
        {
            ReadRefreshPeriod = () => period,
            RestockFromMethods = (_, _, _, _) =>
            {
                calls++;
                if (refresh) { period++; throw new InvalidOperationException("委托已刷新。"); }
                throw new TimeoutException("机体查找算法超时");
            }
        };
        var result = await service.RunFromListAsync("test");
        Assert.Equal(1, calls);
        if (refresh) Assert.Empty(result.FailedRoles);
        else Assert.Contains("机体查找算法超时", Assert.Single(result.FailedRoles));
        Assert.Equal(refresh ? new[] { 427, 427, 962, 1497 } : new[] { 427, 962, 1497 },
            adb.Taps.Where(t => t.Y == 410).Select(t => t.X));
        Assert.Equal(frames.Count - 1, adb.Taps.Count);
        Assert.All(adb.Taps.Skip(2).Take(2), tap => Assert.InRange(tap.X, 665, 890));
        Assert.All(adb.Taps.Skip(4).Take(2), tap => Assert.InRange(tap.X, 0, 225));
    }

    // 从资金委托的「0/5000」取出同字号的「0/5」，完成时用分母的 5 替换分子。
    private static void PasteStrengthProgress(ScreenImage detail, bool completed)
    {
        var progress = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/funding_progress.png")));
        for (int y = 0; y < 32; y++)
        {
            var offset = ((410 + y) * 1920 + 1703) * 4;
            Buffer.BlockCopy(progress.Bgra, ((6 + y) * progress.Width + 2) * 4, detail.Bgra, offset, 48 * 4);
            Buffer.BlockCopy(progress.Bgra, ((6 + y) * progress.Width + 95) * 4, detail.Bgra, offset + 48 * 4, 13 * 4);
            if (completed) Buffer.BlockCopy(detail.Bgra, offset + 36 * 4, detail.Bgra, offset + 9 * 4, 12 * 4);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task StrengthUpgrade_DirectReportAfterLevelUp_UsesFirstFrameOnce(bool adjustmentStalled, bool split)
    {
        var cards = CreateList(true, false, true);
        for (int y = 604; y < 678; y++) Array.Clear(cards.Bgra, (y * 1920 + 191) * 4, 166 * 4);
        var list = Encode(cards);
        var (_, _, reward, done) = CaptureReportFrames();
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var back = ConfigService.ResolvePath("resources/templates/common/back.png");
        var detail = Empty();
        PasteTemplate(detail, "title_character_requests.png", 216, 17);
        PasteTemplate(detail, "button_next_character.png", 1869, 502);
        PasteTemplate(detail, "title_strengthen_troops.png", 1403, 246);
        PasteTemplate(detail, "button_challenge.png", 1584, 837);
        Paste(detail, back, 40, 14);
        Paste(detail, Path.Combine(fixtures, "Base/development_number6.png"), 1536, 243);
        using var roles = JsonDocument.Parse(File.ReadAllBytes(ConfigService.ResolvePath("resources/data/strengthen_requests.json")));
        var role = roles.RootElement.EnumerateArray().Single(r => r.GetProperty("Id").GetString() == "1230000100");
        var portrait = ImageCodec.DecodePng(role.GetProperty("Portrait").GetBytesFromBase64());
        int x = role.GetProperty("PortraitX").GetInt32(), top = role.GetProperty("PortraitY").GetInt32();
        for (int row = 0; row < portrait.Height; row++)
            Buffer.BlockCopy(portrait.Bgra, row * portrait.Width * 4, detail.Bgra, ((top + row) * 1920 + x) * 4, portrait.Width * 4);
        PasteStrengthProgress(detail, completed: false);
        var challenge = Encode(detail);
        PasteStrengthProgress(detail, completed: true);
        PasteTemplate(detail, "button_report.png", 1584, 837);
        var report = Environment.GetEnvironmentVariable("GGEA_TEST_STRENGTH_REPORT_FRAME") is { Length: > 0 } path
            ? File.ReadAllBytes(path) : Encode(detail);

        var unit = Empty();
        Paste(unit, ConfigService.ResolvePath("resources/templates/upgrade/title_unit_info.png"), 217, 18);
        Paste(unit, ConfigService.ResolvePath("resources/templates/upgrade/button_lv_upgrade.png"), 1590, 315);
        Paste(unit, back, 40, 14);
        var levels = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(fixtures, "Upgrade/unit_levels.png")));
        for (int y = 0; y < 66; y++)
            Buffer.BlockCopy(levels.Bgra, (66 + y) * 180 * 4, unit.Bgra, ((306 + y) * 1920 + 1328) * 4, 180 * 4);
        var info = Encode(unit);
        var units = File.ReadAllBytes(Path.Combine(fixtures, "Upgrade/filtered_ld1080_lv1.png"));
        var levelUp = File.ReadAllBytes(Path.Combine(fixtures, "Upgrade/mumu-late-level-up.png"));
        var frames = new[] { list, challenge, units, info, UpgradeMaterialTests.FiveSilverPreview(), levelUp, info, report, reward, done };
        byte[]? upper = null;
        if (split)
        {
            // 四格特殊材料，金在首行末尾，银和铜在下一行。
            var source = ImageCodec.DecodePng(frames[4]);
            upper = UpgradeMaterialTests.MaterialPage(source, 4, false, title: true);
            frames[4] = UpgradeMaterialTests.MaterialPage(source, 4, true, confirm: true);
        }
        if (adjustmentStalled)
        {
            // 预览从 2 份补至 3 份后仍停在 2，不能再加一次、提交或报告。取消后直接返回原委托。
            var preview = UpgradeMaterialTests.TwoBronzePreview(useLocalFrame: false);
            frames = [list, challenge, units, info, preview, preview, info, challenge, list];
        }
        var adb = new FakeAdbService(list);
        // 单位资料返回后直接落在第二栏原委托。报告仅出现一帧，再截图就不能复用它。
        int reportReads = 0;
        adb.ScreenshotProvider = () =>
        {
            if (!adjustmentStalled && adb.Taps.Count == 7) Assert.Equal(1, ++reportReads);
            if (upper is not null && adb.Taps.Count == 4 && adb.Swipes.Count % 2 == 0) return upper;
            return frames[adb.Taps.Count];
        };
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log, textOcr: ocr);
        using var service = new CharacterRequestService(automation, log, ocr) { ReadRefreshPeriod = () => 1 };
        var result = await service.RunFromListAsync("test");

        if (adjustmentStalled)
        {
            Assert.Contains("核对调整后的材料份数", Assert.Single(result.FailedRoles));
            Assert.Equal(0, result.Reported);
            Assert.Equal(8, adb.Taps.Count);
            Assert.Equal((960, 345), adb.Taps[4]);
            Assert.InRange(adb.Taps[5].X, 760, 780);
            Assert.InRange(adb.Taps[5].Y, 985, 1005);
            Assert.All(adb.Taps.Skip(6), p => Assert.InRange(p.X, 0, 220));
            Assert.DoesNotContain(adb.Taps, p => p.X is >= 1030 and <= 1270 && p.Y >= 930);
            return;
        }
        Assert.Empty(result.FailedRoles);
        Assert.Equal(1, result.Reported);
        Assert.Equal(1, reportReads);
        Assert.Equal(9, adb.Taps.Count);
        if (split) Assert.Equal(3, adb.Swipes.Count);
        Assert.Equal((962, 410), adb.Taps[0]);
        Assert.Equal((428, 434), adb.Taps[2]);
        Assert.Equal(adb.Taps[4], Assert.Single(adb.Taps, p => p.X is >= 1030 and <= 1270 && p.Y >= 930));
        Assert.InRange(adb.Taps[5].Y, 930, 1030);
        Assert.InRange(adb.Taps[6].X, 0, 220);
        Assert.InRange(adb.Taps[7].X, 1600, 1640);
        Assert.InRange(adb.Taps[7].Y, 840, 875);
        Assert.Equal((960, 995), adb.Taps[8]);
    }

    [Fact]
    public async Task StrengthRestock_StillAtCapCannotSpendTwice()
    {
        var cards = CreateList(true, false, true);
        for (int y = 604; y < 678; y++) Array.Clear(cards.Bgra, (y * 1920 + 726) * 4, 166 * 4);
        var list = Encode(cards);
        var back = ConfigService.ResolvePath("resources/templates/common/back.png");
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var detail = Empty();
        PasteTemplate(detail, "title_character_requests.png", 216, 17);
        PasteTemplate(detail, "button_next_character.png", 1869, 502);
        PasteTemplate(detail, "title_strengthen_troops.png", 1403, 246);
        PasteTemplate(detail, "button_challenge.png", 1584, 837);
        Paste(detail, back, 40, 14);
        Paste(detail, Path.Combine(fixtures, "Base/ld_fa_request_portrait.png"), 446, 328);
        Paste(detail, Path.Combine(fixtures, "Base/development_number6.png"), 1536, 243);
        PasteStrengthProgress(detail, completed: false);
        using var ocr = new OnnxTextRecognizer();
        var original = new CharacterRequestCatalog(ocr).Read(detail, new(1403, 246, 133, 34), default);
        Assert.NotNull(original);
        Assert.NotNull(DevelopmentRequestIndex.ForStrength(original));
        var challenge = Encode(detail);
        var filtered = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(fixtures, "Upgrade/filtered_ld1080_lv1.png")));
        Paste(filtered, back, 40, 14);
        var units = Encode(filtered);
        var capped = Empty();
        Paste(capped, ConfigService.ResolvePath("resources/templates/upgrade/title_unit_info.png"), 217, 18);
        Paste(capped, back, 40, 14);
        var levels = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(fixtures, "Upgrade/unit_levels.png")));
        for (int y = 0; y < 66; y++)
            Buffer.BlockCopy(levels.Bgra, y * 180 * 4, capped.Bgra, ((306 + y) * 1920 + 1328) * 4, 180 * 4);
        var frames = new[] { list, challenge, units, Encode(capped), units, challenge };
        var adb = new FakeAdbService(list);
        adb.ScreenshotProvider = () => frames[adb.Taps.Count % frames.Length];
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        int calls = 0;
        using var service = new CharacterRequestService(automation, log, ocr)
        {
            RestockFromList = (_, _, _, _) =>
            {
                Assert.Equal(1, ++calls);
                return Task.FromResult(true);
            }
        };
        var result = await service.RunFromListAsync("test");
        Assert.Equal(1, calls);
        Assert.Equal(12, adb.Taps.Count);
        Assert.Contains("补开发后首台仍为满级", Assert.Single(result.FailedRoles));
        Assert.Equal(0, result.Reported);
    }

    [Fact]
    public void SpecialDelivery_SourceProgressDoesNotExcludeBanagherOrHisDevelopmentRoute()
    {
        // 2.8.1 表中此条目标进度为零。单机交付依据类型与机体 ID，数量在游戏中确认。
        var offer = Assert.IsType<DeliveryOffer>(DevelopmentRequestIndex.FindSpecialDelivery("1125000101", 1));
        Assert.Equal("1125002100", offer.UnitId);
        Assert.NotEmpty(DevelopmentRequestIndex.DeliveryTargets(offer, new()));
        var flit = new DeliveryOffer("1400004200", "暴徒", 1) { RoleId = "1400000101", Number = 1 };
        Assert.NotEmpty(DevelopmentRequestIndex.DeliveryTargets(flit, new()));
    }

    [Fact]
    public void SpecialDelivery_ResolvesConfiguredOffer()
    {
        var special = Assert.IsType<DeliveryOffer>(DevelopmentRequestIndex.FindSpecialDelivery("1330000502", 1));
        Assert.Equal(("2133000050201", "1330003300", 1), (special.SpecialOfferId, special.UnitId, special.MinimumLevel));
        Assert.Null(DevelopmentRequestIndex.ForDelivery(special with { Number = 2 }, new()));
        Assert.Null(DevelopmentRequestIndex.FindSpecialDelivery("2850000600", 1));
    }

    [Theory]
    [InlineData(null, 0, 0)]
    [InlineData("button_accept.png", 1440, 800)]
    [InlineData("button_deliver.png", 1540, 801)]
    [InlineData("button_obtain.png", 1554, 839)]
    [InlineData(null, 0, 0, true)]
    public async Task SpecialFive_AlertsOncePerSlotAndOnlyReturns(string? action, int x, int y, bool missedEntry = false)
    {
        var list = Encode(CreateList(true, false, true));
        var frame = Empty();
        PasteTemplate(frame, "title_character_requests.png", 216, 17);
        PasteTemplate(frame, "button_next_character.png", 1869, 502);
        PasteTemplate(frame, "label_special_request.png", 1423, 172);
        PasteTemplate(frame, "title_special_request.png", 1472, 247);
        if (action is not null) PasteTemplate(frame, action, x, y);
        Paste(frame, ConfigService.ResolvePath("resources/templates/common/back.png"), 40, 14);
        PasteManualFive(frame);
        var detail = Encode(frame);
        var adb = new FakeAdbService(list);
        adb.ScreenshotProvider = () => Math.Max(0, adb.Taps.Count - (missedEntry ? 1 : 0)) % 2 == 0 ? list : detail;
        var log = new TestLog();
        var reminders = new List<string>();
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        using var service = new CharacterRequestService(automation, log, ocr) { NotifyManualRequest = reminders.Add };
        var result = await service.RunFromListAsync("test", default);
        Assert.Equal(0, result.Accepted);
        Assert.Equal(0, result.Reported);
        Assert.Empty(result.FailedRoles);
        Assert.Equal(2, reminders.Count);
        Assert.Contains("第 1 栏", reminders[0]);
        Assert.Contains("第 2 栏", reminders[1]);
        Assert.All(reminders, text => Assert.Contains("手动处理", text));
        var expected = new List<(int, int)> { (427, 410), (122, 51), (962, 410), (122, 51) };
        if (missedEntry) expected.Insert(0, (427, 410));
        Assert.Equal(expected, adb.Taps);
    }

    private static void PasteManualFive(ScreenImage frame)
    {
        using var mat = OpenCvSharp.Mat.FromPixelData(frame.Height, frame.Width, OpenCvSharp.MatType.CV_8UC4, frame.Bgra);
        using var digit = mat[new OpenCvSharp.Rect(1605, 245, 27, 38)];
        digit.SetTo(OpenCvSharp.Scalar.White);
        OpenCvSharp.Cv2.PutText(digit, "5", new(2, 30), OpenCvSharp.HersheyFonts.HersheySimplex,
            1.0, OpenCvSharp.Scalar.Black, 2, OpenCvSharp.LineTypes.AntiAlias);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false, true)]
    public async Task UnknownTitle_ReturnsToListAndChecksNextSlot(bool eventRequest, bool canAccept, bool noAction = false)
    {
        var list = Encode(CreateList(true, false, true));
        var frame = Empty();
        PasteTemplate(frame, "title_character_requests.png", 216, 17);
        PasteTemplate(frame, "button_next_character.png", 1869, 502);
        if (eventRequest)
        {
            PasteTemplate(frame, "label_special_request.png", 1423, 172);
            PasteTemplate(frame, "title_special_request.png", 1472, 247);
            PasteTemplate(frame, "button_accept.png", 1440, 800);
        }
        else if (canAccept) PasteTemplate(frame, "button_accept.png", 1442, 798);
        else if (!noAction) PasteTemplate(frame, "button_obtain.png", 1554, 839);
        Paste(frame, ConfigService.ResolvePath("resources/templates/common/back.png"), 40, 14);
        var detail = Encode(frame);
        var adb = new FakeAdbService(list);
        adb.ScreenshotProvider = () => adb.Taps.Count % 2 == 0 ? list : detail;
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        using var service = new CharacterRequestService(automation, log, ocr);
        var result = await service.RunFromListAsync("test", default);
        Assert.Equal(0, result.Reported);
        Assert.Equal(0, result.Accepted);
        Assert.Equal(eventRequest ? 0 : 2, result.FailedRoles.Count);
        Assert.Equal(new[] { (427, 410), (122, 51), (962, 410), (122, 51) }, adb.Taps);
    }

    [Fact]
    public async Task MissingDeliveryPortraitTimesOutWithoutStartingDelivery()
    {
        var cards = CreateList(true, false, true);
        for (int y = 604; y < 678; y++) Array.Clear(cards.Bgra, (y * 1920 + 726) * 4, 166 * 4);
        var list = Encode(cards);
        var frame = Empty();
        PasteTemplate(frame, "title_character_requests.png", 216, 17);
        PasteTemplate(frame, "button_next_character.png", 1869, 502);
        PasteTemplate(frame, "title_deliver_unit.png", 1403, 246);
        PasteTemplate(frame, "button_deliver.png", 1584, 837);
        Paste(frame, ConfigService.ResolvePath("resources/templates/common/back.png"), 40, 14);
        var pending = Encode(frame);
        var adb = new FakeAdbService(list);
        adb.ScreenshotProvider = () => adb.Taps.Count == 1 ? pending : list;
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        using var service = new CharacterRequestService(automation, log, ocr);
        var started = Environment.TickCount64;
        var result = await service.RunFromListAsync("test", default);
        Assert.True(Environment.TickCount64 - started >= 29_000);
        Assert.Contains("立绘", Assert.Single(result.FailedRoles));
        Assert.Equal(new[] { (427, 410), (122, 51) }, adb.Taps);
    }

    [Fact]
    [Trait("Category", "Smoke")]
    public Task FailedRoadmapRecoversBothRemainingSlots() =>
        Delivery_ReopensOriginalRoleAndOnlyRetriesInventoryOnce(made: false, eligible: false, obtain: true,
            unitNotRecognized: true, failedOnDetail: true, failedOnRoadmap: true);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true, true)]
    [InlineData(true, true, true, false, true)]
    [InlineData(true, true, false, false, true)]
    [InlineData(true, true, true, false, true, true)]
    [InlineData(false, false, false, false, false, false, true)]
    [InlineData(true, true, false, false, false, false, false, true)]
    [InlineData(false, false, true, true, false, false, false, false, true)]
    [InlineData(true, true, false, false, false, false, false, false, false, true)]
    [InlineData(true, true, false, false, true, false, false, false, false, true)]
    public async Task Delivery_ReopensOriginalRoleAndOnlyRetriesInventoryOnce(bool made, bool eligible, bool obtain = false, bool unitNotRecognized = false, bool special = false, bool needsAccept = false, bool unreadableCard = false, bool inventoryMethods = false, bool failedOnDetail = false, bool latePortrait = false, bool failedOnRoadmap = false)
    {
        void Fix(ScreenImage f, string name, int x, int y) =>
            Paste(f, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/delivery_" + name + ".png"), x, y);
        var cards = CreateList(!failedOnRoadmap, failedOnRoadmap, true);
        void Complete(int slot)
        {
            for (int y = 604; y < 678; y++) Array.Clear(cards.Bgra, (y * 1920 + 191 + 535 * slot) * 4, 166 * 4);
        }
        if (!unitNotRecognized && !unreadableCard) Complete(1);
        var list = Encode(cards);
        Complete(0);
        var finished = Encode(cards);

        var frame = Empty();
        PasteTemplate(frame, "title_character_requests.png", 216, 17);
        PasteTemplate(frame, "button_next_character.png", 1869, 502);
        PasteTemplate(frame, "button_deliver.png", 1584, 837);
        Paste(frame, ConfigService.ResolvePath("resources/templates/common/back.png"), 40, 14);
        if (special)
        {
            Fix(frame, "rey_special_title", 1310, 167);
            Fix(frame, "rey_special_portrait", 485, 296);
        }
        else
        {
            PasteTemplate(frame, "title_deliver_unit.png", 1403, 246);
            Fix(frame, "number1", 1538, 243);
            Fix(frame, "scirocco_portrait", 544, 467);
        }
        var detail = Encode(frame);
        var loading = ImageCodec.DecodePng(detail);
        for (int y = 180; y < 795; y++) Array.Clear(loading.Bgra, y * 1920 * 4, 1120 * 4);
        var pending = Encode(loading);
        for (int y = 800; y < 910; y++) Array.Clear(frame.Bgra, (y * 1920 + 1540) * 4, 170 * 4);
        PasteTemplate(frame, "button_obtain.png", 1554, 839);
        var unavailable = Encode(frame);
        byte[]? accept = null;
        if (needsAccept)
        {
            for (int y = 800; y < 910; y++) Array.Clear(frame.Bgra, (y * 1920 + 1540) * 4, 170 * 4);
            PasteTemplate(frame, "button_accept.png", 1440, 800);
            accept = Encode(frame);
        }
        frame = Empty();
        PasteTemplate(frame, "title_confirm_delivery.png", 874, 71);
        PasteTemplate(frame, "button_cancel_delivery.png", 729, 967);
        Fix(frame, "target", 503, 286);
        Fix(frame, "empty_count", 1337, 799);
        Fix(frame, "amount_one", 1000, 343);
        if (inventoryMethods) PasteTemplate(frame, "button_obtain_methods.png", 1158, 343);
        var empty = Encode(frame);
        Fix(frame, "bottom_row", 490, 600);
        var available = Encode(frame);
        Fix(frame, "selected_count", 1337, 799);
        PasteTemplate(frame, "button_submit_delivery.png", 1103, 967);
        var selected = Encode(frame);
        frame = Empty();
        PasteTemplate(frame, "title_delivery_complete.png", 817, 337);
        var complete = Encode(frame);
        frame = Empty();
        PasteTemplate(frame, "title_claim_result.png", 868, 60);
        var ok = ConfigService.ResolvePath("resources/templates/dialog/button_ok.png");
        var image = ImageCodec.DecodePng(File.ReadAllBytes(ok));
        Paste(frame, ok, 960 - image.Width / 2, 995 - image.Height / 2);

        var steps = obtain
            ? new List<byte[]> { list, unavailable, made && eligible ? detail : unavailable }
            : new List<byte[]> { list, detail, empty, detail, list, detail };
        if (inventoryMethods) steps = [list, detail, empty, empty, detail];
        if (unreadableCard)
        {
            var bad = ImageCodec.DecodePng(available);
            for (var y = 600; y < 779; y++)
            {
                Array.Clear(bad.Bgra, (y * 1920 + 680) * 4, 750 * 4);
                if (y >= 710) Array.Clear(bad.Bgra, (y * 1920 + 541) * 4, 78 * 4);
            }
            steps = [list, detail, Encode(bad), detail];
        }
        if (accept is not null) steps.Insert(1, accept);
        if (made && (!obtain || eligible))
        {
            steps.Add(eligible ? available : empty);
            if (eligible) steps.AddRange([selected, complete, Encode(frame)]);
            else steps.Add(detail);
        }
        if (unitNotRecognized || unreadableCard)
        {
            var next = Empty();
            PasteTemplate(next, "title_character_requests.png", 216, 17);
            PasteTemplate(next, "button_next_character.png", 1869, 502);
            PasteTemplate(next, "label_special_request.png", 1423, 172);
            PasteTemplate(next, "title_special_request.png", 1472, 247);
            Paste(next, ConfigService.ResolvePath("resources/templates/common/back.png"), 40, 14);
            steps.AddRange([list, Encode(next)]);
            if (failedOnRoadmap) steps.AddRange([list, Encode(next)]);
        }
        var adb = new FakeAdbService(list);
        bool stranded = false;
        var unknown = Encode(Empty());
        long? opened = null;
        adb.ScreenshotProvider = () =>
        {
            if (stranded) return unknown;
            if (latePortrait && adb.Taps.Count == 1)
            {
                opened ??= Environment.TickCount64;
                if (Environment.TickCount64 - opened < 3000) return pending;
            }
            return adb.Taps.Count < steps.Count ? steps[adb.Taps.Count] : eligible ? finished : list;
        };
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        int calls = 0;
        using var service = new CharacterRequestService(auto, log, ocr)
        {
            ReopenRequestList = failedOnRoadmap ? async (device, token) =>
            {
                Assert.True(stranded);
                stranded = false;
                await auto.TapAsync(device, 1378, 241, token);
                return true;
            } : null,
            RestockFromMethods = (_, offer, isCurrent, _) =>
            {
                Assert.True(obtain || inventoryMethods);
                if (inventoryMethods) Assert.Equal((1285, 379), adb.Taps.Last());
                Assert.Equal(special ? "1330003300" : "1080001600", offer.UnitId);
                Assert.Equal(special ? "2133000050201" : null, offer.SpecialOfferId);
                Assert.True(isCurrent());
                Assert.True(isCurrent());
                calls++;
                stranded = failedOnRoadmap;
                if (failedOnDetail) throw new InvalidOperationException("测试：开发步骤未确认");
                return Task.FromResult(unitNotRecognized ? ObtainResult.UnitNotRecognized :
                    made ? ObtainResult.Produced : ObtainResult.Unavailable);
            },
            RestockFromList = (_, target, isCurrent, _) =>
            {
                Assert.False(obtain);
                Assert.True(isCurrent());
                Assert.True(isCurrent());
                calls++;
                Assert.Equal(special ? ("1330003300", "3300", 1, 8500) : ("1080001600", "810", 2, 2000), (target.UnitId, target.Route.SeriesId, target.Route.Tab, target.Route.Capital));
                return Task.FromResult(made);
            }
        };
        var result = await service.RunFromListAsync("test", default);
        if (obtain)
            Assert.InRange(adb.Taps[needsAccept ? 2 : 1].X, 1554, 1691);
        Assert.Equal(needsAccept ? 1 : 0, result.Accepted);
        if (unitNotRecognized)
        {
            Assert.Contains(failedOnDetail ? "测试：开发步骤未确认" : "未识别到目标机体", Assert.Single(result.FailedRoles));
            Assert.Contains((962, 410), adb.Taps);
            Assert.Equal((failedOnRoadmap ? 1497 : 962, 410), adb.Taps[^2]);
        }
        if (unreadableCard) Assert.Contains("卡位", Assert.Single(result.FailedRoles));
        Assert.Equal(unreadableCard ? 0 : 1, calls);
        Assert.Equal(eligible ? 1 : 0, result.Reported);
        Assert.Equal(eligible ? 0 : 1, result.FailedRoles.Count);
        Assert.Equal(steps.Count, adb.Taps.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delivery_RecoversLowConfidenceLv10WithoutBypassingProtection(bool smallerText)
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_DELIVERY_INVENTORY");
        var frame = Empty();
        if (!smallerText && !string.IsNullOrWhiteSpace(path))
        {
            var png = File.ReadAllBytes(path);
            frame = ImageCodec.DecodePng(GameResolution.ReadPng(png).Normalize(png));
        }
        else
        {
            // 雷电 720p 字行正常还原为 84×42。模拟字号略小时，旧左裁读数最低仅 79.3%。
            var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures/Base");
            PasteTemplate(frame, "title_confirm_delivery.png", 874, 71);
            PasteTemplate(frame, "button_cancel_delivery.png", 729, 967);
            Paste(frame, Path.Combine(fixtures, "delivery_empty_count.png"), 1337, 799);
            Paste(frame, Path.Combine(fixtures, "delivery_zolo.png"), 490, 501);
            using var strip = OpenCvSharp.Cv2.ImRead(Path.Combine(fixtures, "delivery_lv10_720p.png"));
            using var scaled = strip.Resize(smallerText ? new OpenCvSharp.Size(82, 41) : new OpenCvSharp.Size(84, 42));
            using var screen = OpenCvSharp.Mat.FromPixelData(1080, 1920, OpenCvSharp.MatType.CV_8UC4, frame.Bgra);
            using var row = screen[new OpenCvSharp.Rect(537, 621, scaled.Width, scaled.Height)];
            OpenCvSharp.Cv2.CvtColor(scaled, row, OpenCvSharp.ColorConversionCodes.BGR2BGRA);
        }
        using var ocr = new OnnxTextRecognizer();
        var page = new DeliveryPage(ocr, new(), 1);
        var view = Assert.IsType<DeliveryPage.View>(page.Read(frame, default));
        var card = Assert.IsType<DeliveryPage.Card>(view.Candidate);
        Assert.Equal((580, 509, 10, (int?)0), (card.X, card.Top, card.Level, card.LimitBreaks));
        Assert.Null(view.Issue);
        Assert.Null(view.IssueFrame);
        var denied = Assert.IsType<DeliveryPage.View>(new DeliveryPage(ocr, new(), 11).Read(frame, default));
        Assert.Null(denied.Candidate);
        Assert.False(denied.UncertainCards);

        var adb = new FakeAdbService(Encode(frame));
        Paste(frame, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/delivery_selected_count.png"), 1337, 799);
        PasteTemplate(frame, "button_submit_delivery.png", 1103, 967);
        adb.EnqueueScreenshots(Encode(frame));
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        var service = new UnitDeliveryService(automation, ocr, new(), 1);
        Assert.True(await service.SubmitAsync("test", () => throw new InvalidOperationException(), default));
        Assert.Equal(2, adb.Taps.Count);
        Assert.Equal((580, 587), adb.Taps[0]);
        Assert.InRange(adb.Taps[1].X, 1103, 1199);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    [InlineData(false, true, true)]
    public async Task Delivery_ShortFilteredListChecksOnlyNumericCountAfterChoosingCard(bool preselected, bool zolo = false, bool lostSelection = false)
    {
        var frame = Empty();
        void Fix(string name, int x, int y) => Paste(frame,
            Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/delivery_" + name + ".png"), x, y);
        PasteTemplate(frame, "title_confirm_delivery.png", 874, 71);
        PasteTemplate(frame, "button_cancel_delivery.png", 729, 967);
        Fix("empty_count", 1337, 799);
        Fix("amount_one", 1000, 343);
        Fix(zolo ? "zolo" : "short_row", 490, 501);
        using var ocr = new OnnxTextRecognizer();
        var page = new DeliveryPage(ocr, new(), 35);
        var card = Assert.IsType<DeliveryPage.Card>(page.Read(frame, default)?.Candidate);
        Assert.Equal((580, zolo ? 50 : 35, (int?)0), (card.X, card.Level, card.LimitBreaks));
        var available = Encode(frame);
        Fix("selected_count", 1337, 799);
        PasteTemplate(frame, "button_submit_delivery.png", 1103, 967);
        var selected = Encode(frame);
        var adb = new FakeAdbService(available);
        var reopened = false;
        Task ReopenInventory()
        {
            Assert.True(preselected || lostSelection);
            Assert.False(reopened);
            Assert.InRange(adb.Taps[^1].X, 729, 820);
            reopened = true;
            return Task.CompletedTask;
        }
        adb.ScreenshotProvider = () => preselected && !reopened ||
            (!lostSelection || reopened) && adb.Taps.LastOrDefault() is { X: 580, Y: >= 530 and <= 635 } ? selected : available;
        using var auto = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        Assert.True(await new UnitDeliveryService(auto, ocr, new(), 35).SubmitAsync("test", ReopenInventory, default));
        Assert.Equal(preselected || lostSelection, reopened);
        Assert.Equal(lostSelection ? 4 : preselected ? 3 : 2, adb.Taps.Count);
        Assert.Single(adb.Taps, tap => tap.X is >= 1103 and <= 1199);
        Assert.InRange(adb.Taps[^1].X, 1103, 1199);
        Assert.Empty(adb.Swipes);

        if (zolo) return; // 单卡实机样本没有第二张锁定卡。

        // 仅剩带锁卡时，即使关闭等级和突破保护，也不能选中该卡。
        frame = ImageCodec.DecodePng(available);
        for (var y = 501; y < 687; y++)
            Array.Clear(frame.Bgra, (y * 1920 + 490) * 4, 380 * 4);
        var locked = new DeliveryPage(ocr, new(false, false), 1).Read(frame, default);
        Assert.NotNull(locked);
        Assert.Null(locked.Candidate);
        Assert.False(locked.UncertainCards);

        // 可见卡的等级读不清时，取消库存后单独报告未知，避免按空库存补开发。
        frame = ImageCodec.DecodePng(available);
        for (var y = 620; y < 655; y++)
            for (var x = 580; x <= 770; x += 190)
                Array.Clear(frame.Bgra, (y * 1920 + x - 39) * 4, 78 * 4);
        var unknown = Assert.IsType<DeliveryPage.View>(page.Read(frame, default));
        Assert.Null(unknown.Candidate);
        Assert.Null(unknown.Methods);
        Assert.Same(frame, unknown.IssueFrame);
        var unreadable = new FakeAdbService(Encode(frame));
        using var guarded = new AutomationService(unreadable, new TemplateMatcher(), new TestLog());
        await Assert.ThrowsAsync<DeliveryCardUnreadableException>(() =>
            new UnitDeliveryService(guarded, ocr, new(), 35).SubmitAsync("test", ReopenInventory, default));
        Assert.InRange(Assert.Single(unreadable.Taps).X, 721, 829);
    }

    [Fact]
    public void StrengthBaselineUsesOfferSeriesEvenWithoutDeliveryRoute()
    {
        var offer = new StrengthOffer("1121900010101", "新机动战记高达W 无尽的华尔兹", 1);
        var request = new StrengthRequest("1219000101", "希罗·尤尔 (EW版)", offer, 0);
        var target = Assert.IsType<DevelopmentTarget>(DevelopmentRequestIndex.ForStrength(request));
        Assert.Equal(("1211000300", "2190", "121901", 1, 4000),
            (target.UnitId, target.Route.SeriesId, target.Route.DiagramId, target.Route.Tab, target.Route.Capital));
        Assert.Null(target.Route.Level);
        Assert.Null(DevelopmentRequestIndex.ForStrength(request with { RoleId = "1210000100" }));
    }

    [Fact]
    public void Delivery_ValidatesCostAndLevel()
    {
        var v = new DeliveryOffer("1175000100", "V高达", 1) { RoleId = "1175000100", Number = 5 };
        var route = Assert.IsType<DevelopmentTarget>(DevelopmentRequestIndex.ForDelivery(v, new())).Route;
        Assert.Equal(("1750", 55, 27000), (route.SeriesId, route.Level, route.Capital));
        Assert.Null(DevelopmentRequestIndex.ForDelivery(v with { MinimumLevel = 56 }, new()));
        Assert.Null(DevelopmentRequestIndex.ForDelivery(v with { UnitId = "0" }, new()));
    }
}
