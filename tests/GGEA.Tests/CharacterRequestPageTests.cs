using GGEA.App.Config;
using GGEA.App.Automation;
using GGEA.App.Tasks;
using GGEA.App.UI;
using GGEA.App.Vision;
using OpenCvSharp;
using System.IO;

namespace GGEA.Tests;

public partial class CharacterRequestPageTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task UnitInfoReplay_RecoveryLeavesUnitOnceAndConfirmsRequests(int width)
    {
        var unit = UnitInfoTitleTests.Frame(width);
        var covered = ImageCodec.DecodePng(unit);
        Paste(covered, ConfigService.ResolvePath("resources/templates/upgrade/title_lv_materials.png"), 884, 64);
        var fading = ImageCodec.DecodePng(unit);
        Paste(fading, ConfigService.ResolvePath("resources/templates/upgrade/button_apply_lv.png"), 1080, 960);
        Paste(fading, ConfigService.ResolvePath("resources/templates/dialog/cancel.png"), 589, 936);
        var upgrade = Empty();
        Paste(upgrade, ConfigService.ResolvePath(UpgradeListService.TitleTemplate), 217, 18);
        var arrow = Empty();
        Paste(arrow, ConfigService.ResolvePath("resources/templates/common/back.png"), 40, 14);
        // 弹窗未消失时禁止点透，返回后的旧帧不重发。强化列表标题和返回按钮各自只出现一次。
        var frames = new Queue<byte[]>([Encode(covered), Encode(fading), unit, unit, Encode(upgrade), Encode(arrow),
            Encode(CreateList(false, true, true))]);
        var adb = new FakeAdbService(unit) { ScreenshotProvider = frames.Dequeue };
        var clicks = new List<int>();
        adb.TapFailure = (_, _) => { clicks.Add(adb.ScreenshotCount); return null; };
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log, textOcr: ocr);
        using var service = new CharacterRequestService(automation, log, ocr);
        Assert.True(await service.RecoverSlotListAsync("test", default, allowMaterialCancel: true));
        Assert.Empty(frames);
        Assert.Equal(new[] { 3, 6 }, clicks);
        Assert.All(adb.Taps, tap =>
        {
            Assert.InRange(tap.X, 115, 132);
            Assert.InRange(tap.Y, 40, 60);
        });
        Assert.Empty(adb.Swipes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoverStrengthSlotReturnsThroughEachPageOnce(bool allowMaterialCancel)
    {
        var unit = Empty();
        Paste(unit, ConfigService.ResolvePath("resources/templates/upgrade/title_unit_info.png"), 217, 18);
        var unitWithoutBack = Encode(unit);
        var back = ConfigService.ResolvePath("resources/templates/common/back.png");
        Paste(unit, back, 40, 14);
        var unitReady = Encode(unit);
        // 本地可传入诊断 ZIP 回放真实背景；提交的用例使用可重建的页面。
        if (Environment.GetEnvironmentVariable("GGEA_UNIT_RECOVERY_ZIP") is { Length: > 0 } path)
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(path);
            using var frame = zip.GetEntry("frame.png")!.Open();
            using var bytes = new MemoryStream();
            frame.CopyTo(bytes);
            unitReady = bytes.ToArray();
            unitWithoutBack = unitReady; // 真实回放从诊断包的原帧直接进入恢复。
        }

        var upgradeList = Empty();
        Paste(upgradeList, ConfigService.ResolvePath(UpgradeListService.TitleTemplate), 217, 18);
        var listWithoutBack = Encode(upgradeList);
        upgradeList = Empty(); // 标题已确认，箭头在后续一帧单独出现。
        Paste(upgradeList, back, 40, 14);
        var detail = Empty();
        PasteTemplate(detail, "title_character_requests.png", 216, 17);
        PasteTemplate(detail, "button_next_character.png", 1869, 502);
        PasteTemplate(detail, "title_strengthen_troops.png", 1403, 246);
        PasteTemplate(detail, "button_challenge.png", 1584, 837);
        Paste(detail, back, 40, 14);
        var detailReady = Encode(detail);
        var preview = UpgradeMaterialTests.TwoBronzePreview();
        var withoutCancel = ImageCodec.DecodePng(preview);
        TestImageFactory.PasteBlock(withoutCancel.Bgra, 1920, 400, 150, 560, 920, 20);
        var cancelOnly = Empty();
        Paste(cancelOnly, ConfigService.ResolvePath("resources/templates/dialog/cancel.png"), 589, 936);
        var frames = new Queue<byte[]>([Encode(cancelOnly), Encode(withoutCancel), preview, preview,
            unitWithoutBack, unitReady, unitReady, listWithoutBack,
            Encode(upgradeList), detailReady, detailReady, Encode(CreateList(false, true, true))]);
        var adb = new FakeAdbService(unitReady) { ScreenshotProvider = frames.Dequeue };
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log, textOcr: ocr);
        using var service = new CharacterRequestService(automation, log, ocr);
        if (Environment.GetEnvironmentVariable("GGEA_UNIT_RECOVERY_ZIP") is { Length: > 0 })
        {
            var original = ImageCodec.DecodePng(unitReady);
            var upgrade = new UnitUpgradeService(automation, ocr);
            var current = UpgradeNumbers.ReadLevel(ocr, original, new(1330, 309, 100, 59), default);
            var maximum = UpgradeNumbers.ReadLevel(ocr, original, new(1448, 320, 60, 50), default);
            output.WriteLine($"原帧当前等级 {current.Ocr?.Diagnostic}；上限 {maximum.Ocr?.Diagnostic}");
            var level = Assert.IsType<UnitUpgradeService.UnitLevel>(upgrade.ReadUnit(original, default));
            Assert.Equal((13, 70), (level.Current, level.Maximum));
            Assert.True(upgrade.OnUnit(original, default));
            Assert.NotNull(upgrade.MatchBack(original, default));
        }
        Assert.True(await service.RecoverSlotListAsync("test", default, allowMaterialCancel));
        Assert.Empty(frames);
        Assert.Equal(allowMaterialCancel ? 4 : 3, adb.Taps.Count);
        if (allowMaterialCancel)
        {
            Assert.InRange(adb.Taps[0].X, 760, 780);
            Assert.InRange(adb.Taps[0].Y, 985, 1005);
        }
        Assert.All(adb.Taps.TakeLast(3), tap => { Assert.InRange(tap.X, 1, 219); Assert.InRange(tap.Y, 1, 129); });
    }

    // 第三栏锁块来自 MuMu 的原始列表截图，独立于生产代码放大的历史 BOSS 模板。
    [Theory]
    [InlineData(true, false, true, 2)]
    [InlineData(false, true, true, 3)]
    [InlineData(false, false, true, 3)]
    [InlineData(true, true, true, null)]
    [InlineData(true, false, false, null)]
    public void SlotCount_RequiresPageAndUnambiguousCards(bool locked, bool thirdRank, bool hasTitle, int? expected)
    {
        var screen = CreateList(locked, thirdRank, hasTitle);
        using var page = new CharacterRequestPage(null);
        Assert.Equal(expected, page.ReadSlotCount(screen, default));
    }

    [Fact]
    public void RankOcr_RequiresAllFourLettersAndFollowsTheirPositionWithinTheCard()
    {
        var frame = CreateList(false, true, true);
        for (int y = 625; y < 650; y++)
            Array.Clear(frame.Bgra, (y * frame.Width + 254 + 535) * 4, 68 * 4);
        Paste(frame, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/rank_ld720.png"), 348 + 535, 639);
        using var page = new CharacterRequestPage(null);
        Assert.Equal(new CharacterRequestPage.ListState(3, 7), page.ReadList(frame, default));
        // 擦掉第二栏最后的 K，另外两栏的完整 RANK 不能替它确认状态。
        for (int y = 639; y < 664; y++)
            Array.Clear(frame.Bgra, (y * frame.Width + 348 + 535 + 52) * 4, 16 * 4);
        Assert.Equal(new CharacterRequestPage.ListState(3, 5), page.ReadList(frame, default));
        // 填回同一行的 R 形成 RANR，四个形状齐全仍须通过完整单词核对。
        for (int y = 639; y < 664; y++)
        {
            var start = (y * frame.Width + 348 + 535) * 4;
            Buffer.BlockCopy(frame.Bgra, start, frame.Bgra, start + 53 * 4, 13 * 4);
        }
        Assert.Equal(new CharacterRequestPage.ListState(3, 5), page.ReadList(frame, default));
    }

    // 初次锁定后即使后续回放显示第三张角色卡，也不扩大已确定的本轮上限。
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 3)]
    public async Task AcceptFromListAsync_OnlyTapsRolesWithinInitialLimit(bool locked, int expected)
    {
        var list = Encode(CreateList(locked, !locked, true));
        var three = Encode(CreateList(false, true, true));
        var detail = Empty();
        PasteTemplate(detail, "title_character_requests.png", 216, 17);
        PasteTemplate(detail, "button_next_character.png", 1869, 502);
        PasteTemplate(detail, "title_strengthen_troops.png", 1403, 246);
        PasteTemplate(detail, "button_accept.png", 1442, 798);
        Paste(detail, ConfigService.ResolvePath("resources/templates/common/back.png"), 40, 14);
        var detailPng = Encode(detail);
        var adb = new FakeAdbService(list);
        adb.ScreenshotProvider = () => adb.Taps.Count == 0 ? list :
            adb.Taps.Count % 2 == 1 ? detailPng : three;
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        using var service = new CharacterRequestService(automation, log);
        Assert.Equal(expected, await service.AcceptFromListAsync("serial"));
        var taps = Enumerable.Range(0, expected)
            .SelectMany(i => new[] { (427 + i * 535, 410), (1623, 857) });
        Assert.Equal(taps, adb.Taps);
    }

    [Fact]
    public async Task AcceptFromListAsync_AdvancesWithoutDialogueMarkersAndStopsOnChallenge()
    {
        var list = Encode(CreateList(true, false, true));
        var detail = Empty();
        PasteTemplate(detail, "title_character_requests.png", 216, 17);
        PasteTemplate(detail, "button_next_character.png", 1869, 502);
        Paste(detail, ConfigService.ResolvePath("resources/templates/common/back.png"), 40, 14);
        PasteTemplate(detail, "title_strengthen_troops.png", 1403, 246);
        PasteTemplate(detail, "button_accept.png", 1442, 798);
        var accept = Encode(detail);
        PasteTemplate(detail, "button_challenge.png", 1584, 837);
        var challenge = Encode(detail);
        var transition = Encode(Empty());
        var adb = new FakeAdbService(list);
        adb.ScreenshotProvider = () => adb.Taps.Count switch
        {
            1 => accept,
            2 or 3 => transition,
            4 or 6 => challenge,
            _ => list
        };
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        using var service = new CharacterRequestService(automation, log);
        Assert.Equal(1, await service.AcceptFromListAsync("serial"));
        var back = ImageCodec.DecodePng(File.ReadAllBytes(ConfigService.ResolvePath("resources/templates/common/back.png")));
        var backPoint = (40 + back.Width / 2, 14 + back.Height / 2);
        Assert.Equal(new[] { (427, 410), (1623, 857), (960, 675), (960, 675), backPoint,
            (962, 410), backPoint }, adb.Taps);
    }

    [Fact]
    public async Task RunFromList_DismissesUnlockOnceAfterBothTitleAndOkAppear()
    {
        var dialog = Empty();
        var okPath = ConfigService.ResolvePath("resources/templates/dialog/button_ok.png");
        Paste(dialog, okPath, 777, 933);
        var onlyOk = Encode(dialog);
        dialog = Empty();
        PasteTemplate(dialog, "title_character_unlock.png", 870, 69);
        var onlyTitle = Encode(dialog);
        Paste(dialog, okPath, 777, 933);
        var unlock = Encode(dialog);
        var finished = CreateList(true, false, true);
        for (var slot = 0; slot < 2; slot++)
        {
            for (var y = 604; y < 678; y++)
                Array.Clear(finished.Bgra, (y * 1920 + 191 + slot * 535) * 4, 166 * 4);
        }
        var list = Encode(finished);
        var adb = new FakeAdbService(list);
        var read = 0;
        var afterTap = 0;
        adb.ScreenshotProvider = () =>
        {
            if (adb.Taps.Count > 0) return ++afterTap <= 3 ? unlock : list;
            return ++read switch { <= 2 => onlyOk, <= 4 => onlyTitle, 5 => unlock, _ => onlyTitle };
        };
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        using var service = new CharacterRequestService(automation, log);
        var result = await service.RunFromListAsync("serial");
        Assert.Equal(5, read);
        Assert.Equal(new[] { (960, 995) }, adb.Taps);
        Assert.Equal(0, result.Accepted);
        Assert.Equal(0, result.Reported);
    }

    [Fact]
    public void EmptyListAndDetailWithSameTitleRemainDistinct()
    {
        var frame = Empty();
        PasteTemplate(frame, "title_character_requests.png", 216, 17);
        using var page = new CharacterRequestPage(null);
        Assert.Null(page.ReadList(frame, default));
        Paste(frame, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/list_card_edges.png"), 183, 677);
        Assert.Equal(new CharacterRequestPage.ListState(3, 0), page.ReadList(frame, default));
    }

    [Fact]
    public void MissingRank_SkipsOnlyThatSlot()
    {
        var frame = CreateList(true, false, true);
        for (var y = 604; y < 678; y++)
            Array.Clear(frame.Bgra, (y * 1920 + 191) * 4, 166 * 4);
        using var page = new CharacterRequestPage(null);
        Assert.Equal(new CharacterRequestPage.ListState(2, 2), page.ReadList(frame, default));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Funding_CompletesWithoutPortrait(bool alreadyAccepted, bool weekly, bool weeklyFirst)
    {
        // 新委托保留游戏的金额显示，已承接委托留空金额和币种，两者都按按钮亮态交付。
        var before = CreateList(true, false, true);
        void CompleteSlot(int slot)
        {
            int dx = 535 * slot;
            for (int y = 604; y < 678; y++) Array.Clear(before.Bgra, (y * 1920 + 191 + dx) * 4, 166 * 4);
        }
        CompleteSlot(1);
        var list = Encode(before);
        CompleteSlot(0);
        var finished = Encode(before);

        var detail = Empty();
        PasteTemplate(detail, "title_character_requests.png", 216, 17);
        PasteTemplate(detail, "button_next_character.png", 1869, 502);
        PasteTemplate(detail, "title_funding.png", 1403, 246);
        Paste(detail, ConfigService.ResolvePath("resources/templates/common/back.png"), 40, 14);
        PasteTemplate(detail, "button_accept.png", 1442, 798);
        var accept = Encode(detail);
        PasteTemplate(detail, "button_deliver.png", 1584, 837);
        if (!alreadyAccepted) Paste(detail, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/funding_progress.png"), 1680, 404);
        var deliver = Encode(detail);

        var dialog = Empty();
        PasteTemplate(dialog, "button_submit_delivery.png", 1103, 822);
        var funding = new FundingRequest();
        Assert.Null(funding.ReadConfirmation(dialog, default));
        PasteTemplate(dialog, "title_confirm_delivery.png", 874, 216);
        if (!alreadyAccepted) Paste(dialog, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/funding_cost.png"), 503, 541);
        var confirm = Encode(dialog);

        // 保留交付文字和亮度，只将按钮去色，模拟禁用态。
        var button = Assert.IsType<FundingRequest.Confirmation>(funding.ReadConfirmation(dialog, default)).Button;
        for (var y = button.Y; y < button.Y + button.Height; y++)
        for (var x = button.X; x < button.X + button.Width; x++)
        {
            var i = (y * dialog.Width + x) * 4;
            var gray = (byte)((114 * dialog.Bgra[i] + 587 * dialog.Bgra[i + 1] + 299 * dialog.Bgra[i + 2]) / 1000);
            dialog.Bgra[i] = dialog.Bgra[i + 1] = dialog.Bgra[i + 2] = gray;
        }
        Assert.Null(funding.ReadConfirmation(dialog, default));
        using var ocr = new OnnxTextRecognizer();

        var complete = Empty();
        PasteTemplate(complete, "title_delivery_complete.png", 817, 337);
        var reward = Empty();
        PasteTemplate(reward, "title_claim_result.png", 868, 60);
        var ok = ConfigService.ResolvePath("resources/templates/dialog/button_ok.png");
        var okImage = ImageCodec.DecodePng(File.ReadAllBytes(ok));
        Paste(reward, ok, 960 - okImage.Width / 2, 995 - okImage.Height / 2);
        var milestone = Empty();
        PasteTemplate(milestone, "title_weekly_reward.png", 821, 349);
        // 周奖励按钮尚未出现时也可能残留领取结果标题。
        PasteTemplate(milestone, "title_claim_result.png", 868, 60);
        var pendingMilestone = Encode(milestone);
        if (weekly) PasteTemplate(reward, "title_weekly_reward.png", 821, 349);
        Paste(milestone, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/weekly_continue_mumu.png"), 806, 916);

        var steps = new List<(byte[] Screen, (int, int) Tap)> { (list, (427, 410)) };
        if (!alreadyAccepted)
        {
            steps.Add((accept, (1623, 857)));
            steps.Add((list, (427, 410))); // 承接后回到列表时，重新打开同一栏并核对标题。
        }
        steps.Add((deliver, (1623, 857)));
        steps.Add((confirm, (1151, 848)));
        // 报告过场可能已叠上居中的奖励道具，推进点击始终落在下方。
        var interlude = Encode(Empty());
        steps.Add((interlude, (960, 675)));
        steps.Add((Encode(complete), (960, 675)));
        if (!weeklyFirst) steps.Add((Encode(reward), (960, 995)));
        var milestoneStep = steps.Count;
        if (weekly) steps.Add((Encode(milestone), (960, 950)));
        if (weeklyFirst) steps.Add((Encode(reward), (960, 995)));
        steps.Add((interlude, (960, 675)));
        var adb = new FakeAdbService(list);
        var pendingFrames = 0;
        var promptFrames = 0;
        adb.ScreenshotProvider = () =>
        {
            if (weekly && adb.Taps.Count == milestoneStep && pendingFrames < 4)
            {
                pendingFrames++;
                return pendingMilestone;
            }
            if (weekly && adb.Taps.Count == milestoneStep && ++promptFrames > 1) return pendingMilestone;
            return adb.Taps.Count < steps.Count ? steps[adb.Taps.Count].Screen : finished;
        };
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        using var service = new CharacterRequestService(automation, log, ocr);
        var result = await service.RunFromListAsync("serial");
        Assert.Equal(alreadyAccepted ? 0 : 1, result.Accepted);
        Assert.Equal(1, result.Reported);
        Assert.Empty(result.FailedRoles);
        Assert.Equal(weekly ? 4 : 0, pendingFrames);
        Assert.Equal(weekly ? 1 : 0, promptFrames);
        Assert.Equal(steps.Count, adb.Taps.Count);
        for (var i = 0; i < steps.Count; i++)
        {
            if (weekly && i == milestoneStep)
            {
                Assert.InRange(adb.Taps[i].X, 940, 980);
                Assert.InRange(adb.Taps[i].Y, 935, 975);
            }
            else Assert.Equal(steps[i].Tap, adb.Taps[i]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshAfterTwoReports_ProcessesAllThreeNewRequests(bool expireAtOldDelivery)
    {
        var detail = Empty();
        PasteTemplate(detail, "title_character_requests.png", 216, 17);
        PasteTemplate(detail, "button_next_character.png", 1869, 502);
        PasteTemplate(detail, "title_funding.png", 1403, 246);
        Paste(detail, ConfigService.ResolvePath("resources/templates/common/back.png"), 40, 14);
        PasteTemplate(detail, "button_accept.png", 1442, 798);
        var accept = Encode(detail);
        PasteTemplate(detail, "button_deliver.png", 1584, 837);
        var deliver = Encode(detail);
        var popup = Empty();
        PasteTemplate(popup, "title_confirm_delivery.png", 874, 216);
        PasteTemplate(popup, "button_submit_delivery.png", 1103, 822);
        var confirm = Encode(popup);
        var reward = Empty();
        PasteTemplate(reward, "title_claim_result.png", 868, 60);
        Paste(reward, ConfigService.ResolvePath("resources/templates/dialog/button_ok.png"), 777, 933);
        var claim = Encode(reward);
        var frames = new List<byte[]>();
        void AddPeriod(int slots)
        {
            var list = CreateList(false, true, true);
            for (var slot = 0; slot < slots; slot++)
            {
                frames.AddRange([Encode(list), accept, deliver, confirm, claim]);
                for (var y = 604; y < 678; y++)
                    Array.Clear(list.Bgra, (y * 1920 + 191 + 535 * slot) * 4, 166 * 4);
            }
            if (slots == 3) frames.Add(Encode(list));
            else if (expireAtOldDelivery)
            {
                frames.AddRange([Encode(list), accept, deliver]);
                PasteTemplate(popup, "button_cancel_delivery.png", 729, 822);
                frames.Add(Encode(popup));
            }
        }
        AddPeriod(2);
        var refreshTap = frames.Count - (expireAtOldDelivery ? 1 : 0);
        AddPeriod(3);
        var adb = new FakeAdbService(frames[0]);
        adb.ScreenshotProvider = () => frames[Math.Min(adb.Taps.Count, frames.Count - 1)];
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        using var service = new CharacterRequestService(automation, log, ocr)
        {
            ReadRefreshPeriod = () => adb.Taps.Count < refreshTap ? 1 : 2
        };
        var result = await service.RunFromListAsync("test");
        Assert.Equal(expireAtOldDelivery ? 6 : 5, result.Accepted);
        Assert.Equal(5, result.Reported);
        Assert.Empty(result.FailedRoles);
        if (expireAtOldDelivery) Assert.InRange(adb.Taps[refreshTap].X, 700, 850); // 旧交付只点击取消。
        Assert.Equal(expireAtOldDelivery ? new[] { 427, 962, 1497, 427, 962, 1497 } : new[] { 427, 962, 427, 962, 1497 }, adb.Taps.Where(t => t.Y == 410).Select(t => t.X));
    }

    private static (byte[] Initial, byte[] Detail, byte[] Reward, byte[] Done) CaptureReportFrames()
    {
        var list = CreateList(true, false, true);
        void MarkCompleted(int slot)
        {
            int dx = 535 * slot;
            for (int y = 604; y < 678; y++) Array.Clear(list.Bgra, (y * 1920 + 191 + dx) * 4, 166 * 4);
        }
        MarkCompleted(1);
        var initial = Encode(list);
        MarkCompleted(0);
        var done = Encode(list);
        var detail = Empty();
        Paste(detail, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/capture_report.png"), 0, 0);
        var reward = Empty();
        PasteTemplate(reward, "title_claim_result.png", 868, 60);
        var ok = ConfigService.ResolvePath("resources/templates/dialog/button_ok.png");
        var image = ImageCodec.DecodePng(File.ReadAllBytes(ok));
        Paste(reward, ok, 960 - image.Width / 2, 995 - image.Height / 2);
        return (initial, Encode(detail), Encode(reward), done);
    }

    private static async Task<CharacterRequestResult> RunCaptureReportAsync(FakeAdbService adb, TestLog log, CancellationToken ct = default)
    {
        using var ocr = new OnnxTextRecognizer();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log, textOcr: ocr);
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        using var service = new CharacterRequestService(automation, log, ocr)
        {
            Sortie = new(automation, new StageService(automation, new FakeStageWorkRecognizer(), log),
                new StageSkipService(automation, log), layout, [], ocr, log)
        };
        return await service.RunFromListAsync("replay", ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompletedCaptureReportsFromOriginalSlotWithoutSpendingAp(bool showsReward)
    {
        var (initial, detail, reward, done) = CaptureReportFrames();
        var frames = new[] { initial, detail, reward, done };
        var adb = new FakeAdbService(initial);
        // 慢转场时游戏先画出已完成的列表，随后才覆盖领取结果。
        var previewFrames = 0;
        adb.ScreenshotProvider = () => adb.Taps.Count == 2 && (!showsReward || previewFrames++ < 3)
            ? done : frames[Math.Min(adb.Taps.Count, frames.Length - 1)];
        var result = await RunCaptureReportAsync(adb, new TestLog());
        Assert.Equal(1, result.Reported);
        Assert.Empty(result.FailedRoles);
        Assert.Equal(showsReward ? 3 : 2, adb.Taps.Count);
        Assert.Equal((427, 410), adb.Taps[0]);
        Assert.InRange(adb.Taps[1].X, 1600, 1640);
        Assert.InRange(adb.Taps[1].Y, 840, 875);
        if (showsReward) Assert.Equal((960, 995), adb.Taps[2]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ClaimedRewardHandlesLateWeeklyOrDetailAfterOldList(bool weekly, bool alreadyCleared)
    {
        var (initial, detail, reward, done) = CaptureReportFrames();
        var overlay = Empty();
        PasteTemplate(overlay, "title_weekly_reward.png", 821, 349);
        var pending = Encode(overlay);
        Paste(overlay, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/weekly_continue_mumu.png"), 806, 916);
        var prompt = Encode(overlay);
        // 领奖后短暂看到旧列表或已清空列表，随后周奖励只亮一帧，或回到仍有报告按钮的详情。
        var afterClaim = new Queue<byte[]>();
        afterClaim.Enqueue(alreadyCleared ? done : initial);
        if (!alreadyCleared) afterClaim.Enqueue(Encode(Empty()));
        if (weekly) afterClaim.Enqueue(pending);
        afterClaim.Enqueue(weekly ? prompt : detail);
        var adb = new FakeAdbService(initial);
        var afterReturn = 0;
        adb.ScreenshotProvider = () => adb.Taps.Count switch
        {
            0 => initial,
            1 => detail,
            2 => reward,
            3 => afterClaim.Count > 0 ? afterClaim.Dequeue() : pending,
            _ => ++afterReturn == 1 ? (weekly ? pending : detail) : done
        };
        var result = await RunCaptureReportAsync(adb, new TestLog());
        Assert.Equal(1, result.Reported);
        Assert.Empty(result.FailedRoles);
        Assert.Equal(4, adb.Taps.Count);
        Assert.Equal((960, 995), adb.Taps[2]);
        if (weekly)
        {
            Assert.InRange(adb.Taps[3].X, 940, 980);
            Assert.InRange(adb.Taps[3].Y, 935, 975);
        }
        else
        {
            Assert.InRange(adb.Taps[3].X, 1, 219);
            Assert.InRange(adb.Taps[3].Y, 1, 129);
        }
    }

    [Fact]
    public async Task ClaimedRewardWithoutClearedSlotNeverReportsOrSubmitsAgain()
    {
        var (initial, detail, reward, _) = CaptureReportFrames();
        var adb = new FakeAdbService(initial);
        var log = new TestLog();
        using var stop = new CancellationTokenSource();
        var afterClaim = 0;
        adb.ScreenshotProvider = () =>
        {
            if (adb.Taps.Count >= 3 && ++afterClaim == 4) stop.Cancel();
            return adb.Taps.Count switch { 1 => detail, 2 => reward, _ => initial };
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunCaptureReportAsync(adb, log, stop.Token));
        Assert.Equal(3, adb.Taps.Count);
        Assert.Equal((960, 995), adb.Taps[2]);
        Assert.DoesNotContain(log.Entries, entry => entry.Message.Contains("已领取委托奖励"));
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public void RequestTitles_ClassifyNormalizedDeviceFrames(int width)
    {
        var log = new TestLog();
        using var automation = new AutomationService(new FakeAdbService([]), new TemplateMatcher(), log);
        using var service = new CharacterRequestService(automation, log);
        foreach (var (file, expected) in new[] {
            ("capture_quess_order", CharacterRequestService.RequestKind.Capture),
            ("sortie_shakti_order", CharacterRequestService.RequestKind.Sortie),
            ("mumu_char_development", CharacterRequestService.RequestKind.Development),
            ("cruise_header", CharacterRequestService.RequestKind.Unknown) })
        {
            var patch = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Base", file + ".png")));
            var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
            for (var y = 0; y < patch.Height; y++)
                Buffer.BlockCopy(patch.Bgra, y * patch.Width * 4, pixels, y * 1920 * 4, patch.Width * 4);
            var frame = ImageCodec.DecodePng(TestImageFactory.ThroughResolution(ImageCodec.EncodePng(pixels, 1920, 1080), width));
            Assert.Equal(expected, service.ReadTitle(frame, default).Kind);
        }
    }

    [Theory]
    [InlineData("development")]
    [InlineData("funding")]
    public void ReadsLd900OrdinaryTitle(string name)
    {
        var frame = Empty();
        Paste(frame, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base", $"ld900_title_{name}.png"), 1340, 225);
        var log = new TestLog();
        using var automation = new AutomationService(new FakeAdbService([]), new TemplateMatcher(), log);
        using var service = new CharacterRequestService(automation, log);
        var expected = name == "development" ? CharacterRequestService.RequestKind.Development : CharacterRequestService.RequestKind.Funding;
        Assert.Equal(expected, service.ReadTitle(frame, default).Kind);
    }

    [Fact]
    public void MuMuCharDetail_MatchesCounterattackCharAtTheProjectedPosition()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/mumu_char_development.png");
        var frame = ImageCodec.DecodePng(File.ReadAllBytes(file));
        var label = new TemplateImages(Root + "title_development.png");
        var hit = label.Match(new TemplateMatcher(), frame, .96, new(1340, 225, 300, 80), default);
        Assert.NotNull(hit);
        using var ocr = new OnnxTextRecognizer();
        var catalog = new CharacterRequestCatalog(ocr);
        var order = Assert.IsType<DevelopmentOrder>(catalog.ReadDevelopment(frame, hit.Region, default));
        Assert.Equal(("1111000020101", "1100", 1, 0),
            (order.Offer.Id, order.Offer.SeriesId, order.Offer.Amount, order.Progress));

        // 身份特征移出委托卡挂点时，编号和进度仍正确也不能接受。
        for (var y = 205; y < 604; y++)
        {
            var row = y * frame.Width * 4;
            Array.Copy(frame.Bgra, row + 420 * 4, frame.Bgra, row + 160 * 4, 397 * 4);
            Array.Clear(frame.Bgra, row + 557 * 4, 260 * 4);
        }
        Assert.Null(catalog.ReadDevelopment(frame, hit.Region, default));
    }

    [Fact]
    public void DetailPortraits_ResolveFaDeliveryAndSeedLacusDevelopment()
    {
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures/Base");
        var title = new Roi(1403, 246, 135, 35);
        var screen = Empty();
        Paste(screen, Path.Combine(fixtures, "development_number6.png"), 1538, 243);
        using var ocr = new OnnxTextRecognizer();
        var catalog = new CharacterRequestCatalog(ocr);
        Assert.Null(catalog.ReadDelivery(screen, title, default));
        Assert.False(string.IsNullOrWhiteSpace(catalog.FailureReason));
        Paste(screen, Path.Combine(fixtures, "ld_fa_request_portrait.png"), 446, 328);
        var delivery = Assert.IsType<DeliveryOffer>(catalog.ReadDelivery(screen, title, default));
        Assert.Equal(("1080000701", 6, "1080003600"), (delivery.RoleId, delivery.Number, delivery.UnitId));
        Assert.Null(catalog.FailureReason);

        screen = Empty();
        Paste(screen, Path.Combine(fixtures, "ld_lacus_seed_request_portrait.png"), 515, 256);
        Paste(screen, Path.Combine(fixtures, "development_number6.png"), 1538, 243);
        Paste(screen, Path.Combine(fixtures, "development_zero.png"), 1703, 458);
        var order = Assert.IsType<DevelopmentOrder>(catalog.ReadDevelopment(screen, title, default));
        Assert.Equal(("1130000320015", "3000", 3, 0),
            (order.Offer.Id, order.Offer.SeriesId, order.Offer.Amount, order.Progress));
    }

    [Theory]
    [InlineData("1420000104", "00104", 511, 336, "1420000300", "1420004300", "142001")]
    [InlineData("1420000200", "00200", 557, 403, "1420002800", "1420002500", "142001")]
    [InlineData("1420001900", "01900", 437, 329, "1420004800", "1420001100", "142002")]
    public void ReconguistaDetailResolvesDevelopmentAndBothDeliveryTypes(string role, string sprite,
        int originX, int originY, string ordinaryUnit, string specialUnit, string diagram)
    {
        // 用原生立绘和详情卡挂点独立还原位置，编号、进度沿用实机裁图。
        var screen = Empty();
        using var art = Cv2.ImRead(ConfigService.ResolvePath(Root + $"portraits/cc_g4200c{sprite}_02_01.png"), ImreadModes.Unchanged);
        const double scale = .85 * .7;
        using var transform = Mat.FromPixelData(2, 3, MatType.CV_64FC1, new double[] {
            scale, 0, 420 + (originX - 1024) * scale, 0, scale, 597.6 + (originY - 1024) * scale });
        using var frame = Mat.FromPixelData(screen.Height, screen.Width, MatType.CV_8UC4, screen.Bgra);
        Cv2.WarpAffine(art, frame, transform, frame.Size());
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures/Base");
        Paste(screen, Path.Combine(fixtures, "development_number6.png"), 1538, 243);
        Paste(screen, Path.Combine(fixtures, "development_zero.png"), 1703, 458);
        using var ocr = new OnnxTextRecognizer();
        var catalog = new CharacterRequestCatalog(ocr);
        var title = new Roi(1403, 246, 135, 35);
        var development = Assert.IsType<DevelopmentOrder>(catalog.ReadDevelopment(screen, title, default)).Offer;
        Assert.Equal(($"1{role}14", "4200", "1420002300", 3, 4000),
            (development.Id, development.SeriesId, development.UnitId, development.Amount, development.Capital));
        var ordinary = Assert.IsType<DeliveryOffer>(catalog.ReadDelivery(screen, title, default));
        Assert.Equal((role, 6, ordinaryUnit), (ordinary.RoleId, ordinary.Number, ordinary.UnitId));
        var special = Assert.IsType<DeliveryOffer>(catalog.ReadSpecialDelivery(screen, 4, default));
        Assert.Equal(($"2{role}04", specialUnit), (special.SpecialOfferId, special.UnitId));
        foreach (var offer in new[] { ordinary, special })
        {
            var target = Assert.IsType<DevelopmentTarget>(DevelopmentRequestIndex.ForDelivery(offer, new()));
            Assert.Equal(("4200", diagram, 2), (target.Route.SeriesId, target.Route.DiagramId, target.Route.TabCount));
        }
    }

    [Fact]
    public void ReconguistaSortiesAndStrengthUseTheRequestedSeries()
    {
        for (var number = 1; number <= 5; number++)
        {
            var order = Assert.IsType<SortieOffer>(DevelopmentRequestIndex.FindSortie("1420000200", number));
            Assert.Equal(("4200", number), (order.SeriesId, order.Amount));
            Assert.Null(DevelopmentRequestIndex.FindSortie("1420000200", number, capture: true));
        }
        Assert.Null(DevelopmentRequestIndex.FindSortie("1420000200", 6));
        var offer = new StrengthOffer("1142000010411", "Reconguista in G", 5);
        var request = new StrengthRequest("1420000104", "贝利·杰纳姆", offer, 0);
        var target = Assert.IsType<DevelopmentTarget>(DevelopmentRequestIndex.ForStrength(request));
        Assert.Equal(("1420002300", "142001", 4000), (target.UnitId, target.Route.DiagramId, target.Route.Capital));
        Assert.Null(DevelopmentRequestIndex.ForStrength(request with { Offer = offer with { Amount = 6 } }));
    }

    [Theory]
    [InlineData("development_zero.png", 0)]
    [InlineData("development_three.png", 3)]
    public void Development_UsesRoleAndOfferNumberAndVerifiesProgress(string counter, int progress)
    {
        var screen = Empty();
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures/Base");
        var title = new Roi(1403, 246, 135, 35);
        Paste(screen, Path.Combine(fixtures, "development_number6.png"), 1538, 243);
        Paste(screen, Path.Combine(fixtures, counter), 1703, 410);
        using var ocr = new OnnxTextRecognizer();
        var catalog = new CharacterRequestCatalog(ocr);
        Assert.Null(catalog.ReadDevelopment(screen, title, default));
        Paste(screen, Path.Combine(fixtures, "develop_shakti_detail.png"), 473, 304);
        var order = Assert.IsType<DevelopmentOrder>(catalog.ReadDevelopment(screen, title, default));
        Assert.Equal(("1750", "1175000400", 4000, 3, progress),
            (order.Offer.SeriesId, order.Offer.UnitId, order.Offer.Capital, order.Offer.Amount, order.Progress));
        Assert.Equal("1001003800", DevelopmentRequestIndex.Find("1001001801", 6)?.UnitId);
        Assert.Null(DevelopmentRequestIndex.Find("1001001801", 9));
        Paste(screen, Path.Combine(fixtures, counter), 1703, 458);
        Assert.Null(catalog.ReadDevelopment(screen, title, default));
    }

    private const string Root = "resources/templates/base/character_requests/";
    private static byte[] Encode(ScreenImage image) => ImageCodec.EncodePng(image.Bgra, image.Width, image.Height);
    private static ScreenImage Empty() => new()
        { Width = 1920, Height = 1080, Bgra = TestImageFactory.CreateBgra(1920, 1080, 30) };

    internal static ScreenImage CreateList(bool locked, bool thirdRank, bool hasTitle)
    {
        var screen = Empty();
        Paste(screen, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/list_card_edges.png"), 183, 677);
        if (hasTitle) PasteTemplate(screen, "title_character_requests.png", 216, 17);
        for (var slot = 0; slot < (thirdRank ? 3 : 2); slot++)
            Paste(screen, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/rank_ld720.png"), 254 + slot * 535, 625);
        if (locked) Paste(screen, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/character_third_slot_lock.png"), 1452, 284);
        return screen;
    }

    private static void PasteTemplate(ScreenImage screen, string name, int x, int y) =>
        Paste(screen, ConfigService.ResolvePath(Root + name), x, y);

    private static void Paste(ScreenImage screen, string path, int x, int y)
    {
        var image = ImageCodec.DecodePng(File.ReadAllBytes(path));
        for (var row = 0; row < image.Height; row++)
            Buffer.BlockCopy(image.Bgra, row * image.Width * 4, screen.Bgra,
                ((y + row) * screen.Width + x) * 4, image.Width * 4);
    }
}
