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
        SkipLockedOnList = false;
        try { return await RunCoreAsync(difficulty, ct); }
        catch (InvalidOperationException) when (lastFrame is not null && evidence is not null)
        {
            await evidence.SaveContextAsync("limited-boss", serial, lastFrame, new { step, lastTarget, difficulty = difficulty.ToString() });
            throw;
        }
    }

    private async Task<bool> RunCoreAsync(FierceEnemyDifficulty difficulty, CancellationToken ct)
    {
        step = L.Text("识别故事事件或 BOSS 列表");
        if (!System.IO.File.Exists(ConfigService.ResolvePath("resources/templates/" + Event + "story.png")))
            throw new InvalidOperationException(L.Text("当前游戏语言缺少故事事件识别素材。"));
        ocr.Validate();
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
        while (true)
        {
            step = L.Text("查找当前难度的 BOSS 卡片与略过按钮");
            var card = await Locate(difficulty, lastFrame!, ct);
            if (card.Kind == "locked")
            {
                SkipLockedOnList = true;
                log.Info(L.Format($"限时活动 {difficulty} 卡片的略过已锁定，继续后续项目。"));
                return false;
            }
            var rare = card.Kind == "rare";
            var button = card.Button;
            log.Info(rare ? L.Text("略过稀有 BOSS 一次。") : $"BOSS / {difficulty}");
            await Tap(button, ct);
            step = L.Text("识别略过券弹窗与可用操作");
            var choice = await WaitForTicketAsync(difficulty, rare, maximumSent: false, ct);
            if (choice.Kind == "max")
            {
                await Tap(choice.Button, ct);
                step = L.Text("设置最大次数后确认执行按钮");
                choice = await WaitForTicketAsync(difficulty, rare, maximumSent: true, ct);
            }
            // 执行只在此处发送。进入结算后，任何列表残帧都不再授权补点。
            await Tap(choice.Button, ct);
            if (choice.Kind == "cancel")
            {
                step = L.Text("券不足取消后返回 BOSS 列表");
                await WaitBoss(ct);
                return true;
            }
            step = L.Text("执行后确认结算、稀有登场或返回列表");
            await ReturnAfterSkip(ct);
        }
    }

    private async Task ReturnAfterSkip(CancellationToken ct)
    {
        // 执行后列表会先于结算出现。只有关闭本批结果后，列表标题才表示已返回。
        bool resultClosed = false, warningClosed = false;
        for (int i = 0; i < 3; i++)
        {
            var state = await WaitForObservation(async frame =>
            {
                if (await ReadSkipResult(frame, ct) is { } result)
                    return !resultClosed && result.Kind == "result" ? result : null;
                if (!warningClosed && await Find(frame, Event + "rare_warning_title", new(740, 40, 480, 150), ct, .90) is not null &&
                    automation.TapToNext.Recognize(frame, ct) is { } next)
                    return new Observation("warning", next);
                return resultClosed && await Find(frame, Event + "boss", Title, ct) is { } boss ? new Observation("boss", boss) : null;
            }, ct, 90000) ?? throw Unknown();
            if (state.Kind == "boss")
            {
                log.Info(L.Text("已关闭 SKIP RESULT 并确认返回 BOSS 列表。"));
                return;
            }
            if (state.Kind == "result") resultClosed = true;
            else warningClosed = true;
            await Tap(state.Button, ct);
            if (state.Kind == "result") log.Info(L.Text("已确认 BOSS 略过结果并点击 OK。"));
        }
        throw Unknown();
    }

    // 标题出现、按钮未就绪时也应阻止背景列表授权滚动或选择卡片。
    private async Task<Observation?> ReadSkipResult(ScreenImage frame, CancellationToken ct)
    {
        if (await Find(frame, "stage/skip/skip_result", new(820, 30, 330, 80), ct, .85) is not { } title) return null;
        return await Find(frame, "dialog/button_ok", new(1440, 895, 460, 185), ct, .86) is { } ok
            ? new("result", ok) : new("pending", title);
    }

    private async Task<Observation?> FindCardAsync(ScreenImage frame, FierceEnemyDifficulty difficulty, CancellationToken ct)
    {
        var rare = await FindRare(frame, ct);
        Roi? label = rare is null
            ? await Task.Run(() => labels.Find(frame, difficulty, ct), ct)
            : new Roi(1040, rare.Y + 55, 100, 30);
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
                await ReturnAfterSkip(ct);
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
            if (visible)
            {
                dialogSeen = true;
                if (await DialogAction(frame, rare, ct) is { } action && (!maximumSent || action.Kind != "max"))
                    return action;
            }
            else if (!dialogSeen && !retried && Environment.TickCount64 - start >= GameTiming.ShortRecognitionTimeoutMs &&
                await ReadSkipResult(frame, ct) is null && await Find(frame, Event + "boss", Title, ct) is not null &&
                await FindCardAsync(frame, difficulty, ct) is { } card && card.Kind == (rare ? "rare" : "regular"))
            {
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

    private sealed record Observation(string Kind, TemplateMatchResult Button);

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
