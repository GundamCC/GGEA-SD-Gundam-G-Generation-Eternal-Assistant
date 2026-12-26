using System.Numerics;
using GGEA.App.Localization;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Logging;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>历史作品导航只到作品关卡首页；绝不点击关卡、Boss、故事或出击，不消费 AP。</summary>
public sealed class HistoryStageNavigationService
{
    // 旧手势从 850 拖到 350 会连同惯性一次滑过六行，把 0080 留在两屏之间。短拖保留交叠行。
    private const int ScrollTop = 406, ScrollBottom = 638;
    private readonly Func<int, CancellationToken, Task<HistoryStageObservation>> _observe;
    private readonly Func<int, int, CancellationToken, Task> _tap;
    private readonly Func<bool, CancellationToken, Task> _scroll;
    private readonly Func<int, CancellationToken, Task> _delay;
    private readonly IGgeaLog _log;

    /// <summary>生产入口沿用统一截图安全检查；识别在后台线程执行，缓存只由本次导航串行使用。</summary>
    public HistoryStageNavigationService(AutomationService automation, IHistoryStageVision vision, string serial, IGgeaLog log)
        : this(async (id, ct) =>
            {
                var screen = await automation.CaptureScreenAsync(serial, ct);
                return await Task.Run(() => vision.Inspect(screen, id, ct), ct);
            }, (x, y, ct) => automation.TapAsync(serial, x, y, ct),
            (down, ct) => automation.SwipeAsync(serial, 184, down ? ScrollBottom : ScrollTop,
                184, down ? ScrollTop : ScrollBottom, 900, ct),
            log, Task.Delay) { }

    /// <summary>页面序列测试注入 I/O 与延时，验证误识别、取消和超时不会授权后续点击。</summary>
    internal HistoryStageNavigationService(Func<int, CancellationToken, Task<HistoryStageObservation>> observe,
        Func<int, int, CancellationToken, Task> tap, Func<bool, CancellationToken, Task> scroll,
        IGgeaLog log, Func<int, CancellationToken, Task> delay)
    { _observe = observe; _tap = tap; _scroll = scroll; _log = log; _delay = delay; }

