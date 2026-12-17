using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.Logging;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>支持故事事件与 BOSS 战斗列表启动。每次结果返回后丢弃上一轮卡片位置。</summary>
public sealed class LimitedEventBossService(AutomationService automation, OnnxTextRecognizer ocr, IGgeaLog log, string serial, RecognitionEvidence? evidence = null)
{
    private ScreenImage? lastFrame;
    private string step = "";
    private string lastTarget = "";
    private enum RareNotice { None, WaitingForNext, ListRestored, Dismissed }
    private RareNotice notice;
    private bool resultOkTapped;

    private const string Event = "stage/event/limited_time_event/";
    internal static SelectStageTitleRecognizer CreateBossTitleRecognizer() =>
        new(ConfigService.Resources.TemplateCandidates(ConfigService.ResolvePath("resources/templates/" + Event + "boss.png")).ToArray(), glyphsOnly: true);

    internal EventStagesService? EntryPhase { get; init; }
    private readonly Lazy<SelectStageTitleRecognizer> storyTitle = new(EventStagesService.CreateStoryTitleRecognizer);
    private readonly Lazy<SelectStageTitleRecognizer> bossTitle = new(CreateBossTitleRecognizer);
    internal bool SkipLockedOnList { get; private set; }
    private const string Max = "develop/button/set_max_button";
    private readonly FierceEnemyDifficultyRecognizer labels = new(ocr, new(1035, 128, 125, 776));
    private static readonly Roi Title = new(190, 0, 375, 96);
    private static readonly Roi Cancel = new(550, 762, 435, 161);
    private static readonly Roi Execute = new(945, 762, 450, 161);
    private static readonly Roi RemainingTickets = new(1280, 607, 165, 43);
    private static readonly Roi Quantity = new(1210, 385, 200, 160);

    public async Task<bool> RunAsync(FierceEnemyDifficulty difficulty, CancellationToken ct)
    {
        lastFrame = null;
        notice = RareNotice.None;
        resultOkTapped = false;
        SkipLockedOnList = false;
        try { return await RunCoreAsync(difficulty, ct); }
        catch (InvalidOperationException) when (lastFrame is not null && evidence is not null)
        {
            await evidence.SaveContextAsync("limited-boss", serial, lastFrame,
                new { step, lastTarget, difficulty = difficulty.ToString(), resultOkTapped, rareNotice = notice.ToString() });
            throw;
        }
    }

    private async Task<bool> RunCoreAsync(FierceEnemyDifficulty difficulty, CancellationToken ct)
    {
        if (!System.IO.File.Exists(ConfigService.ResolvePath("resources/templates/" + Event + "story.png")))
            throw new InvalidOperationException(L.Text("当前游戏语言缺少故事事件识别素材。"));
        ocr.Validate();
        if (!await EnterListAsync(ct)) return false;
        bool recovered = false;
        Observation? detour = null;
        while (true)
        {
            step = L.Text("查找当前难度的 BOSS 卡片与略过按钮");
            var card = detour ?? await Locate(difficulty, lastFrame!, ct);
            if (card.IsDetour)
            {
                if (recovered) throw new InvalidOperationException(L.Text("再次离开稀有 BOSS 列表，已停止略过。"));
                recovered = true;
                card = await RecoverRareAsync(card, ct);
            }
            if (card.Kind == "locked")
            {
                SkipLockedOnList = true;
                log.Info(L.Format($"限时活动 {difficulty} 卡片的略过已锁定，继续后续项目。"));
                return false;
            }
            var rare = card.Kind == "rare";
            if (rare && notice == RareNotice.WaitingForNext)
            {
                notice = RareNotice.ListRestored;
                log.Info(L.Text("登场提示已消失，已在 BOSS 列表找到稀有卡片，继续略过。"));
            }
            // 上批 OK 只用于从登场演出回到列表，不能授权新一批的恢复。
            resultOkTapped = false;
            log.Info(rare ? L.Format($"打开稀有 BOSS 略过券窗口，点击 ({card.Button.CenterX},{card.Button.CenterY})。") : $"BOSS / {difficulty}");
            await Tap(card.Button, ct);
            step = L.Text("识别略过券弹窗与可用操作");
            var choice = await WaitForTicketAsync(difficulty, rare, maximumSent: false, ct);
            if (choice.IsDetour)
            {
                detour = choice;
                continue;
            }
            if (choice.Kind == "max")
            {
                await Tap(choice.Button, ct);
                step = L.Text("设置最大次数后确认执行按钮");
                choice = await WaitForTicketAsync(difficulty, rare, maximumSent: true, ct);
            }
            // 执行只在此处发送。进入结算后，任何列表残帧都不再授权补点。
            if (choice.Kind is not ("execute" or "cancel")) throw Unknown();
            await Tap(choice.Button, ct);
            if (choice.Kind == "cancel")
            {
                step = L.Text("券不足取消后返回 BOSS 列表");
                await WaitBoss(ct);
                return true;
            }
            if (rare) log.Info(L.Text("已提交一次稀有 BOSS 略过，等待结算。"));
            notice = RareNotice.None;
            detour = await ReturnAfterSkip(ct);
        }
    }

