using System.IO;
using OpenCvSharp;
using GGEA.App.Localization;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>事件专属导航只负责选关、确认次数与领取；消耗 AP 后交给共用 HARD 略过结算流程。</summary>
internal sealed class EventStagesService(AutomationService automation, string serial, LimitedEventDefinition? activity = null,
    DownloadDialogService? downloadDialog = null, bool allowDownload = false)
{
    private readonly Lazy<SelectStageTitleRecognizer> bossTitle = new(LimitedEventBossService.CreateBossTitleRecognizer);
    internal static SelectStageTitleRecognizer CreateStoryTitleRecognizer() => new(PathFor("story"));
    private readonly Lazy<SelectStageTitleRecognizer> storyTitle = new(CreateStoryTitleRecognizer);
    private readonly Lazy<TemplateImages> missionEntry = new(() => new(PathFor("mission_entry"), includeLowResolution: true));
    private readonly StageEntryButtonRecognizer compactMissionEntry = new();
    private static readonly Roi MissionEntryArea = new(1110, 820, 280, 118);
    internal static SelectStageTitleRecognizer CreateSupplyTitleRecognizer() =>
        new(ConfigService.Resources.TemplateCandidates(PathFor("medal_supply_title")).ToArray(), glyphsOnly: true);
    private readonly Lazy<SelectStageTitleRecognizer> supplyTitle = new(CreateSupplyTitleRecognizer);
    internal const string Directory = "stage/event/limited_time_event/";
    private static readonly Roi Header = new(190, 0, 470, 105), SkipArea = new(1505, 645, 345, 140),
        ClaimArea = new(1505, 821, 390, 150), DailyTabArea = new(896, 94, 165, 75), TotalTabArea = new(1492, 94, 162, 75);
    private sealed record Target(string Key, Roi Area, double Threshold, bool? BlueTab = null);
    private static Target E(string name, Roi area, double threshold = .92) => new(Directory + name, area, threshold);
    private static readonly Target Story = E("story", Header, .90), Stage = E("stage_title", Header, .90),
        Mission = E("event_mission_title", Header, .90), Back = new("stage/history_back", new(0, 0, 225, 112), .90),
        Complete = E("event_stage_complete", new(1290, 510, 155, 90), .97),
        Skip = new("stage/event/button_skip", SkipArea, .90), Limit = new("stage/skip/count_limit", SkipArea, .90),
        ApDialog = E("event_skip_ap", new(750, 135, 420, 110)),
        Daily = E("mission_daily_tab", DailyTabArea, RecognitionRegions.MaximumButtonThreshold) with { BlueTab = true }, Total = E("mission_total_tab", TotalTabArea, RecognitionRegions.MaximumButtonThreshold) with { BlueTab = true },
        TenFirstRow = E("mission_ten_row", new(850, 184, 215, 98)),
        TenSecondRow = E("mission_ten_row", new(850, 363, 215, 98)),
        Claim = new("mission/button_claim_all", ClaimArea, .89), Claimed = new("mission/button_claim_all_disabled", ClaimArea, RecognitionRegions.MaximumButtonThreshold);

    internal static string PathFor(string name) => ConfigService.ResolvePath($"resources/templates/{Directory}{name}.png");
    private Task<TemplateMatchResult?> Match(ScreenImage frame, Target target, CancellationToken ct)
    {
        if (target == Story && storyTitle.Value.Find(frame, target.Area, ct) is { } story)
            return Task.FromResult<TemplateMatchResult?>(story);
        if (target.Key == Directory + "boss") return Task.FromResult(bossTitle.Value.Find(frame, target.Area, ct));
        if (target.Key == Directory + "medal_supply_title" && supplyTitle.Value.Find(frame, target.Area, ct) is { } supply)
            return Task.FromResult<TemplateMatchResult?>(supply);
        // 灰度接近的每日/累计页签不能互相授权。文字命中前用同帧蓝色底纹核对激活态。
        if (target.BlueTab is bool selected)
        {
            int blue = 0;
            for (int y = 104; y < 118; y++)
            for (int x = target.Area.X + 18; x < target.Area.X + 48; x++)
            {
                int offset = (y * frame.Width + x) * 4;
                if (frame.Bgra[offset] - frame.Bgra[offset + 2] > 80) blue++;
            }
            if ((blue > 210) != selected) return Task.FromResult<TemplateMatchResult?>(null);
        }
        return automation.MatchImageAsync(frame, ConfigService.ResolvePath($"resources/templates/{target.Key}.png"),
            new WaitOptions { Roi = target.Area, Threshold = target.Threshold }, ct);
    }

    private sealed record Seen(Target Target, TemplateMatchResult Match);
    private async Task<Seen?> Observe(Target? page, Target[] choices, CancellationToken ct, int budget = GameTiming.RecognitionTimeoutMs)
    {
        return await StableObservation.FirstAsync<Seen>(async () =>
        {
            var frame = await automation.CaptureScreenAsync(serial, ct);
            if (page is null || await Match(frame, page, ct) is not null)
                foreach (var t in choices)
                    if (await Match(frame, t, ct) is { } hit) return new(t, hit);
            return null;
        }, budget, ct);
    }
    private async Task<Seen> Require(Target? page, CancellationToken ct, params Target[] choices) =>
        await Observe(page, choices, ct) ?? throw new InvalidOperationException($"事件关卡：未确认 {string.Join(" / ", choices.Select(t => t.Key))}。");
    private Task Tap(Seen seen, CancellationToken ct) => automation.TapAsync(serial, seen.Match.CenterX, seen.Match.CenterY, ct);
    private async Task Click(Target? page, Target t, CancellationToken ct) => await Tap(await Require(page, ct, t), ct);

    internal async Task<bool> EnterAsync(bool checkCompletion, CancellationToken ct)
    {
        var start = await Require(null, ct, Story, Stage);
        if (checkCompletion && start.Target == Stage)
        {
            await Click(Stage, Back, ct);
            start = await Require(null, ct, Story);
        }
        if (start.Target == Story)
        {
            if (checkCompletion && await Observe(Story, [Complete], ct, GameTiming.MinimumRecognitionWindowMs) is not null) return false;
            await automation.TapAsync(serial, 1240, 407, ct);
        }
        await WaitForEntryTitleAsync(Stage, ct);
        return true;
    }

    internal enum Destination { Stages, Boss, Supply, Story }

    /// <summary>先在已知路径上接续；只有不在活动路径时才交给通用主界面导航。</summary>
    internal async Task NavigateAsync(Destination destination, Func<CancellationToken, Task> openMenuFromElsewhere, CancellationToken ct, bool verifyActivity = false)
    {
        try
        {
            await NavigateFromCurrentPageAsync(destination, openMenuFromElsewhere, ct, verifyActivity);
        }
        catch (EntryContinuationTimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            automation.Log.Info("活动入场继续提示已处理，重新核对当前页面并恢复所选活动。");
            await NavigateFromCurrentPageAsync(destination, openMenuFromElsewhere, ct, verifyActivity: true);
        }
    }

    private sealed class EntryContinuationTimeoutException(string message) : InvalidOperationException(message);

    private async Task NavigateFromCurrentPageAsync(Destination destination, Func<CancellationToken, Task> openMenuFromElsewhere,
        CancellationToken ct, bool verifyActivity)
    {
        var boss = E("boss", Header, .90);
        var supply = E("medal_supply_title", Header, .90);
        var receipt = E("medal_reset_complete_title", new(817,175,310,115), .90);
        var pageTitle = RecognitionRegions.Resolve(RecognitionRegion.PageTitle, 1920, 1080);
        var menu = new Target("stage/title_stage", StageMenuEntryService.TitleRegion, .85);
        var list = new Target("stage/event/title_event", pageTitle, .85);
        var seen = await Observe(null, [receipt, Mission, Story, Stage, boss, supply, list, menu], ct, GameTiming.MinimumRecognitionWindowMs);
        var page = seen?.Target;
        // 多个活动共享页面标题。队列切换目标时，先在列表复核绑定的活动 LOGO。
        if ((verifyActivity || Activity.Phase is not null) && (page == Story || page == Stage || page == boss || page == supply || page == Mission))
        {
            if (page != Story) await Click(page, Back, ct);
            // 主界面活动横幅也能直达故事页，返回未必是事件列表。先用作品 Logo 核对活动身份。
            if (Activity.SharedEntryLogo is { } logo && Activity.Phase is { } phase)
            {
                await Require(null, ct, Story);
                var frame = await automation.CaptureScreenAsync(serial, ct);
                var identity = new FierceEnemyAssaultRecognizer(ConfigService.ResolvePath($"resources/templates/logo/{logo}.png"));
                if (await Match(frame, Story, ct) is not null &&
                    identity.Match(frame, new(55, 362, 572, 256), [(2d/3, 2d/3), (.65, .65)], ct) is not null)
                {
                    await SelectPhaseAsync(phase, ct);
                    return;
                }
            }
            await Click(Story, Back, ct);
            await OpenFromListAsync(ct);
            return;
        }
        if (page == Story || (destination == Destination.Stages && page == Stage) ||
            (destination == Destination.Boss && page == boss) ||
            (destination == Destination.Supply && (page == supply || page == receipt))) return;
        if (page == Mission || page == Stage || page == boss || page == supply)
        {
            await Click(page, Back, ct);
            await Require(null, ct, Story);
            return;
        }
        if (page == list) { await OpenFromListAsync(ct); return; }
        if (page != menu) await openMenuFromElsewhere(ct);
        await OpenFromMenuAsync(ct);
    }

    internal async Task OpenFromMenuAsync(CancellationToken ct)
    {
        await FierceEnemyAssaultService.OpenEventListAsync(automation, serial, ct);
        await OpenFromListAsync(ct);
    }

    private async Task OpenFromListAsync(CancellationToken ct)
    {
        var selected = new FierceEnemyAssaultRecognizer(ConfigService.ResolvePath($"resources/templates/logo/{Activity.SharedEntryLogo ?? Activity.Screenshot}.png"));
        bool separateBanner = Activity.SharedEntryLogo is null && Activity.PosterLogo is not null;
        var poster = Activity.PosterLogo is { } logo
            ? new FierceEnemyAssaultRecognizer(ConfigService.ResolvePath($"resources/templates/logo/{logo}.png")) : selected;
        var options = new WaitOptions { Region = RecognitionRegion.PageTitle, Threshold = .85,
            TimeoutMs = GameTiming.RecognitionTimeoutMs, AllowGlobalContinuation = false };
        if (!await FierceEnemyAssaultService.WaitEventListAsync(automation, serial,
            ConfigService.ResolvePath(FierceEnemyAssaultService.TitleTemplate), options, ct))
            throw new InvalidOperationException("未确认事件列表标题。");
        if (!await FierceEnemyAssaultService.SelectEventBannerAsync(automation, serial,
            ConfigService.ResolvePath(FierceEnemyAssaultService.TitleTemplate), options,
            (frame, token) => Task.Run(() => separateBanner ? selected.MatchPhaseBanner(frame, token) : selected.MatchStoryBanner(frame, token), token), ct))
            throw new InvalidOperationException("事件列表未确认当前活动横幅。");
        if (!await FierceEnemyAssaultEntryService.EnterSelectedAsync(automation, serial,
            options with { Region = null, Roi = FierceEnemyAssaultEntryService.ButtonRegion },
            (screen, token) => Task.Run(() => (!separateBanner || selected.IsPhaseBannerSelected(screen, token)) && poster.Match(screen, new(730, 220, 660, 410), [(1,1), (.99,.99), (1.01,1.01)], token) is not null, token), ct))
            throw new InvalidOperationException("未确认当前故事事件的前往按钮。");
        await WaitForEntryTitleAsync(Story, ct);
        if (Activity.Phase is { } phase) await SelectPhaseAsync(phase, ct);
    }

    // 标题下方的期别表示选中状态。两个按钮始终可见，不能用按钮文字判断当前期别。
    private static Target PhaseLabel(string phase) => E($"phase_{phase}_label", new(292, 602, 104, 59), .90);
    internal RecognitionEvidence? EntryEvidence { get; init; }

    // 战斗列表的期别在左下角，比故事页小一成。只用它和挑战卡片确认可以返回，不能据此进入使命或出击。
    private async Task<TemplateMatchResult?> FindBattleListBackAsync(ScreenImage frame,
        FierceEnemyAssaultRecognizer phaseLabel, CancellationToken ct)
    {
        if (phaseLabel.Match(frame, new(269, 900, 104, 59), [(.9, .9)], ct) is null) return null;
        var challenge = await automation.MatchImageAsync(frame,
            ConfigService.ResolvePath(FierceEnemyProgressRecognizer.ChallengeTemplate),
            new WaitOptions { Roi = new(1510, 326, 354, 150), Threshold = .90 }, ct);
        return challenge is null ? null : await Match(frame, Back, ct);
    }

    // 将确认期别的原帧交给入口核对锁标。切换有独立预算，不能消耗外层窗口后再要求一次轮询。
    internal async Task<ScreenImage> ConfirmEntryPhaseAsync(ScreenImage frame, CancellationToken ct)
    {
        if (activity?.Phase is not { } phase) return frame;
        return await SelectPhaseAsync(phase, ct, frame);
    }

    internal async Task<ScreenImage> SelectPhaseAsync(string phase, CancellationToken ct, ScreenImage? initial = null)
    {
        var wanted = PhaseLabel(phase);
        var otherPhase = phase == "first" ? "second" : "first";
        var other = PhaseLabel(otherPhase);
        int x = phase == "first" ? 207 : 498;
        var button = E($"phase_{phase}_button", new(x - 53, 844, 106, 60), .90);
        var attempts = 0;
        FierceEnemyAssaultRecognizer? battleLabel = null;
        bool backSent = false, awaitingStory = false;
        var name = phase == "first" ? L.Text("前半") : L.Text("后半");
        var lastObservation = L.Text("未识别到期别");
        ScreenImage? last = null;
        var deadline = automation.ActiveTickCount + GameTiming.ReceiptWindow(GameTiming.RecognitionTimeoutMs);
        long retryAt = 0;
        do
        {
            // 以取帧开始时间为准，避免把切页等待期内截取、处理较慢的旧帧用于补点。
            var capturedAt = automation.ActiveTickCount;
            var png = initial is null ? await automation.ScreenshotAsync(serial, ct)
                : ImageCodec.EncodePng(initial.Bgra, initial.Width, initial.Height);
            var frame = last = initial ?? ImageCodec.DecodePng(png);
            initial = null;
            // 提示可叠在期别标签前，点击或冷却时都不得沿用被遮挡的入口。
            if (await automation.GlobalScreens.HandleContinuationAsync(serial, png, ct, allowSkip: false,
                tapRegion: RecognitionRegion.ProgressTapToNext) != GlobalScreenResult.None)
            {
                lastObservation = L.Text("继续提示遮挡");
                continue;
            }
            // 返回后的旧帧不能再次触发返回。故事事件标题只在重新入场时确认，期别可以稍后才出现。
            if (awaitingStory)
            {
                if (await Match(frame, Story, ct) is null)
                {
                    lastObservation = L.Text("尚未确认返回故事事件页");
                    continue;
                }
                awaitingStory = false;
            }
            if (await Match(frame, wanted, ct) is not null)
            {
                if (attempts > 0) automation.Log.Info($"已切换并确认故事事件期别：{name}。");
                return frame;
            }
            if (await Match(frame, other, ct) is null)
            {
                lastObservation = L.Text("未识别到期别");
                if (attempts == 0 || backSent) continue;
                battleLabel ??= new(PathFor($"phase_{phase}_label"));
                if (await FindBattleListBackAsync(frame, battleLabel, ct) is not { } back) continue;
                await automation.TapAsync(serial, back.CenterX, back.CenterY, ct);
                backSent = awaitingStory = true;
                // 切期即将超时时也要给返回留出观察时间，不重置已用的切期次数。
                deadline = automation.ActiveTickCount + GameTiming.RecognitionTimeoutMs;
                lastObservation = L.Text("尚未确认返回故事事件页");
                automation.Log.Info(L.Text("切换期别后进入战斗列表，已点击返回，等待重新核对故事事件期别。"));
                continue;
            }
            lastObservation = L.Text("原期别仍选中");
            if (attempts >= 2 || capturedAt < retryAt) continue;
            if (await Match(frame, button, ct) is null)
            {
                lastObservation = L.Text("未识别到目标切换按钮");
                continue;
            }
            // 切期不消耗资源。首次点击后先留足切页时间，再给动画遮挡后的新帧一次重新定位机会。
            await automation.TapAsync(serial, x, 801, ct);
            attempts++;
            retryAt = automation.ActiveTickCount + GameTiming.RecognitionTimeoutMs;
            deadline = retryAt + (attempts == 1 ? GameTiming.MinimumRecognitionWindowMs : 0);
        } while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct, automation.ActiveTickCount));
        var step = awaitingStory ? L.Text("等待返回故事事件页") :
            attempts == 0 ? L.Text("查找期别和切换按钮") : L.Text("等待切换结果");
        await (EntryEvidence ?? automation.RecognitionEvidence).SaveContextAsync("limited-event-phase", serial, last,
            new { phase, switched = attempts > 0, attempts, backSent, step, lastObservation });
        throw new InvalidOperationException(L.Format($"未确认故事事件的期别或切换按钮。目标{name}，{step}，已发送切换 {attempts} 次。最后画面：{lastObservation}。"));
    }

    // 首次进入可能连续发放机体。奖励动作只推进演出，确认标题才算完成导航。
    private async Task WaitForEntryTitleAsync(Target title, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + GameTiming.RecognitionTimeoutMs;
        var limit = deadline + 120_000;
        var capacity = new DownloadCapacityWatch(automation, automation.Log);
        var downloading = false;
        var downloadDialogCleared = false;
        TemplateMatchResult? seenDownload = null;
        bool continued = false;
        ScreenImage? last = null;
        int pollInterval;
        do
        {
            pollInterval = GameTiming.ConfirmationIntervalMs;
            var png = await automation.ScreenshotAsync(serial, ct);
            var screen = last = ImageCodec.DecodePng(png);
            // 下载窗口可透出后台的关卡标题，先处理弹窗，再识别目标页。
            if (title == Stage && downloadDialog is not null)
            {
                await capacity.CheckAsync(serial, screen, ct);
                var buttons = downloadDialog.RecognizeForNavigation(screen);
                // 两个按钮流光可能交替出现。已确认过下载弹窗后，右侧按钮漏识别不能放行背景标题。
                seenDownload ??= buttons.Download;
                var cancel = buttons.Cancel;
                if (seenDownload is not null && buttons.Download is null &&
                    downloadDialog.Recognize(screen).Cancel is { } left && left.X + left.Width <= seenDownload.X)
                    cancel = left;
                if (seenDownload is not null && !allowDownload)
                {
                    if (cancel is null) continue;
                    await automation.TapAsync(serial, cancel.CenterX, cancel.CenterY, ct);
                    throw new InvalidOperationException(L.Text("未允许下载游戏数据，已停止进入事件关卡。"));
                }
                if (buttons.Download is { } button)
                {
                    downloadDialogCleared = false;
                    if (!downloading)
                    {
                        await automation.TapAsync(serial, button.CenterX, button.CenterY, ct);
                        downloading = true;
                        capacity.Start();
                        deadline = Environment.TickCount64 + 600_000;
                        automation.Log.Info(L.Text("事件关卡已点击下载，最多等待十分钟确认关卡列表。"));
                    }
                    pollInterval = GameTiming.RecognitionIntervalMs;
                    continue;
                }
                if (downloading)
                {
                    // 标题在下载弹窗后方已可见，须用新帧复核弹窗确实消失，淡出期间不重复点下载。
                    var wasClear = downloadDialogCleared;
                    downloadDialogCleared = cancel is null;
                    if (!wasClear || !downloadDialogCleared) continue;
                }
            }
            var continuation = await automation.GlobalScreens.HandleContinuationAsync(serial, png, ct,
                allowSkip: false, tapRegion: RecognitionRegion.ProgressTapToNext);
            if (continuation == GlobalScreenResult.ActionSent)
            {
                continued = true;
                if (!downloading) deadline = Math.Min(limit, Environment.TickCount64 + GameTiming.RecognitionTimeoutMs);
            }
            if (continuation == GlobalScreenResult.None && await Match(screen, title, ct) is not null) return;
        } while (await GameTiming.WaitForNextObservationAsync(deadline, pollInterval, ct));
        var reason = $"活动入场：等待 {title.Key} 超时，未确认已进入目标页。";
        await automation.RecognitionEvidence.SaveContextAsync("limited-event-entry-timeout", serial, last,
            new { target = title.Key, continued, downloading, waitingCancel = !allowDownload && seenDownload is not null });
        if (downloading) throw new InvalidOperationException(L.Text("事件关卡下载后等待关卡列表超过十分钟，已停止。"));
        if (continued && title == Story) throw new EntryContinuationTimeoutException(reason);
        throw new InvalidOperationException(reason);
    }

    internal Task ReturnFromBossAsync(CancellationToken ct) => ReturnToStoryAsync(E("boss", Header, .90), ct);

    internal async Task ConfigureHardQuantityAsync(CancellationToken ct)
    {
        const string arrow = "develop/button/set_max_button";
        var area = new Roi(1190, 310, 230, 175);
        var ready = new Target(arrow + "_disabled", area, RecognitionRegions.MaximumButtonThreshold);
        var maximum = new Target(arrow, area, .90);
        bool entered = false, maxSent = false;
        var deadline = automation.ActiveTickCount + GameTiming.RecognitionTimeoutMs;
        ScreenImage frame;
        do
        {
            frame = await automation.CaptureScreenAsync(serial, ct);
            if (!entered) entered = await Match(frame, ApDialog, ct) is not null;
            if (!entered) continue;
            if (await Match(frame, ready, ct) is not null) return;
            if (maxSent || await Match(frame, maximum, ct) is not { } hit) continue;
            await automation.TapAsync(serial, hit.CenterX, hit.CenterY, ct);
            maxSent = true;
            deadline = automation.ActiveTickCount + GameTiming.RecognitionTimeoutMs;
        } while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct, automation.ActiveTickCount));

        await (EntryEvidence ?? automation.RecognitionEvidence).SaveContextAsync("limited-hard-quantity", serial, frame,
            new { entered, maxSent });
        var message = L.Text("未确认 HARD 关卡的最大略过次数，已停止执行。");
        if (entered && await Match(frame, ApDialog, ct) is not null)
            await CancelPendingSkipAsync(frame, message, ct, hard: true);
        throw new InvalidOperationException(message);
    }

    private int? ReadQuantity(ScreenImage frame, CancellationToken ct)
    {
        var text = NumericOcr.Read(automation.GlobalScreens.TextOcr, frame, new(913, 330, 130, 102),
            true, NumericFormat.Integer, ct);
        return int.TryParse(text, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out int count) && count > 0 ? count : null;
    }

    // 只授权整批补齐。游戏可能记住上次预选，先调到 1，每次加一后都以新帧中的次数决定下一步。
    internal async Task ConfigureNormalQuantityAsync(int quantity, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(quantity, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(quantity, 10);
        var minimum = new Target("develop/button/set_min_button", new(533, 310, 210, 165), RecognitionRegions.MaximumButtonThreshold);
        var atMinimum = minimum with { Key = minimum.Key + "_disabled" };
        var one = E("event_skip_one", new(922, 329, 101, 115), .98);
        var plus = new Target("develop/button/increment_button", new(1070, 310, 160, 175), RecognitionRegions.MaximumButtonThreshold);
        var atLimit = plus with { Key = plus.Key + "_disabled" };
        bool entered = false, resetSent = false, minimumConfirmed = false;
        int expected = 1;
        var deadline = automation.ActiveTickCount + GameTiming.RecognitionTimeoutMs;
        ScreenImage frame;
        do
        {
            frame = await automation.CaptureScreenAsync(serial, ct);
            if (!entered) entered = await Match(frame, ApDialog, ct) is not null;
            if (!entered) continue;
            if (!minimumConfirmed)
            {
                minimumConfirmed = await Match(frame, atMinimum, ct) is not null;
                if (!minimumConfirmed)
                {
                    if (!resetSent && await Match(frame, minimum, ct) is { } reset)
                    {
                        await automation.TapAsync(serial, reset.CenterX, reset.CenterY, ct);
                        resetSent = true;
                        deadline = automation.ActiveTickCount + GameTiming.RecognitionTimeoutMs;
                    }
                    continue;
                }
            }
            if (expected == 1 ? await Match(frame, one, ct) is null : ReadQuantity(frame, ct) != expected) continue;
            // 恰好选到目标时加号也会变灰，仍由执行前的数量复核决定是否提交。
            if (expected == quantity) return;
            if (await Match(frame, atLimit, ct) is not null)
            {
                var reason = L.Format($"普通末关需略过 {quantity} 次，当前最多可选 {expected} 次，本批未执行。");
                await CancelPendingSkipAsync(frame, reason, ct);
                throw new InvalidOperationException(reason);
            }
            if (await Match(frame, plus, ct) is not { } increment) continue;
            await automation.TapAsync(serial, increment.CenterX, increment.CenterY, ct);
            expected++;
            deadline = automation.ActiveTickCount + GameTiming.RecognitionTimeoutMs;
        } while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct, automation.ActiveTickCount));

        await (EntryEvidence ?? automation.RecognitionEvidence).SaveContextAsync("limited-normal-quantity", serial, frame,
            new { quantity, expected, entered, resetSent, minimumConfirmed, selected = entered ? ReadQuantity(frame, ct) : null });
        var message = L.Text("未确认普通关略过次数，已停止执行。");
        if (entered && await Match(frame, ApDialog, ct) is not null) await CancelPendingSkipAsync(frame, message, ct);
        throw new InvalidOperationException(message);
    }

    // 只处理执行前的活动略过窗口。取消后等待关卡重新出现，不能把尚未关闭的弹窗交给主页导航。
    private async Task CancelPendingSkipAsync(ScreenImage frame, string reason, CancellationToken ct, bool hard = false)
    {
        var dialog = new SkipExecutionDialogRecognizer(eventLayout: true);
        var deadline = automation.ActiveTickCount + GameTiming.RecognitionTimeoutMs;
        bool cancelSent = false, dialogConfirmed = true;
        do
        {
            if (!cancelSent && dialogConfirmed && dialog.FindCancel(frame, ct) is { } cancel)
            {
                await automation.TapAsync(serial, cancel.CenterX, cancel.CenterY, ct);
                cancelSent = true;
                deadline = automation.ActiveTickCount + GameTiming.RecognitionTimeoutMs;
            }
            if (!await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct, automation.ActiveTickCount)) break;
            frame = await automation.CaptureScreenAsync(serial, ct);
            dialogConfirmed = await Match(frame, ApDialog, ct) is not null;
            if (!dialogConfirmed && await Match(frame, Stage, ct) is not null) return;
        } while (true);
        await (EntryEvidence ?? automation.RecognitionEvidence).SaveContextAsync(
            hard ? "limited-hard-cancel" : "limited-normal-cancel", serial, frame, new { reason, cancelSent });
        throw new InvalidOperationException(L.Format($"{reason}未确认已返回事件关卡页。"));
    }

    // 从已确认的关卡或 BOSS 列表返回；仅当新帧仍在原页时补点一次。
    private async Task ReturnToStoryAsync(Target origin, CancellationToken ct)
    {
        await Click(origin, Back, ct);
        ScreenImage? last = null;
        bool retried = false;
        var retryAt = Environment.TickCount64 + GameTiming.MinimumRecognitionWindowMs;
        var story = await StableObservation.FirstAsync<TemplateMatchResult>(async () =>
        {
            var frame = last = await automation.CaptureScreenAsync(serial, ct);
            if (await Match(frame, Story, ct) is { } reached) return reached;
            if (!retried && Environment.TickCount64 >= retryAt && await Match(frame, origin, ct) is not null
                && await Match(frame, Back, ct) is { } back)
            {
                retried = true;
                await automation.TapAsync(serial, back.CenterX, back.CenterY, ct);
            }
            return null;
        }, GameTiming.RecognitionTimeoutMs, ct);
        if (story is not null) return;
        if (last is not null)
            await automation.RecognitionEvidence.SaveContextAsync(origin == Stage ? "limited-hard-return" : "limited-boss-return", serial, last,
                new { activity = Activity.Screenshot, retried });
        throw new InvalidOperationException(origin == Stage ? "活动 HARD 关卡收尾时未确认返回故事事件页面。" : L.Text("活动 BOSS 收尾时未确认返回故事事件页面。"));
    }

    private async Task OpenMission(CancellationToken ct)
    {
        await Click(Stage, Back, ct);
        await OpenMissionFromStory(ct);
    }

    private async Task OpenMissionFromStory(CancellationToken ct, bool storyConfirmed = false)
    {
        var deadline = automation.ActiveTickCount + GameTiming.RecognitionTimeoutMs;
        var matcher = new TemplateMatcher();
        ScreenImage last;
        do
        {
            last = await automation.CaptureScreenAsync(serial, ct);
            // 只在本次进入故事页时确认标题。入口随后才绘制时，海报光效可能已遮住标题。
            if (!storyConfirmed) storyConfirmed = await Match(last, Story, ct) is not null;
            if (!storyConfirmed) continue;
            // 分期故事页的“使命”字形略小。原图和 720p 候选均落空时，在同帧原区域核对 98% 字形和完整底纹。
            var entry = await Task.Run(() =>
                missionEntry.Value.Match(matcher, last, RecognitionRegions.MaximumButtonThreshold, MissionEntryArea, ct)
                ?? compactMissionEntry.Match(last, PathFor("mission_entry"), MissionEntryArea,
                    RecognitionRegions.MaximumButtonThreshold, ct, templateScale: .98), ct);
            if (entry is null) continue;
            await automation.TapAsync(serial, entry.CenterX, entry.CenterY, ct);
            await SelectTab(Daily, E("mission_daily_inactive", DailyTabArea, RecognitionRegions.MaximumButtonThreshold) with { BlueTab = false }, ct);
            return;
        } while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct, automation.ActiveTickCount));

        var step = storyConfirmed ? "mission_entry" : "story";
        await (EntryEvidence ?? automation.RecognitionEvidence).SaveContextAsync("limited-event-mission-entry", serial, last,
            new { activity = activity?.Id, phase = activity?.Phase, step, storyConfirmed,
                area = storyConfirmed ? MissionEntryArea : Header,
                threshold = storyConfirmed ? RecognitionRegions.MaximumButtonThreshold : Story.Threshold });
        throw new InvalidOperationException(storyConfirmed
            ? L.Text("已确认故事事件页，但未找到活动使命入口。")
            : L.Text("未确认故事事件页，未点击活动使命入口。"));
    }
    private async Task SelectTab(Target active, Target inactive, CancellationToken ct)
    {
        var tab = await Require(Mission, ct, active, inactive);
        if (tab.Target == inactive) await Tap(tab, ct);
        await Require(Mission, ct, active);
    }
    private async Task ClaimTab(Target tab, CancellationToken ct)
    {
        await Require(Mission, ct, tab);
        var receipt = E("mission_receipt", new(790, 33, 350, 115));
        var ok = new Target("dialog/button_ok", new(720, 905, 480, 175), .88);
        var service = new MissionRewardService(automation, automation.Log);
        await service.ClaimPageAsync(serial, ClaimArea, ok.Area, ConfigService.ResolvePath($"resources/templates/{Claim.Key}.png"),
            ConfigService.ResolvePath($"resources/templates/{Claimed.Key}.png"), ConfigService.ResolvePath($"resources/templates/{ok.Key}.png"),
            0, GameTiming.RecognitionTimeoutMs, Claim.Threshold, ct, async () =>
            {
                var seen = await Require(tab, ct, Claimed, Claim);
                return (seen.Target == Claimed, seen.Match);
            }, async () => (await Require(receipt, ct, ok)).Match);
        await Require(tab, ct, Claimed);
    }

    // 进度条每格对应一次；只接受连续蓝段后接连续空段的十格，未知颜色不能当作零。
    private static int? ReadStepBar(ScreenImage frame, int startX, int centerY, int steps)
    {
        int filled = 0;
        bool emptySeen = false;
        for (int step = 0; step < steps; step++)
        {
            int x = startX + step * (230 / steps);
            bool? sample = null;
            for (int y = centerY - 2; y <= centerY + 2; y += 2)
            {
                int offset = (frame.Width * y + x) * 4;
                var blue = frame.Bgra[offset];
                var green = frame.Bgra[offset + 1];
                var red = frame.Bgra[offset + 2];
                bool active = blue >= 225 && green is >= 145 and <= 205 && red is >= 85 and <= 150;
                bool empty = blue is >= 60 and <= 90 && green is >= 47 and <= 72 && red is >= 32 and <= 57;
                if ((!active && !empty) || (sample.HasValue && sample != active)) return null;
                sample = active;
            }
            if (sample == false) emptySeen = true;
            else if (emptySeen) return null;
            else filled++;
        }
        return filled;
    }

    private sealed record MissionProgress(int Count);

    // 已完成的每日使命会换行。先确认唯一的十次使命标题，再以该标题为锚点读取同一行。
    internal async Task<int?> ReadDailyTenCountAsync(ScreenImage frame, CancellationToken ct)
    {
        if (await Match(frame, Daily, ct) is null) return null;
        if (Activity.DailyRewardSet is { } rewards)
            return ReadRewardProgress(frame, rewards, 10, ct);
        var first = await Match(frame, TenFirstRow, ct);
        var second = await Match(frame, TenSecondRow, ct);
        if ((first is null) == (second is null)) return null;
        var title = (first ?? second)!.Region;
        var completed = E("mission_daily_complete", new(title.X + 207, title.Y + 78, 147, 71), .982);
        if (await Match(frame, completed, ct) is not null) return 10;
        return ReadStepBar(frame, title.X + 175, title.Y + 142, 10);
    }

    private readonly Dictionary<string, ScreenImage> rewardIcons = new();
    private sealed record RewardRow(double Score, int BarY, bool InView, int? Count);

    // 红、紫两期的奖励形状和数量相同，保留彩色纹理；领取状态和任务排序不参与定位。
    internal int? ReadRewardProgress(ScreenImage frame, string rewards, int steps, CancellationToken ct)
        => InspectRewardRow(frame, rewards, steps, ct).Count;

    private RewardRow InspectRewardRow(ScreenImage frame, string rewards, int steps, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string name = $"{rewards}_reward_{(steps == 1 ? 25 : 300)}";
        if (!rewardIcons.TryGetValue(name, out var icon))
            rewardIcons[name] = icon = ImageCodec.DecodePng(File.ReadAllBytes(PathFor(name)));
        var area = new Rect(729, 182, 128, 674);
        using var full = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Bgra);
        using var column = new Mat(full, area);
        using var pattern = Mat.FromPixelData(icon.Height, icon.Width, MatType.CV_8UC4, icon.Bgra);
        using var scores = new Mat();
        Cv2.MatchTemplate(column, pattern, scores, TemplateMatchModes.CCoeffNormed);
        scores.MinMaxLoc(out _, out double score, out _, out var point);
        const double threshold = .97;
        int barY = area.Y + point.Y + 112;
        // 720p 放大后勋章和票券边缘会变软。只在原候选位置复核彩色纹理，避免把另一期同数量的奖励当成本期。
        using var candidate = new Mat(column, new Rect(point.X, point.Y, icon.Width, icon.Height));
        bool inView = barY + 2 < area.Bottom &&
            (score >= threshold || TemplateMatcher.MatchesFixedTexture(candidate, pattern, threshold));
        return new(score, barY, inView, inView ? ReadStepBar(frame, area.X + point.X + 314, barY, steps) : null);
    }

    internal async Task<int?> ReadMissionProgressAsync(CancellationToken ct, int steps = 10)
    {
        int scrolls = 0;
        var activity = Activity;
        ScreenImage? last = null;
        RewardRow? row = null;
        int? partial = null;
        bool daily = false;
        var allowScrollAt = Environment.TickCount64 + 3 * GameTiming.ConfirmationIntervalMs;
        var result = await StableObservation.FirstAsync<MissionProgress>(async () =>
        {
            var frame = last = await automation.CaptureScreenAsync(serial, ct);
            if (activity.DailyRewardSet is not { } rewards)
                return await ReadDailyTenCountAsync(frame, ct) is int legacy ? new(legacy) : null;
            // 页签扫光不能遮掉刚出现的奖励行。已经确认每日页后，只有切到累计页才撤销进度证据。
            if (!daily) daily = await Match(frame, Daily, ct) is not null;
            else if (await Match(frame, Total, ct) is not null)
            {
                daily = false;
                partial = null;
            }
            row = daily ? InspectRewardRow(frame, rewards, steps, ct) : null;
            if (row is null) return null;
            if (row.Count is int count)
            {
                // 未满的十次进度决定补刷消耗。复读该期同一奖励行的数字，避免刚结算时旧进度授权多刷。
                if (steps != 10 || count == steps || partial == count) return new(count);
                partial = count;
                return null;
            }
            // 图标已在可见区域而进度条尚未绘制时留在原处。滚动后先等列表重绘，不能用旧帧反向滑回。
            if (!row.InView && scrolls < 2 && Environment.TickCount64 >= allowScrollAt &&
                await Match(frame, Daily, ct) is not null)
            {
                await automation.SwipeAsync(serial, 1240, scrolls == 0 ? 775 : 355, 1240, scrolls == 0 ? 355 : 775, 500, ct);
                scrolls++;
                allowScrollAt = Environment.TickCount64 + GameTiming.MinimumRecognitionWindowMs;
                partial = null;
            }
            return null;
        }, GameTiming.ReceiptWindow(GameTiming.RecognitionTimeoutMs), ct);
        if (result is null)
        {
            if (last is not null)
                await automation.RecognitionEvidence.SaveContextAsync($"limited-daily-row-{steps}", serial, last,
                    new { activity.Id, activity.Phase, activity.DailyRewardSet, steps, daily, scrolls, row, partial });
            automation.Log.Warn($"{activity.Work} 每日使命 {steps} 次奖励行未确认，已滚动 {scrolls} 次，最后匹配度 {row?.Score:P1}。");
            return null;
        }
        automation.Log.Info($"{activity.Work} 每日使命进度 {result.Count}/{steps}。");
        return result.Count;
    }

    // 两期使命共用同一列表，勋章和券分别核对，未读出的进度不能作为已完成。
    internal async Task<(int Once, int Ten)> ReadPhaseDailyFromStoryAsync(CancellationToken ct)
    {
        await OpenMissionFromStory(ct);
        int? once = await ReadMissionProgressAsync(ct, 1);
        int? ten = await ReadMissionProgressAsync(ct);
        await FinishMissionAsync(false, ct);
        if (once is null || ten is null)
            throw new InvalidOperationException($"{Activity.Work}：未确认每日使命奖励行。");
        return (once.Value, ten.Value);
    }

    internal bool HasSelectedActivity => activity is not null;
    private LimitedEventDefinition Activity => activity ?? LimitedEventDefinition.Load().First();

    internal static UiLayout CreateTrackLayout(UiLayout layout)
    {
        // 与主线共用五槽位规划；活动轨道整体上移，第一槽位（普通末关）靠近左边缘。
        var slots = new[] { (30, 458), (220, 394), (410, 458), (600, 394), (790, 458) };
        var anchors = layout.Anchors.ToDictionary(a => a.Name);
        for (int i = 0; i < slots.Length; i++)
        {
            string key = $"stageSlot{i + 1}";
            anchors[key] = new UiAnchor { Name = key, X = slots[i].Item1 - 10, Y = slots[i].Item2 - 10, Width = 20, Height = 20 };
        }
        anchors["stageTitle"] = new UiAnchor { Name = "stageTitle", X = 1120, Y = 90, Width = 700, Height = 78 };
        anchors["skipDialogCancel"] = new UiAnchor { Name = "skipDialogCancel", X = 590, Y = 935, Width = 360, Height = 115 };
        return new UiLayout { ScreenWidth = layout.ScreenWidth, ScreenHeight = layout.ScreenHeight, Anchors = anchors.Values.ToList() };
    }

    internal async Task<string> DailyForEventAsync(StageSkipService settlement,
        UiLayout layout, StageService navigation, CancellationToken ct, bool claimRewards, Func<CancellationToken, Task>? afterHard)
    {
        var selected = Activity;
        if (selected.SharedEntryLogo is null)
            return await DailyAsync(settlement, layout, navigation, ct, claimRewards, afterHard);

        var progress = await ReadPhaseDailyFromStoryAsync(ct);
        if (progress.Ten < 10)
        {
            await SelectPhaseAsync(selected.Phase!, ct);
            await DailyAsync(settlement, layout, navigation, ct, claimRewards: false);
            progress = await ReadPhaseDailyFromStoryAsync(ct);
        }
        string summary = $"{selected.Work} {progress.Once}/1、{progress.Ten}/10";
        if (progress != (1, 10)) throw new InvalidOperationException(summary);
        await SelectPhaseAsync(selected.Phase!, ct);
        if (afterHard is not null) await afterHard(ct);
        if (claimRewards) await ClaimFromStoryAsync(ct);
        return summary;
    }

    internal async Task<string> DailyAsync(StageSkipService settlement, UiLayout layout, StageService navigation,
        CancellationToken ct, bool claimRewards = true, Func<CancellationToken, Task>? afterHard = null)
    {
        var current = Activity;
        var work = current.CreateWork();
        var eventLayout = CreateTrackLayout(layout);
        int? progress = null;
        if (afterHard is null)
        {
            var start = await Require(null, ct, Story, Stage);
            if (start.Target == Stage) await OpenMission(ct); else await OpenMissionFromStory(ct, storyConfirmed: true);
            progress = await ReadMissionProgressAsync(ct) ?? throw new InvalidOperationException("未能确认每日十次使命进度，已保留 AP。");
            if (progress < 10) await Click(Mission, Back, ct);
        }
        if (progress != 10)
        {
            await EnterAsync(false, ct);
            var track = await automation.CaptureScreenAsync(serial, ct);
            if (navigation.FindUnclearedNormal(track, work, ct) is { } next)
            {
                var message = L.Format($"活动 NORMAL {next.Position.Number} 尚未通关，HARD 关卡未开放，本轮跳过关卡略过。");
                automation.Log.Info(message);
                await Click(Stage, Back, ct);
                await Require(null, ct, Story);
                if (afterHard is not null) await afterHard(ct);
                if (claimRewards) await ClaimFromStoryAsync(ct);
                return message;
            }
            bool noAp = false;
            foreach (int hard in current.SkippableHardStages())
            {
                if (HardUnavailable(hard == 1 ? track : await automation.CaptureScreenAsync(serial, ct), hard)) break;
                var selected = await navigation.SelectHardStageAsync(serial, eventLayout, [work], work.Id, hard, ct);
                if (selected.Failure == StageNavigationFailure.TitleNotRecognized &&
                    await Observe(null, [Stage], ct) is not null)
                {
                    if (HardUnavailable(await automation.CaptureScreenAsync(serial, ct), hard)) break;
                    automation.Log.Warn(L.Format($"活动 HARD {hard} 选关未确认，已识别关卡页，重新定位轨道。"));
                    selected = await navigation.SelectHardStageAsync(serial, eventLayout, [work], work.Id, hard, ct);
                }
                if (!selected.Success)
                {
                    var frame = await automation.CaptureScreenAsync(serial, ct);
                    await automation.RecognitionEvidence.SaveContextAsync("limited-hard-selection", serial, frame,
                        new { activity = work.Id, hard, selected.Message });
                    throw new InvalidOperationException(selected.Message);
                }
                var result = await SkipSelected(hard);
                if (result.IsApInsufficient) { noAp = true; break; }
                if (!result.Success && !result.IsUnavailable) throw new InvalidOperationException(result.Message);
                if (result.Success)
                {
                    var confirmed = await navigation.ConfirmCurrentHardStageAsync(serial, eventLayout, work, hard, ct);
                    if (!confirmed.Success) throw new InvalidOperationException(confirmed.Message);
                }
            }
            await ReturnToStoryAsync(Stage, ct);
            if (afterHard is not null) await afterHard(ct);
            await OpenMissionFromStory(ct);
            progress = await ReadMissionProgressAsync(ct);
            if (!noAp && progress is >= 0 and < 10)
            {
                int remaining = 10 - progress.Value;
                await Click(Mission, Back, ct);
                await EnterAsync(false, ct);
                await navigation.SelectLastEventNormalAsync(serial, work, ct);
                var result = await SkipSelected(quantity: remaining);
                if (!result.Success && !result.IsUnavailable && !result.IsApInsufficient)
                    throw new InvalidOperationException(result.Message);
                noAp = result.IsApInsufficient;
                await OpenMission(ct);
                progress = await ReadMissionProgressAsync(ct);
            }
            if (progress is null)
            {
                var message = L.Text("本轮略过已结束，未能确认最终使命进度。");
                automation.Log.Warn(message);
                await FinishMissionAsync(false, ct);
                return message;
            }
            if (noAp && progress < 10)
            {
                await FinishMissionAsync(false, ct);
                return L.Text("AP 不足，当前略过任务结束");
            }
        }
        await FinishMissionAsync(claimRewards && progress == 10, ct);
        if (progress == 10) return GGEA.App.Localization.L.Text("事件每日关卡及使命领取完成。");
        var warning = GGEA.App.Localization.L.Format($"限时活动每日关卡为 {progress}/10，本轮略过已结束。");
        automation.Log.Warn(warning);
        return warning;

        // NEXT 对应尚未通关的一关。它之前的 HARD 仍可略过，之后的槽位尚未开放。
        bool HardUnavailable(ScreenImage frame, int target)
        {
            if (navigation.FindUnclearedHard(frame, work, ct) is not int frontier || target < frontier) return false;
            automation.Log.Info(L.Format($"活动 HARD {frontier} 尚未通关，本轮跳过该关及后续未解锁的 HARD 关卡。"));
            return true;
        }

        Task<StageSkipResult> SkipSelected(int? hard = null, int quantity = 1) => settlement.SkipCurrentAsync(serial, eventLayout, ct,
            token => hard.HasValue ? ConfigureHardQuantityAsync(token) : ConfigureNormalQuantityAsync(quantity, token),
            async token => (await Require(Stage, token, Limit, Skip)).Target == Skip,
            hard is int stage ? (frame, token) =>
            {
                if (ReadQuantity(frame, token) is int selected)
                    automation.Log.Info($"限时活动 HARD {stage}：执行前选中 {selected} 次略过。");
                else
                    automation.Log.Warn($"限时活动 HARD {stage}：执行前未能读出选中的略过次数。");
                return true;
            } : (frame, token) =>
            {
                if (ReadQuantity(frame, token) != quantity) return false;
                automation.Log.Info(L.Format($"普通末关本批略过 {quantity} 次。"));
                return true;
            });

    }

    private async Task FinishMissionAsync(bool claimRewards, CancellationToken ct)
    {
        if (claimRewards) await ClaimBothTabs(ct);
        await Click(Mission, Back, ct);
        await Require(null, ct, Story);
    }

    internal async Task ClaimFromStoryAsync(CancellationToken ct)
    {
        await OpenMissionFromStory(ct);
        await FinishMissionAsync(true, ct);
    }

    internal bool ClaimStarted { get; private set; }

    private async Task ClaimBothTabs(CancellationToken ct)
    {
        ClaimStarted = true;
        await ClaimTab(Daily, ct);
        await SelectTab(Total, E("mission_total_inactive", TotalTabArea, RecognitionRegions.MaximumButtonThreshold) with { BlueTab = false }, ct);
        await ClaimTab(Total, ct);
    }
}