    /// <summary>先确认历史列表，候选只允许选卡。由中央作品身份和当帧可用按钮授权进入。</summary>
    public async Task<StageNavigationResult> OpenAsync(HardStageEntry target, int workCount, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        try
        {
            HistoryProgressObservation? confirmedProgress = null;
            var searchingList = false;
            var state = await Observe();
            var startedOnList = IsList(state);
            if (state.Page == HistoryPageKind.Overview && state.DetailWorkId == target.Id && await DetailConfirmed(state)) return Success();
            // 作品首页与具体节点页都保留左下 Logo，最多返回两层；每次返回都重新确认身份及箭头。
            for (var depth = 0; depth < 2 && state.DetailWorkId is not null && state.Back is not null; depth++)
            {
                await Tap(state.Back);
                state = await Wait(s => s.Page is HistoryPageKind.Overview or HistoryPageKind.List);
                if (state.Page == HistoryPageKind.Overview && state.DetailWorkId == target.Id && await DetailConfirmed(state)) return Success();
            }
            if (!state.HistoryTitle && (state.Entry is not null || state.MainStageTitle))
            {
                var previousMain = state.MainStageTitle;
                var mainConfirmed = false;
                var next = state.Entry is null ? await Wait(s =>
                {
                    mainConfirmed = previousMain && s.MainStageTitle;
                    previousMain = s.MainStageTitle;
                    return s.Entry is not null || s.HistoryTitle;
                }, GameTiming.MinimumRecognitionWindowMs, GameTiming.ConfirmationIntervalMs) : state;
                if (next.HistoryTitle)
                    state = next;
                else if (next.Entry is not null)
                    await Tap(next.Entry);
                else if (mainConfirmed)
                {
                    // 只有连续两帧确认主要关卡、最新帧入口未命中时才使用用户指定补偿点。
                    // 每次导航最多补偿一次，仍须确认历史列表后才能选作品或点击前往关卡。
                    _log.Info("已确认主要关卡标题，历史入口未命中，点击固定位置 (551,872) 进入历史关卡。");
                    token.ThrowIfCancellationRequested();
                    await _tap(551, 872, token);
                    await _delay(GameTiming.RecognitionIntervalMs, token);
                }
                else return Fail(L.Text("HISTORY STAGE 入口或主要关卡标题未连续确认，未点击。"));
                if (!IsList(state)) state = await Wait(IsList);
            }
            var initialList = await ConfirmList(state, entering: true);
            state = initialList.Frame;
            if (!initialList.Confirmed) return Fail(L.Text("未确认历史作品列表。请先进入主要关卡或历史关卡界面。"));
            searchingList = true;

            // 接手已有列表时，中央预览若与可见卡片脱节，先读取当前选择，避免沿用切换前的预览。
            // 目标卡和中央作品同时可见或刚刚由本次导航进入时，当帧即可前往。
            var cardTapped = false;
            var previewOnly = startedOnList && state.SelectedWorkId == target.Id && state.Candidate is null;
            if (!previewOnly && await TryCurrent(state)) return await Finish();
            var maxScrolls = Math.Clamp((int)Math.Ceiling(workCount * 160.0 / (ScrollBottom - ScrollTop)), 1, 8);
            foreach (var down in new[] { false, true })
            for (var page = 0; page < maxScrolls; page++)
            {
                // 两个方向都检查，每次拖动前的新帧也可能刚好出现目标。
                var list = await ConfirmList(await Observe());
                if (!list.Confirmed) return Fail(L.Text("未确认历史作品列表，已停止作品搜索。"));
                if (HasTarget(list.Frame))
                {
                    if (await TryCurrent(list.Frame)) return await Finish();
                    list = await ConfirmList(await Observe());
                    if (!list.Confirmed) return Fail(L.Text("页面已改变，未继续拖动。"));
                }
                var before = list.Frame.ListFingerprint;
                await _scroll(down, token);
                await _delay(GameTiming.ConfirmationIntervalMs, token);
                cardTapped = false;
                // 旧帧和过渡帧只重读。连续一个观察窗口看不到位移才折返或结束，避免在边界空拖。
                // 尚未看见目标时等卡面停止滑动再开始下一次短拖，防止两次惯性叠加跨过中间作品。
                ulong? previous = null;
                var settled = false;
                state = await Wait(s =>
                {
                    if (!IsCurrentList(s)) { previous = null; return false; }
                    if (HasTarget(s)) return true;
                    settled = before is null || s.ListFingerprint is null || (!Unchanged(s, before) && Unchanged(s, previous));
                    previous = s.ListFingerprint;
                    return settled;
                }, GameTiming.RecognitionIntervalMs, GameTiming.ConfirmationIntervalMs);
                if (!IsCurrentList(state)) return Fail(L.Text("历史列表标题或前往关卡按钮消失，已停止拖动。"));
                if (!HasTarget(state) && !settled) break;
                if (await TryCurrent(state, afterScroll: true)) return await Finish();
            }
            return Fail(L.Format($"有限浏览后仍未确认历史作品 {target.Work}，未点击前往关卡。"));

            bool HasTarget(HistoryStageObservation s) => s.SelectedWorkId == target.Id || (!cardTapped && s.Candidate is not null);
            static bool Unchanged(HistoryStageObservation s, ulong? before) =>
                before is { } a && s.ListFingerprint is { } b && BitOperations.PopCount(a ^ b) <= 5;
            static bool IsCurrentList(HistoryStageObservation s) => IsList(s) ||
                (s.ListContinuation.HasValue && s.DetailWorkId is null && s.Go is not null && s.SelectedWorkId is not null);
            Task<(HistoryStageObservation Frame, bool Confirmed)> ConfirmList(HistoryStageObservation first, bool entering = false) =>
                PageObservation.ConfirmAsync(first, Observe, (frame, _) => Task.FromResult(entering ? IsList(frame) : IsCurrentList(frame)),
                    GameTiming.ConfirmationIntervalMs, token);

            async Task<HistoryStageObservation> Observe()
            {
                token.ThrowIfCancellationRequested();
                var observation = await _observe(target.Id, token);
                token.ThrowIfCancellationRequested();
                if (searchingList && observation.ListContinuation is { } list)
                    return observation with { Go = list.Go, SelectedWorkId = list.SelectedId, Candidate = list.Candidate };
                return observation;
            }
            async Task Tap(TemplateMatchResult hit)
            { token.ThrowIfCancellationRequested(); await _tap(hit.CenterX, hit.CenterY, token); await _delay(GameTiming.RecognitionIntervalMs, token); }
            async Task<HistoryStageObservation> Wait(Func<HistoryStageObservation, bool> predicate,
                int timeoutMs = GameTiming.ShortRecognitionTimeoutMs, int intervalMs = GameTiming.RecognitionIntervalMs)
            {
                var deadline = Environment.TickCount64 + timeoutMs;
                for (var i = 0; ; i++)
                {
                    var last = await Observe();
                    var remaining = deadline - Environment.TickCount64;
                    if (predicate(last) || remaining <= 0 || i * intervalMs >= timeoutMs) return last;
                    await _delay((int)Math.Min(remaining, intervalMs), token);
                }
            }
            async Task<bool> DetailConfirmed(HistoryStageObservation first)
            {
                bool IsTarget(HistoryStageObservation s) => s.Page == HistoryPageKind.Overview && s.HistoryTitle &&
                    s.Go is null && s.DetailWorkId == target.Id;
                var previous = first;
                var confirmed = false;
                await _delay(GameTiming.ConfirmationIntervalMs, token);
                await Wait(next =>
                {
                    state = next;
                    if (next.DetailWorkId is { } id && id != target.Id ||
                        next.Page is not (HistoryPageKind.Overview or HistoryPageKind.Unknown)) return true;
                    confirmed = IsTarget(previous) && IsTarget(next);
                    // 身份缺帧会打断连续性；不跨过渡帧拼接攻略度。
                    confirmedProgress = confirmed && previous.Progress == next.Progress ? next.Progress : null;
                    previous = next;
                    return confirmed;
                }, GameTiming.MinimumRecognitionWindowMs, GameTiming.ConfirmationIntervalMs);
                return confirmed;
            }
            async Task<bool> TryCurrent(HistoryStageObservation current, bool afterScroll = false)
            {
                if (!HasTarget(current)) return false;
                if (afterScroll && current.SelectedWorkId != target.Id)
                {
                    var previous = current.Candidate;
                    var stationary = false;
                    await _delay(GameTiming.ConfirmationIntervalMs, token);
                    current = await Wait(s =>
                    {
                        if (s.DetailWorkId is not null || (IsCurrentList(s) && s.SelectedWorkId == target.Id)) return true;
                        // 拖动后的作品 Logo 仍可能滑动；只有相邻位置停止移动才可点选。
                        var candidate = IsCurrentList(s) ? s.Candidate : null;
                        stationary = previous is { } before && candidate is { } after &&
                            Math.Abs(before.CenterX - after.CenterX) <= 8 && Math.Abs(before.CenterY - after.CenterY) <= 8;
                        previous = candidate;
                        return stationary;
                    }, GameTiming.MinimumRecognitionWindowMs, GameTiming.ConfirmationIntervalMs);
                    if (!stationary && current.SelectedWorkId != target.Id) return false;
                }
                if (current.SelectedWorkId != target.Id)
                {
                    if (current.Candidate is not { } hit || !IsCurrentList(current)) return false;
                    var previousId = current.SelectedWorkId;
                    token.ThrowIfCancellationRequested();
                    await _tap(hit.CenterX, hit.CenterY, token);
                    cardTapped = true;
                    await _delay(GameTiming.ConfirmationIntervalMs, token);
                    current = await Wait(s => s.DetailWorkId is not null || (IsCurrentList(s) &&
                        s.SelectedWorkId is { } id && id != previousId && (id != target.Id || s.Go is not null)),
                        GameTiming.ShortRecognitionTimeoutMs, GameTiming.ConfirmationIntervalMs);
                }
                if (!IsCurrentList(current) || current.SelectedWorkId != target.Id || current.Go is null)
                { _log.Info("未确认历史列表、目标作品与可用的前往关卡按钮，未进入。"); return false; }
                _log.Info($"已确认历史作品 {target.Work}，点击前往关卡后复核左下 Logo。");
                searchingList = false;
                await Tap(current.Go);
                return true;
            }
            async Task<StageNavigationResult> Finish()
            {
                var detail = await Wait(s => s.Page == HistoryPageKind.Overview && s.HistoryTitle && s.Go is null && s.DetailWorkId is not null);
                if (!detail.HistoryTitle) return Fail(L.Text("进入后未确认历史关卡标题，尚未进行作品 Logo 复核，已停止。"));
                if (detail.Page != HistoryPageKind.Overview) return Fail(L.Text("进入后未确认作品总览页面，已停止；未选择任何关卡或出击。"));
                return detail.Page == HistoryPageKind.Overview && detail.HistoryTitle && detail.Go is null && detail.DetailWorkId == target.Id && await DetailConfirmed(detail)
                    ? Success() : Fail(L.Text("进入后左下角作品 Logo 未连续确认或与目标不同，已停止；未选择任何关卡或出击。"));
            }
            StageNavigationResult Success() => StageNavigationResult.Ok(L.Format($"已进入并复核历史作品：{target.Work}。{HistoryProgressDecision.Describe(confirmedProgress)}导航完成，未开始战斗。"));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return Fail(L.Text("历史作品导航超过 90 秒，已停止操作。")); }
    }

    private static bool IsList(HistoryStageObservation state) => state.HistoryTitle && (state.Go is not null || state.SelectedWorkId is not null) && state.DetailWorkId is null;
    /// <summary>识别证据不足作为可解释的导航失败交给调用方，不修改阈值或继续尝试出击。</summary>
    private StageNavigationResult Fail(string message)
    { _log.Warn(message); return StageNavigationResult.Fail(StageNavigationFailure.TitleNotRecognized, message); }
}