    private async Task<bool> EnterListAsync(CancellationToken ct)
    {
        step = L.Text("识别故事事件或 BOSS 列表");
        async Task<Observation?> Entry(ScreenImage frame)
        {
            if (await Find(frame, Event + "boss", Title, ct) is { } boss) return new("boss", boss);
            if (await Find(frame, Event + "story", Title, ct, .90) is not { } story) return null;
            if (EntryPhase is not null) frame = lastFrame = await EntryPhase.ConfirmEntryPhaseAsync(frame, ct);
            var locked = await Find(frame, LimitedEntryLock.EntryTemplate, LimitedEntryLock.Boss, ct, .90);
            return locked is null ? new("story", story) : new("locked", locked);
        }
        var entry = await WaitForObservation(Entry, ct) ?? throw Unknown();
        if (entry.Kind == "locked") return false;
        if (entry.Kind == "story")
        {
            for (var attempt = 1; ; attempt++)
            {
                step = L.Format($"进入 BOSS 列表（入口点击 {attempt}/2）");
                await automation.TapAsync(serial, 1650, 314, ct);
                if (await WaitForObservation(async frame => await Find(frame, Event + "boss", Title, ct)
                    is { } title ? new Observation("boss", title) : null, ct, 20000) is not null) break;
                // 导航超时后重新辨认当前位置；过渡帧不能否定已经发送的点击。
                var current = await WaitForObservation(Entry, ct) ?? throw Unknown();
                if (current.Kind == "boss") break;
                if (current.Kind == "locked") return false;
                if (attempt == 2) throw Unknown();
                log.Info(L.Text("仍在故事事件页，重新点击 BOSS 入口。"));
            }
        }
        return true;
    }

    // 警报会透出卡片。标题和继续提示分别判断，点过提示后也不能穿透残帧。
    private async Task<bool> HandleRareNoticeAsync(ScreenImage frame, CancellationToken ct)
    {
        var warning = await Find(frame, Event + "rare_warning_title", new(740, 40, 480, 150), ct, .90);
        if (notice == RareNotice.None && warning is null) return false;
        var next = automation.TapToNext.Recognize(frame, ct, allowRewardIcon: false);
        if (notice == RareNotice.Dismissed) return warning is not null || next is not null;
        // 找回列表并不代表点过继续。若提示迟到，仍要在它首次出现时处理一次。
        if (notice == RareNotice.ListRestored && next is null) return warning is not null;
        notice = RareNotice.WaitingForNext;
        if (next is not null)
        {
            await Tap(next, ct);
            notice = RareNotice.Dismissed;
            return true;
        }
        // 继续提示可能整段漏帧。点过本批 OK 才允许辨认返回的列表，保留等待状态直到核对稀有卡。
        return warning is not null || !resultOkTapped;
    }

    private async Task<Observation?> ReturnAfterSkip(CancellationToken ct, Observation? initial = null)
    {
        // 执行后列表可能先于结算出现。必须先确认本批结果，迟到的 OK 也直接使用命中的那一帧。
        resultOkTapped = false;
        step = L.Text("等待 SKIP RESULT 和 OK 按钮");
        var result = initial?.Kind == "result" ? initial : await WaitForObservation(async frame =>
        {
            if (await ReadSkipResult(frame, ct) is { } seen) return seen.Kind == "result" ? seen : null;
            await HandleRareNoticeAsync(frame, ct);
            return null;
        }, ct, 90000) ?? throw Unknown();
        await Tap(result.Button, ct);
        resultOkTapped = true;
        step = L.Text("点击结算 OK 后确认返回 BOSS 列表");
        log.Info(L.Text("已确认 BOSS 略过结果并点击 OK。"));

        var page = await WaitForObservation(async frame =>
        {
            if (await ReadSkipResult(frame, ct) is not null || await HandleRareNoticeAsync(frame, ct)) return null;
            if (await Find(frame, Event + "boss", Title, ct) is { } boss) return new Observation("boss", boss);
            return notice == RareNotice.Dismissed ? await ReadDetourAsync(frame, ct) : null;
        }, ct, 90000) ?? throw Unknown();
        if (page.IsDetour) return page;
        log.Info(L.Text("已关闭 SKIP RESULT 并确认返回 BOSS 列表。"));
        return null;
    }

