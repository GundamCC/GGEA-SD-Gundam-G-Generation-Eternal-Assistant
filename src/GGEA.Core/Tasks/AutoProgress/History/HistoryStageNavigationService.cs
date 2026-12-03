using GGEA.App.Localization;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Logging;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>历史作品导航只到作品关卡首页；绝不点击关卡、Boss、故事或出击，不消费 AP。</summary>
public sealed class HistoryStageNavigationService
{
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
            (down, ct) => automation.SwipeAsync(serial, 180, down ? 850 : 350, 180, down ? 350 : 850, 650, ct),
            log, Task.Delay) { }

    /// <summary>页面序列测试注入 I/O 与延时，验证误识别、取消和超时不会授权后续点击。</summary>
    internal HistoryStageNavigationService(Func<int, CancellationToken, Task<HistoryStageObservation>> observe,
        Func<int, int, CancellationToken, Task> tap, Func<bool, CancellationToken, Task> scroll,
        IGgeaLog log, Func<int, CancellationToken, Task> delay)
    { _observe = observe; _tap = tap; _scroll = scroll; _log = log; _delay = delay; }

    /// <summary>每一动作前读取新帧，关键点击需连续两帧授权；错作品只能重新定位，不能沿用候选身份。</summary>
    public async Task<StageNavigationResult> OpenAsync(HardStageEntry target, int workCount, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        try
        {
            HistoryProgressObservation? confirmedProgress = null;
            var state = await Observe();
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
            var initialList = await ConfirmList(state);
            state = initialList.Frame;
            if (!initialList.Confirmed) return Fail(L.Text("未确认历史作品列表。请先进入主要关卡或历史关卡界面。"));

            // 优先处理当前可见目标；选择失败只撤销候选，不把同系列误命中当作进入成功。
            if (await TryCurrent(state)) return await Finish();
            var maxScrolls = Math.Clamp((int)Math.Ceiling(workCount * 180.0 / 500), 1, 8);
            for (var i = 0; i < maxScrolls; i++)
            {
                if (!(await ConfirmList(await Observe())).Confirmed) return Fail(L.Text("历史列表标题或前往关卡按钮消失，已停止拖动。"));
                await _scroll(false, token); await _delay(GameTiming.RecognitionIntervalMs, token);
            }
            for (var page = 0; page <= maxScrolls; page++)
            {
                state = await Observe();
                var list = await ConfirmList(state);
                state = list.Frame;
                if (!list.Confirmed) return Fail(L.Text("未确认历史作品列表，已停止作品搜索。"));
                if (await TryCurrent(state)) return await Finish();
                if (page == maxScrolls) break;
                // 识别与动作之间再检查页面，不能用旧帧在其他页面滚动。
                if (!(await ConfirmList(await Observe())).Confirmed) return Fail(L.Text("页面已改变，未继续拖动。"));
                _log.Info("当前历史列表未确认目标作品，继续向下浏览。");
                await _scroll(true, token); await _delay(GameTiming.RecognitionIntervalMs, token);
            }
            return Fail(L.Format($"有限浏览后仍未确认历史作品 {target.Work}，未点击前往关卡。"));

            Task<(HistoryStageObservation Frame, bool Confirmed)> ConfirmList(HistoryStageObservation first) =>
                PageObservation.ConfirmAsync(first, Observe, (frame, _) => Task.FromResult(IsList(frame)),
                    GameTiming.ConfirmationIntervalMs, token);

            async Task<HistoryStageObservation> Observe()
            {
                token.ThrowIfCancellationRequested();
                var observation = await _observe(target.Id, token);
                token.ThrowIfCancellationRequested();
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
            async Task<bool> TryCurrent(HistoryStageObservation current)
            {
                if (current.SelectedWorkId != target.Id)
                {
                    if (current.Candidate is null) return false;
                    var previous = current.Candidate;
                    var stationary = false;
                    await _delay(GameTiming.ConfirmationIntervalMs, token);
                    current = await Wait(s =>
                    {
                        if (s.DetailWorkId is not null || (IsList(s) && s.SelectedWorkId == target.Id)) return true;
                        // 拖动后的作品 Logo 仍可能滑动；只有相邻位置停止移动才可点选。
                        var candidate = IsList(s) ? s.Candidate : null;
                        stationary = previous is { } before && candidate is { } after &&
                            Math.Abs(before.CenterX - after.CenterX) <= 8 && Math.Abs(before.CenterY - after.CenterY) <= 8;
                        previous = candidate;
                        return stationary;
                    }, GameTiming.MinimumRecognitionWindowMs, GameTiming.ConfirmationIntervalMs);
                    if (current.SelectedWorkId != target.Id)
                    {
                        if (!stationary || current.Candidate is not { } hit) return false;
                        token.ThrowIfCancellationRequested();
                        await _tap(hit.CenterX, hit.CenterY, token);
                        await _delay(GameTiming.RecognitionIntervalMs, token);
                        current = await Wait(s => IsList(s) && s.SelectedWorkId is not null);
                    }
                }
                if (!current.HistoryTitle || current.DetailWorkId is not null || current.SelectedWorkId != target.Id)
                { _log.Info("候选选中后未通过完整 Logo/副标题复核，撤销进入授权。"); return false; }

                // 再核对作品身份，前往按钮仅取最新帧。
                await _delay(GameTiming.ConfirmationIntervalMs, token);
                var confirmed = await Wait(s => s.DetailWorkId is not null ||
                    (IsList(s) && s.SelectedWorkId is { } id && (id != target.Id || s.Go is not null)),
                    GameTiming.MinimumRecognitionWindowMs, GameTiming.ConfirmationIntervalMs);
                if (!IsList(confirmed) || confirmed.SelectedWorkId != target.Id || confirmed.Go is null) return false;
                _log.Info($"已确认历史作品 {target.Work}，点击前往关卡后复核左下 Logo。");
                await Tap(confirmed.Go);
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
