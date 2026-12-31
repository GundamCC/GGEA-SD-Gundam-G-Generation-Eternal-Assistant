using GGEA.App.Localization;
using GGEA.App.Config;
using GGEA.App.Logging;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>AP 消耗略过流程结果；局部失败可完成任务链，只有中断结果才停止每日队列。</summary>
public sealed record ApConsumptionResult(bool Success, bool IsInterrupted, string Message)
{
    public static ApConsumptionResult Ok(string message) => new(true, false, message);
    public static ApConsumptionResult CompletedWithFailures(string message) => new(false, false, message);
    public static ApConsumptionResult Fail(string message) => new(false, true, message);
}

/// <summary>历史导航和对应的每日略过入口。每轮独立创建，纯主线方案无需加载历史资源。</summary>
internal sealed record HistoryApRoute(
    Func<IHistoryApNavigation> CreateNavigation,
    Func<string, UiLayout, Func<ScreenImage, CancellationToken, bool>, CancellationToken, Task<StageSkipResult>> Skip,
    Func<string, CancellationToken, Task> RequireHome);

/// <summary>按方案顺序进入作品。已勾选的 EXPERT 先执行，再按 HARD 编号倒序略过。</summary>
public sealed class ApConsumptionService
{
    internal HistoryApRoute? History { get; init; }
    private readonly StageService _stageService;
    private readonly Func<string, UiLayout, CancellationToken, Task<StageSkipResult>> _skip;
    internal Func<string, UiLayout, Func<ScreenImage, CancellationToken, bool>, CancellationToken, Task<StageSkipResult>>? SkipMainTrack { get; init; }
    private readonly IGgeaLog _log;

    public ApConsumptionService(
        StageService stageService,
        StageSkipService skipService,
        IGgeaLog log) : this(stageService, skipService.SkipDailyHardAsync, log)
    {
        SkipMainTrack = (serial, layout, check, ct) => skipService.SkipDailyTrackAsync(serial, layout, check, ct, mainTrack: true);
    }

    internal ApConsumptionService(StageService stageService,
        Func<string, UiLayout, CancellationToken, Task<StageSkipResult>> skip, IGgeaLog log)
    {
        _stageService = stageService;
        _skip = skip;
        _log = log;
    }

    /// <summary>兼容独立调用：把普通计划包装为一次性任务链后执行。</summary>
    public Task<ApConsumptionResult> ExecuteAsync(
        string serial,
        IReadOnlyList<ApConsumptionWorkItem> plan,
        UiLayout mainLayout,
        UiLayout stageLayout,
        StageWorkPositionsData positions,
        IReadOnlyList<HardStageEntry> works,
        CancellationToken ct = default)
        => ExecuteAsync(
            serial,
            new ApConsumptionTaskChain(serial, plan),
            mainLayout,
            stageLayout,
            positions,
            works,
            ct);