    // 标题出现、按钮未就绪时也应阻止背景列表授权滚动或选择卡片。
    private async Task<Observation?> ReadSkipResult(ScreenImage frame, CancellationToken ct)
    {
        if (await Find(frame, "stage/skip/skip_result", new(820, 30, 330, 80), ct, .85) is not { } title) return null;
        return await Find(frame, "dialog/button_ok", new(1440, 895, 460, 185), ct, .86) is { } ok
            ? new("result", ok) : new("pending", title);
    }

    private Task<TemplateMatchResult?> FindMenu(ScreenImage frame, CancellationToken ct) =>
        Find(frame, "stage/title_stage", StageMenuEntryService.TitleRegion, ct, .85);

    // 仅在稀有登场已结算或首次开券窗之前识别这两条退路。无绑定活动时不可改用目录第一项。
    private async Task<Observation?> ReadDetourAsync(ScreenImage frame, CancellationToken ct)
    {
        if (EntryPhase?.HasSelectedActivity != true) return null;
        if (await FindMenu(frame, ct) is { } menu) return new("menu", menu);
        var league = ConfigService.ResolvePath(MasterLeagueService.TitleTemplate);
        if (!System.IO.File.Exists(league) ||
            await automation.MatchImageAsync(frame, league, MasterLeagueService.TitleOptions, ct) is null) return null;
        return await Find(frame, "stage/history_back", new(0, 0, 225, 112), ct, .90) is { } back
            ? new("league", back) : null;
    }

    private async Task<Observation> RecoverRareAsync(Observation page, CancellationToken ct)
    {
        step = L.Text("重新进入所选活动并核对稀有 BOSS");
        if (page.Kind == "league")
        {
            log.Info(L.Text("稀有 BOSS 略过前进入了大师联盟，返回关卡菜单。"));
            await Tap(page.Button, ct);
            if (await WaitForObservation(async frame => await FindMenu(frame, ct) is { } menu
                ? new Observation("menu", menu) : null, ct, GameTiming.RecognitionTimeoutMs) is null) throw Unknown();
        }
        log.Info(L.Text("已确认关卡菜单，重新进入所选活动并核对稀有 BOSS。"));
        // 离开旧活动后警报可重新播放。跨服务导航由活动入口自行取证，不能把旧菜单当成失败画面。
        notice = RareNotice.None;
        lastFrame = null;
        await EntryPhase!.OpenFromMenuAsync(ct);
        if (!await EnterListAsync(ct)) throw Unknown();

        // 重新进场后不能把消失的稀有卡换成普通卡。沿用进场帧，避免漏掉只出现一次的略过按钮。
        step = L.Text("重新进入所选活动并核对稀有 BOSS");
        async Task<Observation?> Rare(ScreenImage frame)
        {
            if (await ReadSkipResult(frame, ct) is not null || await HandleRareNoticeAsync(frame, ct)) return null;
            return await FindCardAsync(frame, difficulty: null, ct);
        }
        return await Rare(lastFrame!) ?? await WaitForObservation(Rare, ct) ?? throw Unknown();
    }

    private async Task<Observation?> FindCardAsync(ScreenImage frame, FierceEnemyDifficulty? difficulty, CancellationToken ct)
    {
        var rare = await FindRare(frame, ct);
        Roi? label;
        if (rare is not null) label = new Roi(1040, rare.Y + 55, 100, 30);
        else if (difficulty is { } selected) label = await Task.Run(() => labels.Find(frame, selected, ct), ct);
        else return null;
        if (label is not { } found || FierceEnemyDifficultyRecognizer.GetSkipRegion(found) is not { } region) return null;
        if (rare is null && await Find(frame, LimitedEntryLock.Template,
            new Roi(1270, found.Y + 55, 330, 175), ct, .90) is { } locked) return new("locked", locked);
        var button = await Find(frame, "stage/event/button_skip", new Roi(region.X - 25, region.Y - 16, region.Width + 50, region.Height + 32), ct, .88);
        return button is null ? null : new Observation(rare is null ? "regular" : "rare", button);
    }

