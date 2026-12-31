using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.UI;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

public sealed partial class StageSkipBudgetTests
{
    [Fact]
    public void SortieTitlePortraitAndProgressIdentifyTheSameOrder()
    {
        var frame = new ScreenImage { Width = 1920, Height = 1080, Bgra = TestImageFactory.CreateBgra(1920, 1080, 0) };
        Paste(frame, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/sortie_shakti_order.png"), 0, 0);
        using var ocr = new OnnxTextRecognizer();
        var label = new TemplateImages("resources/templates/base/character_requests/title_sortie_request.png");
        var title = label.Match(new TemplateMatcher(), frame, .96, new(1340, 225, 300, 80), default);
        Assert.NotNull(title);
        var order = new CharacterRequestCatalog(ocr).ReadSortie(frame, title.Region, default);
        Assert.Equal(new SortieOrder(new("1175003401", "请求出击2", "1750", 2), 0), order);
        Assert.Null(DevelopmentRequestIndex.FindSortie("1175003401", 6));
    }

    [Fact]
    public void CaptureOrderIsBoundToQuessSeriesAndActualProgress()
    {
        var frame = new ScreenImage { Width = 1920, Height = 1080, Bgra = TestImageFactory.CreateBgra(1920, 1080, 0) };
        Paste(frame, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/capture_quess_order.png"), 0, 0);
        using var ocr = new OnnxTextRecognizer();
        var label = new TemplateImages("resources/templates/base/character_requests/title_capture_unit.png");
        var title = label.Match(new TemplateMatcher(), frame, .96, new(1340, 225, 300, 80), default);
        Assert.NotNull(title);
        var catalog = new CharacterRequestCatalog(ocr);
        Assert.Equal(new SortieOrder(new("1110000701", "夺取单位3", "1100", 3), 2),
            catalog.ReadSortie(frame, title.Region, default, capture: true));
        Assert.Null(catalog.ReadSortie(frame, title.Region, default));
        Paste(frame, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/capture_report.png"), 0, 0);
        Assert.Equal(3, catalog.ReadSortie(frame, title.Region, default, capture: true)?.Progress);
        Assert.NotNull(new TemplateImages("resources/templates/base/character_requests/button_report.png")
            .Match(new TemplateMatcher(), frame, .93, new(1540, 800, 170, 110)));
    }

    [Theory]
    [InlineData("two", 3, 2)]
    [InlineData("one", 3, 1)]
    [InlineData("zero", 1, 0)]
    public void RewardReadsOnlyGreenCaptureCards(string sample, int skips, int captured)
    {
        var frame = new ScreenImage { Width = 1920, Height = 1080, Bgra = TestImageFactory.CreateBgra(1920, 1080, 0) };
        Paste(frame, Path.Combine(AppContext.BaseDirectory, $"Fixtures/Base/capture_reward_{sample}.png"), 0, 0);
        using var ocr = new OnnxTextRecognizer();
        var budget = new CaptureRequestBudget(CharacterRequestService.RefreshPeriod);
        Assert.Equal(captured, budget.ReadRewards(frame, skips, ocr, default));
        Assert.Null(budget.ReadRewards(frame, skips + 1, ocr, default));
        if (captured > 0)
        {
            // 保留绿底，遮挡卡片标签；未知卡片不能当作零掉落继续消费。
            for (int y = 368; y < 400; y++) Array.Clear(frame.Bgra, (1920 * y + 130) * 4, 67 * 4);
            Assert.Null(budget.ReadRewards(frame, skips, ocr, default));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CaptureHardThree_RequiresConfirmedNodeBeforeSpending(bool startsAtEdge, bool dragHasNoEffect)
    {
        byte[] Frame(string sample)
        {
            var frame = new ScreenImage { Width = 1920, Height = 1080, Bgra = TestImageFactory.CreateBgra(1920, 1080, 0) };
            Paste(frame, Path.Combine(AppContext.BaseDirectory, $"Fixtures/Base/capture_{sample}.png"), 0, 0);
            return ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height);
        }
        var frames = new[] { "hard3", "preview", "reward_two", "returned" }.Select(Frame).ToArray();
        // 仅平移关卡轨道，将实机 HARD 3 台座裁到左边缘；作品、标题和奖励保持原帧。
        var edge = ImageCodec.DecodePng(frames[0]);
        for (int y = 510; y < 976; y++)
        {
            int row = y * edge.Width * 4;
            Buffer.BlockCopy(edge.Bgra, row + 760 * 4, edge.Bgra, row, 255 * 4);
            Array.Clear(edge.Bgra, row + 255 * 4, 760 * 4);
        }
        var clipped = ImageCodec.EncodePng(edge.Bgra, edge.Width, edge.Height);
        var adb = new FakeAdbService(frames[0]);
        adb.ScreenshotProvider = () => startsAtEdge && (adb.Swipes.Count == 0 || dragHasNoEffect)
            ? clipped : frames[Math.Min(adb.Taps.Count, frames.Length - 1)];
        using var ocr = new OnnxTextRecognizer();
        var matcher = new TemplateMatcher();
        var log = new TestLog();
        using var auto = new AutomationService(adb, matcher, log, textOcr: ocr);
        using var numbers = new OnnxStageNumberRecognizer(ocr);
        using var nodes = new StageNodeRecognizer(adb, matcher, log,
            ConfigService.ResolvePath("resources/templates/stage/node_states"), numberRecognizer: numbers);
        var nav = new StageService(auto, new FakeStageWorkRecognizer(), log,
            new StageNavigationOptions { PageSettleMs = 0 }, nodeRecognizer: nodes);
        var skip = new StageSkipService(auto, log, new()
        {
            SkipResultTemplatePath = ConfigService.ResolvePath("resources/templates/stage/skip/skip_result.png"),
            SkipCountLimitTemplatePath = ConfigService.ResolvePath("resources/templates/stage/skip/count_limit.png"),
            SettleAfterOkMs = 0, SkipResultTimeoutMs = 3500, LateResultRecoveryTimeoutMs = 0
        });
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        var work = new HardStageEntry { Id = 4, NormalCount = 5, HardCount = 3, Screenshot = "logo_l_series_1100.webp" };
        var task = new SortieRequestService(auto, nav, skip, layout, [work], ocr, log);
        var budget = new CaptureRequestBudget(CharacterRequestService.RefreshPeriod);
        budget.TryReserve(60);
        var order = new SortieOrder(new("1110000701", "夺取单位3", "1100", 3), 0);
        if (dragHasNoEffect)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => task.RunAsync("replay", order, default, budget));
            Assert.Equal(30, budget.RemainingAp);
            Assert.Empty(adb.Taps);
            Assert.Equal((180, 540, 420, 540, 650), Assert.Single(adb.Swipes));
            return;
        }
        Assert.Equal(2, await task.RunAsync("replay", order, default, budget));
        Assert.Equal(0, budget.RemainingAp);
        Assert.Equal(4, adb.Taps.Count); // 略过、执行、结果 OK、返回委托。
        if (startsAtEdge) Assert.Equal((180, 540, 420, 540, 650), Assert.Single(adb.Swipes));
        else Assert.Empty(adb.Swipes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExhaustedHardContinuesLeftAcrossNormalStagesWithOneBudget(bool neighborAtEdge)
    {
        byte[] Frame(string sample, string? rail = null)
        {
            var frame = new ScreenImage { Width = 1920, Height = 1080, Bgra = TestImageFactory.CreateBgra(1920, 1080, 0) };
            Paste(frame, Path.Combine(AppContext.BaseDirectory, $"Fixtures/Base/capture_{sample}.png"), 0, 0);
            if (rail is not null) Paste(frame, Path.Combine(AppContext.BaseDirectory, $"Fixtures/StageNodes/{rail}.png"), 0, 600);
            return ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height);
        }
        // 首帧及第二帧右侧均为次数上限；切换到第三个节点才有可用次数。
        var frames = new[] { Frame("returned", "normal11-mumu5558"), Frame("returned", "normal10-mumu5556"),
            Frame("hard3"), Frame("preview"), Frame("reward_two"), Frame("returned") };
        var adb = new FakeAdbService(frames[0]);
        adb.ScreenshotProvider = () => frames[Math.Min(adb.Taps.Count, frames.Length - 1)];
        using var ocr = new OnnxTextRecognizer();
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: ocr);
        var nodes = new FakeStageNodeRecognizer();
        StageNodeRecognition At(int x, WorkStageKind kind, int n, int index) =>
            new(x, 840, kind, n, WorkStageNodeState.Completed, new(kind, n, index), "");
        if (neighborAtEdge) nodes.EnqueueResults(At(220, WorkStageKind.Hard, 1, 11), At(220, WorkStageKind.Hard, 1, 11));
        nodes.EnqueueResults(At(450, WorkStageKind.Hard, 1, 11), At(553, WorkStageKind.Boss, 10, 10),
            At(360, WorkStageKind.Normal, 9, 9));
        var nav = new StageService(auto, new FakeStageWorkRecognizer(), log, nodeRecognizer: nodes);
        var skip = new StageSkipService(auto, log, new()
        {
            SkipResultTemplatePath = ConfigService.ResolvePath("resources/templates/stage/skip/skip_result.png"),
            SkipCountLimitTemplatePath = ConfigService.ResolvePath("resources/templates/stage/skip/count_limit.png"),
            SettleAfterOkMs = 0, SkipResultTimeoutMs = 3500, LateResultRecoveryTimeoutMs = 0
        });
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        var work = new HardStageEntry { Id = 4, NormalCount = 10, HardCount = 3, Screenshot = "logo_l_series_1100.webp" };
        var task = new SortieRequestService(auto, nav, skip, layout, [work], ocr, log);
        var budget = new CaptureRequestBudget(CharacterRequestService.RefreshPeriod, 120);
        budget.TryReserve(90);
        Assert.Equal(2, await task.RunAsync("replay", new(new("1110000701", "夺取单位3", "1100", 3), 0), default, budget));
        Assert.Equal(0, budget.RemainingAp);
        Assert.Equal(6, adb.Taps.Count);
        if (neighborAtEdge) Assert.Equal((180, 540, 420, 540, 650), Assert.Single(adb.Swipes));
        else Assert.Empty(adb.Swipes);
        Assert.InRange(adb.Taps[0].X, 244, 278);
        Assert.InRange(adb.Taps[1].X, 340, 382);
        Assert.Equal((1674, 710), adb.Taps[2]);
    }

    [Fact]
    public void CaptureStopsBeforeSpendingPastLimitOrRefresh()
    {
        var budget = new CaptureRequestBudget(CharacterRequestService.RefreshPeriod);
        budget.TryReserve(60);
        Assert.Throws<InvalidOperationException>(() => budget.TryReserve(31));
        Assert.Equal(30, budget.RemainingAp);
        budget.TryReserve(30);
        Assert.Throws<InvalidOperationException>(() => budget.TryReserve(10));
        var expired = new CaptureRequestBudget(-1, 90);
        Assert.False(expired.TryReserve(10));
        Assert.Equal(90, expired.RemainingAp);
    }

    [Theory]
    [InlineData(20, 10, 3, 5, 2)]
    [InlineData(9, 10, 3, 1, 0)]
    [InlineData(174, 10, 3, 2, 2)]
    [InlineData(174, 10, 1, 5, 1)]
    public void UsesSmallestLimit(int ap, int cost, int remaining, int requested, int expected) =>
        Assert.Equal(expected, new StageSkipBudget.Stage(ap, cost, remaining).CountFor(requested));

    [Fact]
    public void RightAlignedSingleDigitBalanceIgnoresLowConfidencePadding()
    {
        var frame = Frame();
        Paste(frame, Path.Combine(AppContext.BaseDirectory, "Fixtures/ApConsumption/ap-7-of-157.png"), 1711, 31);
        using var ocr = new OnnxTextRecognizer();
        var budget = new StageSkipBudget(ocr, ConfigService.Resources);
        Assert.Equal((7, false), budget.ReadBalance(frame, default));
    }

    [Fact]
    public void JapaneseHardReadsApAboveNaturalCap()
    {
        using var ocr = new OnnxTextRecognizer();
        var budget = new StageSkipBudget(ocr, new ResourceResolver(AppContext.BaseDirectory, "ja"));
        var frame = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures/ApConsumption/ja-zeta-hard2-ready.png")));
        Assert.Equal(new StageSkipBudget.Stage(760, 10, 3), budget.ReadStage(frame, true, default));
    }

    private static string Resource(string relative) => ConfigService.ResolvePath("resources/templates/" + relative);
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures/ApConsumption/sortie_" + name + ".png");
    private static ScreenImage Frame() => new() { Width = 1920, Height = 1080, Bgra = TestImageFactory.CreateBgra(1920, 1080, 0) };

    [Theory]
    [InlineData("23 / 164", 23)]
    [InlineData("999+ / 164", 999)]
    [InlineData("-23/164", null)]
    [InlineData("2 3/164", null)]
    [InlineData("23-164", null)]
    public void ApBalanceAcceptsSeparatorPaddingOnly(string text, int? expected)
    {
        Assert.Equal(expected, StageSkipBudget.ParseBalance(text)?.Ap);
    }

    [Fact]
    public async Task DailyApReadFailureAfterRejectedBatchCancelsSkip()
    {
        var dialog = Frame();
        Paste(dialog, Fixture("dialog"), 561, 206);
        var recovery = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures/Sortie/ap-recovery-ldplayer.png")));
        var adb = Replay(Frame(), dialog, recovery, dialog, Frame());
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        var skip = await CreateSkip(auto, log).SkipDailyHardAsync("replay", layout, default);
        Assert.True(skip.DailyApBudgetUnreadable, skip.Message);
        Assert.Contains(log.Entries, entry => entry.Message.Contains("未确认选关页标题"));
        Assert.False(skip.Success);
        var cancel = new SkipExecutionDialogRecognizer().Recognize(dialog, default)!.Cancel;
        Assert.Equal((cancel.CenterX, cancel.CenterY), adb.Taps.Last());
        Assert.Equal(4, adb.Taps.Count);
    }

    private static FakeAdbService Replay(params ScreenImage[] sequence)
    {
        var frames = sequence.Select(f => ImageCodec.EncodePng(f.Bgra, f.Width, f.Height)).ToArray();
        var adb = new FakeAdbService(frames[0]);
        adb.ScreenshotProvider = () => frames[Math.Min(adb.Taps.Count, frames.Length - 1)];
        return adb;
    }

    private static StageSkipService CreateSkip(AutomationService auto, TestLog log, MainScreenDetector? home = null) => new(auto, log, new()
    {
        SkipResultTemplatePath = Resource("stage/skip/skip_result.png"),
        SkipCountLimitTemplatePath = Resource("stage/skip/count_limit.png"),
        ApRecoveryPromptTemplatePath = Resource("stage/skip/ap_recovery_title.png"),
        ApRecoveryCloseTemplatePath = Resource("common/close.png"),
        RecoverUnchangedExecutionDialog = true,
        IsMainScreen = home is null ? null : home.IsMainScreen,
        ApRecoverySettleMs = 0, SkipDialogWaitMs = 0, SettleAfterOkMs = 0,
        SkipResultTimeoutMs = 2500, PostSkipTimeoutMs = 2500
    });

    [Fact]
    public async Task DailyHard_HomeWithoutResultCannotConfirmOrResend()
    {
        var dialog = Frame();
        Paste(dialog, Fixture("dialog"), 561, 206);
        var home = Frame();
        Paste(home, Resource("home/home_screen_button_activated.png"), 20, 978);
        var adb = Replay(Frame(), dialog, home);
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        var skip = new StageSkipService(auto, log, new()
        {
            SkipResultTemplatePath = Resource("stage/skip/skip_result.png"),
            SkipCountLimitTemplatePath = Resource("stage/skip/count_limit.png"),
            IsMainScreen = new MainScreenDetector(adb, new TemplateMatcher(), log).IsMainScreen,
            SkipDialogWaitMs = 0, SkipResultTimeoutMs = 350, LateResultRecoveryTimeoutMs = 0
        });
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        var batch = await skip.SkipDailyHardAsync("replay", layout, default);
        Assert.False(batch.Success);
        Assert.False(batch.SettledAtHome);
        Assert.False(batch.AwaitingStageConfirmation);
        Assert.Equal(2, adb.Taps.Count);
    }

    [Fact]
    public async Task PresetShortage_CancelsOnlyVisibleDialogAtActualPosition()
    {
        var dialog = Frame();
        Paste(dialog, Path.Combine(AppContext.BaseDirectory, "Fixtures/Upgrade/execute.png"), 0, 880);
        var recovery = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures/Sortie/ap-recovery-ldplayer.png")));
        var adb = Replay(Frame(), dialog, recovery, dialog, Frame());
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        var batch = await CreateSkip(auto, log).SkipPresetAsync("replay", layout, default);
        Assert.True(batch.IsApInsufficient, batch.Message);
        Assert.Equal(4, adb.Taps.Count);
        Assert.InRange(adb.Taps[3].Y, 980, 1010);
        Assert.InRange(adb.Taps[3].X, 760, 780);
    }

    [Fact]
    public async Task DailyHard_UsesGameSelectionWithUnreadableStageNumbers()
    {
        var dialog = Frame();
        Paste(dialog, Fixture("dialog"), 561, 206);
        var result = Frame();
        Paste(result, Resource("stage/skip/skip_result.png"), 820, 30);
        var done = Frame();
        Paste(done, Resource("stage/skip/count_limit.png"), 1590, 680);
        var adb = Replay(Frame(), dialog, result, done);
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        var batch = await CreateSkip(auto, log).SkipDailyHardAsync("replay", layout, default);
        Assert.True(batch.Success, batch.Message);
        Assert.Equal(3, adb.Taps.Count); // 打开、执行默认批次、结果 OK。
        Assert.Equal((1674, 710), adb.Taps[0]);
        Assert.InRange(adb.Taps[1].X, 1020, 1040);
        Assert.InRange(adb.Taps[1].Y, 840, 860);
        Assert.Equal((1676, 988), adb.Taps[2]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaptureZzHardThree_VerifiesCappedHudAgainstExactPreview(bool wrongCost)
    {
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var stage = Frame();
        Paste(stage, Path.Combine(fixtures, "ApConsumption/ld-zz-hard3-ready.png"), 0, 0);
        // 挑战给出目标作品，入口和结算返回均允许作品标志被遮挡。
        for (var y = 130; y < 414; y++) Array.Clear(stage.Bgra, y * 1920 * 4, 540 * 4);
        var dialog = Frame();
        Paste(dialog, Path.Combine(fixtures, "ApConsumption/ld-zz-preview-3.png"), 560, 205);
        var one = Frame();
        Paste(one, Path.Combine(fixtures, "ApConsumption/ld-zz-preview-1.png"), 560, 205);
        var reward = Frame();
        Paste(reward, Path.Combine(fixtures, "Base/capture_reward_one.png"), 0, 0);
        var oneSkip = Frame();
        Paste(oneSkip, Path.Combine(fixtures, "Base/capture_reward_zero.png"), 0, 0);
        // 用既有的实机结算字形组成「略过一次、获得一台」的后续回放。
        for (var y = 966; y < 1010; y++)
        {
            var offset = (y * 1920 + 1408) * 4;
            Buffer.BlockCopy(oneSkip.Bgra, offset, reward.Bgra, offset, 41 * 4);
        }
        var returned = new ScreenImage { Width = 1920, Height = 1080, Bgra = stage.Bgra.ToArray() };
        Draw(returned, new(1660, 627, 106, 44), "2/3", true);
        using var ocr = new OnnxTextRecognizer();
        var log = new TestLog();
        var matcher = new TemplateMatcher();
        if (wrongCost)
            for (var y = 592; y < 636; y++)
            {
                var offset = (y * 1920 + 1250) * 4;
                Buffer.BlockCopy(dialog.Bgra, offset, one.Bgra, offset, 196 * 4);
            }
        // 返回控件只在退出时使用。入口帧特意遮住它，返回帧仍保留可点击按钮。
        for (var y = 0; y < 108; y++) Array.Clear(stage.Bgra, y * 1920 * 4, 200 * 4);
        var adb = Replay(stage, dialog, one, reward, returned);
        using var auto = new AutomationService(adb, matcher, log, textOcr: ocr);
        var reader = new StageSkipBudget(ocr, auto.Resources);
        Assert.True(reader.OnStage(stage, default));
        Assert.Equal(new StageSkipBudget.Stage(999, 10, 3, true), reader.ReadStage(stage, true, default));
        Assert.Equal(60958, reader.OriginalAp(one, default));
        Assert.Equal(wrongCost ? 60928 : 60948, reader.ProjectedAp(one, default));
        using var nodes = new StageNodeRecognizer(adb, matcher, log, Resource("stage/node_states"));
        var nav = new StageService(auto, new FakeStageWorkRecognizer(), log, nodeRecognizer: nodes);
        var work = new HardStageEntry { Id = 3, NormalCount = 18, HardCount = 3, Screenshot = "logo_l_series_0950.webp" };
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        var task = new SortieRequestService(auto, nav, CreateSkip(auto, log), layout, [work], ocr, log);
        var budget = new CaptureRequestBudget(CharacterRequestService.RefreshPeriod, 10);
        var order = new SortieOrder(Assert.IsType<SortieOffer>(DevelopmentRequestIndex.FindSortie("1095000201", 1, capture: true)), 0);
        if (wrongCost)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => task.RunAsync("replay", order, default, budget));
            Assert.Contains("AP 预览", error.Message);
            Assert.Equal(2, adb.Taps.Count);
            Assert.Equal(10, budget.RemainingAp);
            return;
        }
        Assert.Equal(1, await task.RunAsync("replay", order, default, budget));
        Assert.Equal(0, budget.RemainingAp);
        Assert.Equal(5, adb.Taps.Count);
        Assert.Equal((630, 477), adb.Taps[1]);
    }

    [Fact]
    public async Task ChallengeWaitsForStageTitleBeforeAnyInput()
    {
        var frame = Frame();
        Paste(frame, Path.Combine(AppContext.BaseDirectory, "Fixtures/ApConsumption/ld-zz-hard3-ready.png"), 0, 0);
        Array.Clear(frame.Bgra, 0, 130 * frame.Width * 4);
        var adb = Replay(frame);
        using var stop = new CancellationTokenSource();
        adb.BeforeScreenshotAsync = (count, _) =>
        {
            if (count == 3) stop.Cancel();
            return Task.CompletedTask;
        };
        using var ocr = new OnnxTextRecognizer();
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: ocr);
        var nav = new StageService(auto, new FakeStageWorkRecognizer(), log);
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        var work = new HardStageEntry { Id = 3, Screenshot = "logo_l_series_0950.webp" };
        var service = new SortieRequestService(auto, nav, CreateSkip(auto, log), layout, [work], ocr, log);
        var order = new SortieOrder(new("1095000201", "夺取单位1", "950", 1), 0);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CaptureAsync("replay", order,
            CharacterRequestService.RefreshPeriod, stop.Token));
        Assert.Empty(adb.Taps);
        Assert.Empty(adb.Swipes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SortieRequest_UsesRemainingDemandOnNarrativeHardOne(bool refreshBeforeExecute)
    {
        var stage = Frame();
        Paste(stage, Path.Combine(AppContext.BaseDirectory, "Fixtures/ApConsumption/ld-nt-hard1-ready.png"), 0, 0);
        // 挑战给出目标作品，入口和结算返回均允许作品标志被遮挡。
        for (var y = 130; y < 414; y++) Array.Clear(stage.Bgra, y * 1920 * 4, 540 * 4);
        var dialog = Frame();
        Paste(dialog, Fixture("dialog"), 561, 206);
        var two = Frame();
        Paste(two, Fixture("two"), 561, 206);
        // 两张弹窗取自较早的实机回放，体力统一到此次 NT 关卡的 248 AP。
        Draw(dialog, new(911, 590, 133, 47), "248", false);
        Draw(dialog, new(1370, 592, 76, 44), "218", false);
        Draw(two, new(911, 590, 133, 47), "248", false);
        Draw(two, new(1370, 592, 76, 44), "228", false);
        var result = Frame();
        Paste(result, Resource("stage/skip/skip_result.png"), 820, 30);
        var returned = new ScreenImage { Width = stage.Width, Height = stage.Height, Bgra = stage.Bgra.ToArray() };
        Draw(returned, new(1660, 627, 106, 44), "2/4", true);
        Draw(returned, new(1711, 31, 126, 32), "228/166", true);
        var adb = refreshBeforeExecute ? Replay(stage, dialog, two, stage) : Replay(stage, dialog, two, result, returned);
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: ocr);
        var numbers = new StageSkipBudget(ocr, auto.Resources);
        Assert.Equal(new StageSkipBudget.Stage(248, 10, 4), numbers.ReadStage(stage, true, default));
        Assert.Equal(new StageSkipBudget.Stage(228, 10, 2), numbers.ReadStage(returned, true, default));
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        var nodes = new FakeStageNodeRecognizer();
        nodes.EnqueueResults(new StageNodeRecognition(600, 840, WorkStageKind.Hard, 1, WorkStageNodeState.Completed,
            new(WorkStageKind.Hard, 1, 5), ""));
        var nav = new StageService(auto, new FakeStageWorkRecognizer(), log, nodeRecognizer: nodes);
        var work = new HardStageEntry { Id = 8, NormalCount = 4, HardCount = 2, Screenshot = "logo_l_series_1440.webp" };
        var task = new SortieRequestService(auto, nav, CreateSkip(auto, log), layout, [work], ocr, log);
        var order = new SortieOrder(Assert.IsType<SortieOffer>(DevelopmentRequestIndex.FindSortie("1144000600", 3)), 1);
        if (refreshBeforeExecute)
        {
            Assert.Equal(0, await task.RunAsync("replay", order, default, isRequestCurrent: () => adb.Taps.Count < 2));
            Assert.Equal(4, adb.Taps.Count); // 打开、减次、取消、从选关页返回。
            Assert.True(adb.Taps[2].X < 960);
            return;
        }
        Assert.Equal(2, await task.RunAsync("replay", order, default));
        Assert.Equal(5, adb.Taps.Count); // 打开、从预选 3 次减到 2 次、执行、结果 OK、返回委托。
        Assert.Equal((759, 477), adb.Taps[1]);
        Assert.InRange(adb.Taps[2].X, 1020, 1040);
        Assert.InRange(adb.Taps[2].Y, 840, 860);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task SortieRequest_GReconguistaStartsLeftOfExpert(bool passed, bool returnsToExpert)
    {
        // 用已有选关轨道与略过窗口重现阿依达的 0/1 委托。注入末段编号，保留实机光圈和 HARD 通关标记。
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        ScreenImage Stage(string rail)
        {
            var frame = Frame();
            Paste(frame, Path.Combine(fixtures, "ApConsumption/ld-zz-hard3-ready.png"), 0, 0);
            Paste(frame, Path.Combine(fixtures, $"StageNodes/{rail}.png"), 0, 400);
            Paste(frame, Resource("stage/node_states/label_expert.png"), 696, 634);
            if (passed)
            {
                TestImageFactory.PasteColoredBlock(frame.Bgra, frame.Width, 150, 138, 715, 490, 0, 0, 0);
                Paste(frame, Resource("stage/node_states/complete_badge.png"), 706, 900);
            }
            else Paste(frame, Resource("stage/node_states/new_badge.png"), 755, 881);
            return frame;
        }
        var expert = Stage("hard3-1-mumu16416");
        var hard = Stage("hard2-complete-2-mumu16416");
        // 切关后标题暂时消失，按当前光圈、通关标记和预算决定能否略过。
        TestImageFactory.PasteColoredBlock(hard.Bgra, hard.Width, 1000, 120, 0, 0, 0, 0, 0);
        var three = Frame();
        Paste(three, Path.Combine(fixtures, "ApConsumption/ld-zz-preview-3.png"), 560, 205);
        var one = Frame();
        Paste(one, Path.Combine(fixtures, "ApConsumption/ld-zz-preview-1.png"), 560, 205);
        var result = Frame();
        Paste(result, Resource("stage/skip/skip_result.png"), 820, 30);
        var returned = Stage("hard2-complete-2-mumu16416");
        Draw(returned, new(1660, 627, 106, 44), "2/3", true);
        var adb = Replay(expert, hard, three, one, result, returned);
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        var matcher = new TemplateMatcher();
        using var auto = new AutomationService(adb, matcher, log, textOcr: ocr);
        using var nodes = new StageNodeRecognizer(adb, matcher, log, Resource("stage/node_states"),
            delay: (_, _) => Task.CompletedTask,
            numberRecognizer: new StageNodeRecognizerTests.RailNumbers((409, 703, 3), (600, 643, 4), (790, 703, 1)));
        var nav = new StageService(auto, new FakeStageWorkRecognizer(), log,
            new StageNavigationOptions { PageSettleMs = 0 }, nodeRecognizer: nodes);
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        var works = new HardStagesService(log).Load(Path.Combine(AppContext.BaseDirectory, "resources/common/hard_stages.json")).HardStages;
        var work = Assert.Single(works, w => w.Id == 21);
        var start = Assert.IsType<StageNodeRecognition>(nodes.RecognizeSelected(expert, work));
        Assert.Equal(new WorkStagePosition(WorkStageKind.Expert, 1, 21), start.Position);
        Assert.Equal(passed, start.HasPassed);
        var task = new SortieRequestService(auto, nav, CreateSkip(auto, log), layout, works, ocr, log);
        var order = new SortieOrder(Assert.IsType<SortieOffer>(DevelopmentRequestIndex.FindSortie("1420000200", 1)), 0);
        if (returnsToExpert)
        {
            // 选关已核对，但进入本批预算时又回到有余次的 EX，不能打开略过窗口。
            var initial = adb.ScreenshotProvider!();
            bool IsCurrent()
            {
                if (adb.Taps.Count == 1) adb.ScreenshotProvider = () => initial;
                return true;
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => task.RunAsync("replay", order, default, isRequestCurrent: IsCurrent));
            Assert.Equal((600, 668), Assert.Single(adb.Taps));
            return;
        }
        Assert.Equal(1, await task.RunAsync("replay", order, default));
        Assert.Equal(6, adb.Taps.Count);
        Assert.Equal((600, 668), adb.Taps[0]); // HARD 4
        Assert.Equal((1674, 710), adb.Taps[1]);
        Assert.Equal((630, 477), adb.Taps[2]); // 只补所需的 1 次
        Assert.Equal((1676, 988), adb.Taps[4]);
        Assert.True(adb.Taps[5].X < 220);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SortieRequest_F91DailyCapContinuesWithOnlyOneSkipOnPreviousStage(bool refreshed)
    {
        // 诊断里没有执行后的画面。用已有选关轨道、数字和略过夹具补全 BOSS 5 → NORMAL 4，
        // 第一批结算后将台座移至 X=220，短拖后才露出已通关的 4。
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var rail = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(fixtures, "StageNodes/normal3-1-mumu16416.png")));
        ScreenImage Stage(bool boss, bool edge = false)
        {
            var stage = Frame();
            Paste(stage, Path.Combine(fixtures, "ApConsumption/ld-zz-hard3-ready.png"), 0, 0);
            int dx = edge ? 383 : 0;
            for (int row = 0; row < rail.Height; row++)
            {
                int y = 980 - rail.Height + row;
                int offset = y * stage.Width * 4;
                Array.Clear(stage.Bgra, offset, rail.Width * 4);
                Buffer.BlockCopy(rail.Bgra, (row * rail.Width + dx) * 4, stage.Bgra, offset, (750 - dx) * 4);
            }
            void Digit(int x, int y, int sourceX, int sourceY)
            {
                for (int row = 0; row < 60; row++)
                    Buffer.BlockCopy(rail.Bgra, ((sourceY + row) * rail.Width + sourceX - 22) * 4,
                        stage.Bgra, ((y + row) * stage.Width + x - dx - 22) * 4, 44 * 4);
            }
            Digit(603, 698, boss ? 984 : 794, boss ? 298 : 238);
            Digit(413, 638, boss ? 794 : 603, boss ? 238 : 298);
            return stage;
        }
        var bossReady = Stage(true);
        var bossDone = Stage(true, edge: true);
        var revealed = Stage(true);
        foreach (var exhausted in new[] { bossDone, revealed })
        {
            for (int y = 627; y < 674; y++) Array.Clear(exhausted.Bgra, (1920 * y + 1660) * 4, 120 * 4);
            Paste(exhausted, Resource("stage/skip/count_limit.png"), 1590, 680);
        }
        var normal = Stage(false);
        var returned = Stage(false);
        Draw(returned, new(1660, 627, 106, 44), "2/3", true);
        var three = Frame();
        Paste(three, Path.Combine(fixtures, "ApConsumption/ld-zz-preview-3.png"), 560, 205);
        var one = Frame();
        Paste(one, Path.Combine(fixtures, "ApConsumption/ld-zz-preview-1.png"), 560, 205);
        var result = Frame();
        Paste(result, Resource("stage/skip/skip_result.png"), 820, 30);
        var adb = Replay(bossReady, three, result, bossDone, normal, three, one, result, returned);
        var original = adb.ScreenshotProvider!;
        var visible = ImageCodec.EncodePng(revealed.Bgra, 1920, 1080);
        adb.ScreenshotProvider = () => adb.Taps.Count == 3 && adb.Swipes.Count == 1 ? visible : original();
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        var matcher = new TemplateMatcher();
        using var auto = new AutomationService(adb, matcher, log, textOcr: ocr);
        using var nodes = new StageNodeRecognizer(adb, matcher, log, Resource("stage/node_states"), delay: (_, _) => Task.CompletedTask);
        var nav = new StageService(auto, new FakeStageWorkRecognizer(), log,
            new StageNavigationOptions { PageSettleMs = 0 }, nodeRecognizer: nodes);
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        var work = new HardStageEntry { Id = 7, NormalCount = 5, HardCount = 3, Screenshot = "logo_l_series_1620.webp" };
        var task = new SortieRequestService(auto, nav, CreateSkip(auto, log), layout, [work], ocr, log);
        var order = new SortieOrder(Assert.IsType<SortieOffer>(DevelopmentRequestIndex.FindSortie("1162000204", 4)), 0);
        Assert.Equal(refreshed ? 3 : 4, await task.RunAsync("replay", order, default,
            isRequestCurrent: () => !refreshed || adb.Taps.Count < 3));
        Assert.Equal(refreshed ? 4 : 9, adb.Taps.Count);
        Assert.Equal((1674, 710), adb.Taps[0]);
        Assert.Equal((1676, 988), adb.Taps[2]);
        Assert.True(adb.Taps.Last().X < 220);
        if (refreshed) Assert.Empty(adb.Swipes);
        else
        {
            Assert.Equal((180, 540, 420, 540, 650), Assert.Single(adb.Swipes));
            Assert.InRange(adb.Taps[3].X, 400, 425);
            Assert.Equal((1674, 710), adb.Taps[4]);
            Assert.Equal((630, 477), adb.Taps[5]);
            Assert.Equal((1676, 988), adb.Taps[7]);
        }
    }

    // 预览已显示不足时在原窗口减次；无法提前判明时关闭回复提示，在其下方继续。
    [Theory]
    [InlineData(23, false, false, false)]
    [InlineData(9, false, false, false)]
    [InlineData(20, true, false, false)]
    [InlineData(20, false, true, false)]
    [InlineData(23, false, false, true)]
    public async Task DailyHard_ConfirmsAffordableQuantityBeforeExecution(int ap, bool wrongPreview, bool recoveryFallback, bool returnedHome)
    {
        var stage = Frame();
        Paste(stage, Fixture("landed"), 0, 0);
        Draw(stage, new(1711, 31, 126, 32), $"{ap}/164", true);
        var original = Frame();
        Paste(original, Fixture("dialog"), 561, 206);
        var two = Frame();
        Paste(two, Fixture("two"), 561, 206);
        Draw(two, new(911, 590, 133, 47), ap.ToString(), false);
        // 从三位数切换到一位数时，游戏将红色箭头向右移动两个数字槽。
        using (var mat = Mat.FromPixelData(two.Height, two.Width, MatType.CV_8UC4, two.Bgra))
        {
            using var oldArrow = mat[new Rect(1347, 599, 19, 36)];
            using var glyph = oldArrow.Clone();
            using var cleared = mat[new Rect(1347, 596, 99, 40)];
            cleared.SetTo(Scalar.All(190));
            using var shifted = mat[new Rect(1391, 599, 19, 36)];
            glyph.CopyTo(shifted);
        }
        var balance = Math.Max(0, ap - 20);
        Draw(two, new(1412, 590, 34, 47), wrongPreview ? "9" : balance.ToString(), false);
        if (!recoveryFallback)
        {
            // 游戏的预览无法给出可用的正结余。
            Draw(original, new(1250, 592, 195, 44), "0", false);
        }
        var result = Frame();
        Paste(result, Resource("stage/skip/skip_result.png"), 820, 30);
        var returned = Frame();
        Paste(returned, Fixture("landed"), 0, 0);
        Paste(returned, Fixture("remaining_one"), 1674, 631);
        Draw(returned, new(1711, 31, 126, 32), $"{balance}/164", true);
        if (returnedHome)
        {
            returned = Frame();
            Paste(returned, Resource("home/home_screen_button_activated.png"), 20, 978);
        }
        var recovery = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Sortie/ap-recovery-ldplayer.png")));
        var adb = recoveryFallback ? Replay(stage, original, recovery, original, two, result, returned)
            : Replay(stage, original, two, result, returned);
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        var skip = CreateSkip(auto, log, new MainScreenDetector(adb, new TemplateMatcher(), log));
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        if (ap == 20)
        {
            var numbers = new StageSkipBudget(auto.GlobalScreens.TextOcr, auto.Resources);
            Assert.Equal(20, numbers.OriginalAp(two, default));
            Assert.Equal(wrongPreview ? 9 : 0, numbers.ProjectedAp(two, default));
        }
        var batch = await skip.SkipDailyHardAsync("replay", layout, default);
        Assert.Single(adb.Taps, tap => tap == (1674, 710));
        if (recoveryFallback) Assert.Equal((960, 994), adb.Taps[2]);
        if (ap < 10)
        {
            Assert.True(batch.IsApInsufficient, batch.Message);
            Assert.Equal(2, adb.Taps.Count);
        }
        else if (wrongPreview)
        {
            Assert.False(batch.Success);
            Assert.True(batch.DailyApBudgetUnreadable);
            var cancel = new SkipExecutionDialogRecognizer().Recognize(two, default)!.Cancel;
            Assert.Equal(new[] { (1674, 710), (759, 477), (cancel.CenterX, cancel.CenterY) }, adb.Taps);
        }
        else
        {
            Assert.True(batch.Success, batch.Message);
            Assert.Equal(2, batch.ExecutedCount);
            Assert.Equal(returnedHome, batch.SettledAtHome);
            if (returnedHome) Assert.Null(batch.RemainingAp);
            else Assert.Equal(balance, batch.RemainingAp);
            Assert.True(batch.IsApInsufficient);
            Assert.Equal(recoveryFallback ? 6 : 4, adb.Taps.Count);
            Assert.Equal((759, 477), adb.Taps[recoveryFallback ? 3 : 1]);
        }
    }

    private static void Paste(ScreenImage target, string file, int x, int y)
    {
        var crop = ImageCodec.DecodePng(File.ReadAllBytes(file));
        for (var row = 0; row < crop.Height; row++)
            Buffer.BlockCopy(crop.Bgra, row * crop.Width * 4, target.Bgra,
                ((y + row) * target.Width + x) * 4, crop.Width * 4);
    }

    private static void Draw(ScreenImage frame, Roi area, string digits, bool light)
    {
        using var mat = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Bgra);
        using var region = mat[new Rect(area.X, area.Y, area.Width, area.Height)];
        region.SetTo(light ? Scalar.All(25) : Scalar.All(190));
        if (digits == "0" && !light)
        {
            // 数字 0 使用游戏字体。HersheySimplex 的 0 与字母 O 几乎相同。
            var hud = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
                "Fixtures/ApConsumption/sortie_landed.png")));
            for (int y = 0; y < 27; y++)
                for (int x = 0; x < 20; x++)
                {
                    var ink = hud.Bgra[((698 + y) * hud.Width + 1436 + x) * 4 + 1];
                    var value = (byte)(190 - ink * 135 / 255);
                    region.Set(9 + y, 5 + x, new Vec4b(value, value, value, 255));
                }
            return;
        }
        int width = Cv2.GetTextSize(digits, HersheyFonts.HersheySimplex, .86, 2, out _).Width;
        Cv2.PutText(region, digits, new Point(Math.Max(1, area.Width - width - 5), area.Height - 5), HersheyFonts.HersheySimplex,
            .86, light ? Scalar.White : Scalar.Black, 2, LineTypes.AntiAlias);
    }
}