    /// <summary>
    /// 从任务链当前游标逐个作品执行略过；同一作品内按 HARD 编号倒序。
    /// 可恢复的选关失败会记入当前链并返回主要关卡画布，随后继续下一作品。
    /// </summary>
    public async Task<ApConsumptionResult> ExecuteAsync(
        string serial,
        ApConsumptionTaskChain chain,
        UiLayout mainLayout,
        UiLayout stageLayout,
        StageWorkPositionsData positions,
        IReadOnlyList<HardStageEntry> works,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(chain);
        if (!string.Equals(chain.DeviceSerial, serial, StringComparison.Ordinal))
        {
            return ApConsumptionResult.Fail(L.Text("AP 消耗任务链与当前设备不一致"));
        }

        ct.ThrowIfCancellationRequested();
        chain.ClearInterruption();

        // 业务中断统一保留原因；最终汇总不能覆盖成只有“成功 0、失败 0、未执行 N”。
        ApConsumptionResult Interrupt(string message)
        {
            chain.MarkInterrupted(message);
            _log.Warn($"AP消耗中断：{message}");
            return ApConsumptionResult.Fail(message);
        }

        var needsHistory = chain.HasHistory;
        if (needsHistory && History is null)
            return Interrupt(L.Text("方案中的历史关卡不可用，请检查历史目录或切换方案。"));
        using var history = needsHistory ? History!.CreateNavigation() : null;
        // 每次调用都由主界面开始；即使游标位于计划中间，恢复的首部作品也必须走完整入口导航。
        var enterFromHome = true;
        var previousWasHistory = false;
        while (chain.CurrentItem is { } item)
        {
            ct.ThrowIfCancellationRequested();
            var index = chain.CurrentIndex;
            var targets = item.SelectedStages.OrderDescending().ToArray();
            var hardNames = string.Join(", ", targets.Select(HardStageEntry.StageLabel));
            var work = item.IsHistory ? null : works.FirstOrDefault(entry => entry.Id == item.WorkId);
            var checkMainTrack = work?.HasExpert == true;
            if (item.Expert && !checkMainTrack || checkMainTrack && SkipMainTrack is null)
                return Interrupt(L.Text("当前作品未配置 EXPERT，已停止略过。"));
            var category = item.IsHistory ? L.Text("历史关卡") + " " : string.Empty;
            _log.Info($"AP消耗 {index + 1}/{chain.Count}: {category}{item.Work}（{hardNames}）");

            // 两张地图有同号作品。跨目录时先退出原作品，不能沿用另一张地图的画布、标题或选关记录。
            if (!enterFromHome && previousWasHistory != item.IsHistory)
            {
                _stageService.Context.Invalidate();
                await History!.RequireHome(serial, ct);
                enterFromHome = true;
            }
            previousWasHistory = item.IsHistory;
            Task<StageNavigationResult> OpenWorkAsync() => item.IsHistory
                ? history!.OpenAsync(serial, mainLayout, stageLayout, item.WorkId, ct)
                : enterFromHome
                    ? _stageService.EnterWorkPageAsync(serial, mainLayout, stageLayout, positions, works, item.WorkId, ct: ct)
                    : _stageService.SwitchWorkAsync(serial, stageLayout, positions, works, item.WorkId, ct);

            var stageResult = await OpenWorkAsync();
            enterFromHome = false;
            if (!stageResult.Success)
            {
                // 未解锁是已确认的业务状态，不是识别失败。Logo 导航可能直接从详情页
                // 开始，尚无画布偏移；下一作品会重新识图，不能因旧坐标不可靠而中断队列。
                if (stageResult.Failure == StageNavigationFailure.WorkStageLocked)
                {
                    _log.Warn($"{item.Work} 尚未解锁，跳过并继续下一个作品");
                    chain.MarkCurrentLocked();
                    continue;
                }

                if (!item.IsHistory &&
                    stageResult.Failure is StageNavigationFailure.NormalStageIncomplete or StageNavigationFailure.TitleNotRecognized &&
                    _stageService.Context.PageState == StagePageState.MainStageCanvas &&
                    _stageService.Context.IsReliable)
                {
                    if (stageResult.Failure == StageNavigationFailure.NormalStageIncomplete)
                    {
                        _log.Info($"{item.Work} 普通关尚未通关，跳过并继续下一个作品");
                        chain.MarkCurrentCompleted();
                    }
                    else
                    {
                        _log.Warn($"{item.Work} 当前关卡无法确认，记录失败并继续下一个作品");
                        chain.MarkCurrentFailed(stageResult.Message);
                    }
                    continue;
                }

                return Interrupt(L.Format($"进入 {item.Work} 失败: {stageResult.Message}"));
            }

            if (!item.IsHistory && work is null)
            {
                return Interrupt(L.Format($"作品配置缺失: id={item.WorkId}"));
            }

            // 有 EXPERT 的作品进场时允许尚未选中 HARD，随后仍须从轨道确认已通过的目标。
            if (work is { HasExpert: false } && _stageService.Context.CurrentHardIndex is null)
            {
                var observed = await _stageService.ReadCurrentHardStageAsync(serial, stageLayout, work, ct);
                if (!observed.Success || observed.HardIndex is not int confirmed)
                    return Interrupt(L.Format($"无法确定 {item.Work} 当前 HARD 关卡"));
                _stageService.Context.SetWorkStageList(serial, _stageService.Context.Mode, work.Id, confirmed);
            }

            // 入场时可能停在 HARD 1。保留计划中的所有目标，由选关流程逐关核对实际通关状态。
            foreach (var target in targets)
            {
                ct.ThrowIfCancellationRequested();
                var label = HardStageEntry.StageLabel(target);
                // 结算后意外回主页时只接续剩余目标，不能从作品开头重跑已提交的批次。
                if (enterFromHome)
                {
                    var reopened = await OpenWorkAsync();
                    if (!reopened.Success)
                        return Interrupt(L.Format($"进入 {item.Work} 失败: {reopened.Message}"));
                    if (work is { HasExpert: false } && _stageService.Context.CurrentHardIndex is null)
                        return Interrupt(L.Format($"无法确定 {item.Work} 当前 HARD 关卡"));
                    enterFromHome = false;
                }
                _log.Info($"{item.Work}: 选中 {label}");

                var selectResult = item.IsHistory
                    ? await history!.SelectAsync(target, ct)
                    : await _stageService.SelectHardStageAsync(serial, stageLayout, works, item.WorkId, target, ct);
                if (!selectResult.Success)
                {
                    // 已确认未通关的节点只跳过本关。识别不明仍按选关失败处理，不能静默略过整个作品。
                    if (selectResult.Failure == StageNavigationFailure.WorkStageLocked)
                    {
                        _log.Info(L.Format($"{item.Work} {label} 尚未通关，跳过该关卡。"));
                        continue;
                    }

                    var failureMessage = L.Format($"{item.Work} {label} 选中失败: {selectResult.Message}");
                    if (item.IsHistory) return Interrupt(failureMessage);
                    var returnResult = await _stageService.ReturnCurrentWorkToCanvasAsync(
                        serial,
                        stageLayout,
                        positions,
                        item.WorkId,
                        ct);
                    if (!returnResult.Success)
                    {
                        return Interrupt(
                            L.Format($"{failureMessage}；返回主要关卡画布失败: {returnResult.Message}"));
                    }

                    chain.MarkCurrentFailed(failureMessage);
                    _log.Warn($"{failureMessage}；已返回主要关卡画布并继续下一个作品");
                    break;
                }

                // HARD 与 EX 共用略过按钮。即便只选 HARD，也不能在画面切到 EX 后沿用先前的选关结果。
                var skipResult = checkMainTrack
                    ? await SkipMainTrack!(serial, stageLayout,
                        (frame, token) => _stageService.IsPassedMainTargetSelected(frame, work!, target, stageLayout, token), ct)
                    : item.IsHistory
                    ? await History!.Skip(serial, stageLayout, history!.IsExpectedHard, ct)
                    : await _skip(serial, stageLayout, ct);
                // 按轨道核验的关卡还须核对结算后的余次，仅恢复选中态不足以证明本批扣减正确。
                if (skipResult.AwaitingStageConfirmation && !item.IsHistory && !checkMainTrack)
                    _log.Warn(L.Format($"{item.Work} {label} 已结算，重新确认当前关卡。"));
                else if (!skipResult.Success)
                {
                    if (skipResult.IsApInsufficient && !skipResult.AwaitingStageConfirmation)
                    {
                        chain.CompleteForInsufficientAp(L.Format($"{item.Work} AP不足，消耗AP任务结束"));
                        break;
                    }

                    if (skipResult.IsUnavailable)
                    {
                        _log.Warn(
                            $"{item.Work} {label} 略过不可用（次数上限），继续处理下一个任务");
                        continue;
                    }

                    var reason = L.Format($"{item.Work} {label} 略过失败: {skipResult.Message}");
                    if (skipResult.DailyApBudgetUnreadable || skipResult.AwaitingStageConfirmation && skipResult.IsApInsufficient)
                    {
                        chain.MarkCurrentFailed(reason);
                        chain.MarkInterrupted(reason);
                        _log.Warn(reason);
                        return ApConsumptionResult.CompletedWithFailures(reason);
                    }
                    return Interrupt(reason);
                }

                if (skipResult.SettledAtHome)
                {
                    _stageService.Context.Invalidate();
                    enterFromHome = true;
                    _log.Info($"{item.Work} {label} 已结算并返回主界面，后续目标从主页进入。");
                }
                else
                {
                    var confirmResult = item.IsHistory
                        ? await history!.ConfirmAsync(target, ct)
                        : await _stageService.ConfirmCurrentHardStageAsync(serial, stageLayout, work!, target, ct);
                    if (!confirmResult.Success)
                        return Interrupt(L.Format($"{item.Work} {label} 略过后状态确认失败: {confirmResult.Message}"));
                }

                _log.Info($"{item.Work} {label} 略过成功");
                if (skipResult.IsApInsufficient || skipResult.RemainingAp == 0)
                {
                    if (target == targets[^1]) chain.MarkCurrentCompleted();
                    chain.CompleteForInsufficientAp(L.Format($"{item.Work} AP不足，消耗AP任务结束"));
                    break;
                }
            }

            // 选关失败时已记录失败并推进游标；成功完成全部目标时才在此记录成功。
            if (chain.CurrentItem == item)
            {
                chain.MarkCurrentCompleted();
            }
        }

        var summary = chain.GetExecutionSummary();
        return chain.FailureCount == 0
            ? ApConsumptionResult.Ok(summary)
            : ApConsumptionResult.CompletedWithFailures(summary);
    }
}