    /// <summary>先检查当前屏的稀有标记和目标难度，仅在没有可用目标时浏览其他卡片。</summary>
    private async Task<Observation> Locate(FierceEnemyDifficulty difficulty, ScreenImage entryFrame, CancellationToken ct)
    {
        bool allowScroll = false;
        async Task<Observation?> Card(ScreenImage frame)
        {
            if (await ReadSkipResult(frame, ct) is { } result) return result;
            if (await HandleRareNoticeAsync(frame, ct)) return null;
            if (notice == RareNotice.WaitingForNext)
            {
                // 此处已经确认返回 BOSS 列表。警报退场时不能拿常驻卡代替稀有卡，也不能滚动背景。
                step = L.Text("稀有登场提示消失后核对稀有 BOSS 卡片");
                return await FindCardAsync(frame, difficulty: null, ct);
            }
            if (notice == RareNotice.Dismissed && await ReadDetourAsync(frame, ct) is { } detour) return detour;
            // 入场已确认列表；动态标题漏识别不能遮掉同一帧已确认的难度和略过按钮。
            // 没有操作目标时仍须用本帧标题授权滚动。
            async Task<Observation?> ScrollIfOnList() =>
                allowScroll && await Find(frame, Event + "boss", Title, ct) is { } title ? new("scroll", title) : null;
            return await FindCardAsync(frame, difficulty, ct) ?? await ScrollIfOnList();
        }
        // 先从当前可见卡片选择；每次未命中才滚动一次，再用新帧重新识别。
        int[] movements = [420, 420, -245, -245, -245, -245, -245];
        var recovered = false;
        ScreenImage? first = entryFrame;
        for (int i = 0; i <= movements.Length;)
        {
            allowScroll = false;
            var card = first is null ? null : await Card(first);
            // 入场帧只复用可立即操作的卡片。锁定会结束整个子任务，另取新帧以收尾迟到的结算。
            if (card?.Kind == "locked") card = null;
            first = null;
            card ??= await WaitForObservation(Card, ct, 2500);
            if (card is null)
            {
                // 没有确认卡片时先辨认当前页。只有新帧仍是列表才允许滚动。
                allowScroll = true;
                card = await WaitForObservation(Card, ct) ?? throw Unknown();
            }
            if (card.Kind is "result" or "pending")
            {
                if (recovered) throw Unknown();
                recovered = true;
                log.Info(L.Text("查找 BOSS 卡片时发现略过结果，先完成结算。"));
                if (await ReturnAfterSkip(ct, card) is { } detour) return detour;
                first = lastFrame;
                continue;
            }
            if (card.Kind != "scroll") return card;
            if (i == movements.Length) break;
            await Scroll(movements[i++], ct);
        }
        throw Unknown();
    }

    // 首次等待耗尽后再看新帧。只有从未见过券弹窗且原卡仍可操作，才能补点一次打开弹窗。
    private async Task<Observation> WaitForTicketAsync(FierceEnemyDifficulty difficulty, bool rare, bool maximumSent, CancellationToken ct)
    {
        bool dialogSeen = maximumSent, retried = false, visible = false;
        var start = Environment.TickCount64;
        var deadline = start + GameTiming.ReceiptWindow(GameTiming.ShortRecognitionTimeoutMs);
        ScreenImage frame;
        do
        {
            frame = await Capture(ct);
            visible = await Find(frame, Event + "ticket_dialog", new(725, 287, 480, 92), ct, .92) is not null;
            dialogSeen |= visible;
            // 遮挡期间即使透出券窗也不能执行或取消。已见过券窗，不再补点卡片。
            bool checkingNotice = rare && notice != RareNotice.None;
            if (checkingNotice && await HandleRareNoticeAsync(frame, ct))
            {
                visible = false;
                continue;
            }
            if (visible)
            {
                if (await DialogAction(frame, rare, ct) is { } action && (!maximumSent || action.Kind != "max"))
                    return action;
            }
            else if (!dialogSeen && await ReadSkipResult(frame, ct) is null &&
                (checkingNotice || !await HandleRareNoticeAsync(frame, ct)))
            {
                if (rare && await ReadDetourAsync(frame, ct) is { } detour) return detour;
                if (retried || Environment.TickCount64 - start < GameTiming.ShortRecognitionTimeoutMs ||
                    await Find(frame, Event + "boss", Title, ct) is null ||
                    await FindCardAsync(frame, difficulty, ct) is not { } card || card.Kind != (rare ? "rare" : "regular"))
                    continue;
                retried = true;
                await Tap(card.Button, ct);
                deadline = Environment.TickCount64 + GameTiming.ShortRecognitionTimeoutMs;
                log.Info("限时活动 BOSS：仍在原卡片，已重新打开一次略过券弹窗。");
            }
        } while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct));

        var failure = Unknown();
        if (visible &&
            await Find(frame, "dialog/cancel", Cancel, ct) is { } cancel)
        {
            if (evidence is not null)
                await evidence.SaveContextAsync("limited-boss-dialog", serial, frame, new { step });
            await Tap(cancel, ct);
            log.Info(L.Text("略过券操作未确认，已点击取消并重新识别 BOSS 列表。"));
            await WaitBoss(ct);
        }
        throw failure;
    }

    private async Task<Observation?> DialogAction(ScreenImage frame, bool rare, CancellationToken ct)
    {
        if (DiamondSafetyChecker.CountRedPixels(frame.Bgra, frame.Width, RemainingTickets) >= DiamondSafetyChecker.DefaultRedPixelThreshold &&
            await Find(frame, Event + "insufficient_execute", Execute, ct) is not null)
        {
            return await Find(frame, "dialog/cancel", Cancel, ct) is { } cancel ? new("cancel", cancel) : null;
        }
        var execute = await Find(frame, "dialog/execute", Execute, ct);
        if (execute is null) return null;
        if (!rare && await Find(frame, Max, Quantity, ct) is { } max) return new("max", max);
        if (await Find(frame, Max + "_disabled", Quantity, ct) is null) return null;
        return new("execute", execute);
    }

    private Task<TemplateMatchResult?> FindRare(ScreenImage frame, CancellationToken ct) =>
        Find(frame, Event + "rare", new(977, 122, 392, 755), ct, .90);

    private Task Scroll(int movement, CancellationToken ct) =>
        HistoryBossProgressService.ScrollListAsync(automation, serial, movement, log, ct);

    private async Task<ScreenImage> Capture(CancellationToken ct)
    {
        var first = lastFrame is null;
        var frame = lastFrame = await automation.CaptureScreenAsync(serial, ct);
        if (first) log.Info(FrameSizes());
        if (frame.Width != 1920 || frame.Height != 1080) throw Unknown();
        return frame;
    }
    private Task Tap(TemplateMatchResult button, CancellationToken ct) =>
        automation.TapAsync(serial, button.CenterX, button.CenterY, ct);
    private Task<TemplateMatchResult?> Find(ScreenImage frame, string key, Roi roi, CancellationToken ct, double threshold = RecognitionRegions.MaximumButtonThreshold)
    {
        lastTarget = key;
        if (key == Event + "story" && storyTitle.Value.Find(frame, roi, ct) is { } story)
            return Task.FromResult<TemplateMatchResult?>(story);
        if (key == Event + "boss") return Task.FromResult(bossTitle.Value.Find(frame, roi, ct));
        return automation.MatchImageAsync(frame, ConfigService.ResolvePath($"resources/templates/{key}.png"),
            new WaitOptions { Roi = roi, Threshold = threshold }, ct);
    }
    private string FrameSizes()
    {
        var raw = automation.LastCaptureResolution(serial);
        var size = raw is { } r ? $"{r.Width}×{r.Height}" : L.Text("未知");
        return L.Format($"原始截图尺寸 {size}，识图尺寸 {lastFrame?.Width}×{lastFrame?.Height}");
    }

    private InvalidOperationException Unknown() => new(L.Format($"限时活动 BOSS：{step}未完成。最后检查 {lastTarget}，{FrameSizes()}。"));

    private sealed record Observation(string Kind, TemplateMatchResult Button)
    {
        internal bool IsDetour => Kind is "league" or "menu";
    }

    // 动画中控件可能短暂出现或移动。只读轮询，按钮与稀有警报的继续提示均按首个有效帧返回。
    private async Task<Observation?> WaitForObservation(Func<ScreenImage, Task<Observation?>> recognize,
        CancellationToken ct, int timeoutMs = GameTiming.ShortRecognitionTimeoutMs)
    {
        return await StableObservation.FirstAsync(async () => await recognize(await Capture(ct)), timeoutMs, ct);
    }

    private async Task WaitBoss(CancellationToken ct, int seconds = 20)
    {
        _ = await WaitForObservation(async frame => await Find(frame, Event + "boss", Title, ct) is { } boss
            ? new Observation("boss", boss) : null, ct, seconds * 1000) ?? throw Unknown();
    }
}
