using GGEA.App.Automation;
using GGEA.App.Localization;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed partial class StageSkipService
{
    internal async Task<StageSkipResult> SkipDailyHardAsync(string serial, UiLayout layout, CancellationToken ct)
    {
        var stage = await _automation.CaptureScreenAsync(serial, ct);
        return await SkipCurrentCoreAsync(serial, layout, ct, dailyStage: stage);
    }

    /// <summary>历史 HARD 使用当天可用次数和当前体力的较小值，所有授权点击的证据来自同一张关卡截图。</summary>
    internal Task<StageSkipResult> SkipDailyHistoryAsync(string serial, UiLayout layout,
        Func<ScreenImage, CancellationToken, bool> isExpectedHard, CancellationToken ct)
        => SkipDailyTrackAsync(serial, layout, isExpectedHard, ct, mainTrack: false);

    /// <summary>历史 HARD 和有 EXPERT 的主线作品都须在略过按钮所在帧重新核对关卡及余次。</summary>
    internal async Task<StageSkipResult> SkipDailyTrackAsync(string serial, UiLayout layout,
        Func<ScreenImage, CancellationToken, bool> isExpectedHard, CancellationToken ct, bool mainTrack)
    {
        ArgumentNullException.ThrowIfNull(isExpectedHard);
        if (string.IsNullOrWhiteSpace(_options.SkipResultTemplatePath))
            return StageSkipResult.Fail(L.Text("未配置略过结果识别素材，不能用固定等待确认执行结果。"));

        var budget = new StageSkipBudget(_automation.GlobalScreens.TextOcr, _automation.Resources, isExpectedHard);
        var skip = layout.Require("stageSkip", "关卡布局缺少 stageSkip");
        var buttons = new StageEntryButtonRecognizer();
        var matcher = new TemplateMatcher();
        var limit = string.IsNullOrWhiteSpace(_options.SkipCountLimitTemplatePath)
            ? null : LoadPostSkipTemplate(_options.SkipCountLimitTemplatePath);
        var area = new Roi(skip.CenterX - 170, skip.CenterY - 65, 340, 130);
        var label = _automation.Resources.Resolve("resources/templates/stage/event/button_skip.png");
        var common = _automation.Resources.Resolve("resources/templates/common/skip.png");
        var deadline = _automation.ActiveTickCount + GameTiming.ShortRecognitionTimeoutMs;
        ScreenImage stage;
        var unreadable = false;
        do
        {
            stage = await _automation.CaptureScreenAsync(serial, ct);
            if (!await Task.Run(() => budget.OnStage(stage, ct), ct)) continue;
            if (limit is not null && MatchCountLimit(stage, limit,
                    layout.Require("skipCountLimit", "关卡布局缺少 skipCountLimit").Roi, matcher, ct) is not null)
                return StageSkipResult.Fail("略过不可用（次数上限）", isUnavailable: true);
            var before = await Task.Run(() => budget.ReadConfirmedStage(stage, hard: true, ct), ct);
            unreadable = before is null;
            if (before is null) continue;
            if (before.Remaining == 0)
                return StageSkipResult.Fail("略过不可用（次数上限）", isUnavailable: true);
            var count = before.CountFor(before.Remaining);
            if (count == 0) return StageSkipResult.ApInsufficient(L.Text("剩余 AP 不足一次略过。"));
            // 日文沿用通用略过素材的文字。即使从灰色素材取字，当前按钮也必须是可用的蓝色。
            var button = buttons.MatchBlueLabel(stage, label, area, .90, ct) ??
                buttons.MatchBlueLabel(stage, common, area, .90, ct);
            if (button is null) continue;
            await _automation.TapAsync(serial, button.CenterX, button.CenterY, ct);
            return await ExecuteBudgetedDialogAsync(serial, layout, budget, before, count, hard: true, ct, null, daily: true);
        } while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct,
                     _automation.ActiveTickCount));

        await _automation.GlobalScreens.CheckAbnormalScreenAsync(stage, ct);
        if (unreadable)
        {
            budget.ReadStage(stage, hard: true, ct, trace: _log.Warn);
            return StageSkipResult.Fail(L.Text("无法确认关卡体力、单次消耗或可用次数。")) with { DailyApBudgetUnreadable = true };
        }
        return StageSkipResult.Fail(mainTrack ? L.Text("未确认目标主线关卡通关或略过按钮不可用，已停止略过。")
            : L.Text("未确认目标历史 HARD 关卡或可用的略过按钮，已停止略过。"));
    }

    /// <summary>标准关卡从实际余额和单价计算批次上限。关卡页、弹窗调数及结算各自核对新帧。</summary>
    internal async Task<StageSkipResult> SkipWithinBudgetAsync(string serial, UiLayout layout, StageSkipBudget budget,
        int needed, bool hard, CancellationToken ct, CaptureRequestBudget? capture = null, Func<bool>? isRequestCurrent = null)
    {
        if (string.IsNullOrWhiteSpace(_options.SkipResultTemplatePath))
            return StageSkipResult.Fail(L.Text("未配置略过结果识别素材，不能用固定等待确认执行结果。"));
        if (needed < 1) throw new ArgumentOutOfRangeException(nameof(needed));
        // 请求出击回退到 BOSS 等关卡时也有每日上限。普通关允许没有计数器，弹窗再核对可调范围。
        if (!await IsSkipEnabledAsync(serial, layout, ct))
            return StageSkipResult.Fail("略过不可用（次数上限）", isUnavailable: true);
        var before = await StableObservation.FirstAsync(async () => budget.ReadStage(
            await _automation.CaptureScreenAsync(serial, ct), hard, ct, checkNormalLimit: true),
            GameTiming.RecognitionTimeoutMs, ct);
        if (before is null) return StageSkipResult.Fail(L.Text("无法确认关卡体力、单次消耗或可用次数。"));
        if (before.Remaining == 0) return StageSkipResult.Fail("略过不可用（次数上限）", isUnavailable: true);
        var count = before.CountFor(needed);
        if (capture is not null)
        {
            count = Math.Min(count, capture.RemainingAp / before.Cost);
            if (before.Remaining == int.MaxValue) count = Math.Min(count, 1);
        }
        if (count == 0)
            return StageSkipResult.ApInsufficient(L.Text("剩余 AP 不足一次略过。"));

        var skip = layout.Require("stageSkip", "关卡布局缺少 stageSkip");
        await _automation.TapAsync(serial, skip.CenterX, skip.CenterY, ct);
        return await ExecuteBudgetedDialogAsync(serial, layout, budget, before, count, hard, ct, capture, isRequestCurrent: isRequestCurrent);
    }

    private async Task<StageSkipResult> FailBudgetReadAsync(string serial, string reason, bool daily, CancellationToken ct)
    {
        var failure = StageSkipResult.Fail(reason);
        // 委托由本栏恢复统一取消并逐层返回，避免此处和列表恢复先后点击同一张旧帧。
        if (!daily) return failure;
        // 每日 AP 收尾的余量不可读时，只取消新帧中已确认的略过窗口，由队列恢复主界面。
        var reader = _executionDialog ?? new SkipExecutionDialogRecognizer();
        var pending = await StableObservation.FirstAsync(async () =>
            reader.Recognize(await _automation.CaptureScreenAsync(serial, ct), ct),
            GameTiming.ShortRecognitionTimeoutMs, ct);
        if (pending is not null)
            await _automation.TapAsync(serial, pending.Cancel.CenterX, pending.Cancel.CenterY, ct);
        return failure with { DailyApBudgetUnreadable = true };
    }

    private async Task<StageSkipResult> ExecuteBudgetedDialogAsync(string serial, UiLayout layout,
        StageSkipBudget budget, StageSkipBudget.Stage before, int count, bool hard, CancellationToken ct,
        CaptureRequestBudget? capture, SkipExecutionDialog? openDialog = null, bool daily = false, bool rejected = false, Func<bool>? isRequestCurrent = null)
    {
        var dialogReader = _executionDialog ?? new SkipExecutionDialogRecognizer();
        int? lastSelected = null;
        bool? canIncrease = null;
        Task<SkipExecutionDialog?> Observe(int? expected) => StableObservation.FirstAsync(async () =>
        {
            var screen = await _automation.CaptureScreenAsync(serial, ct);
            var dialog = dialogReader.Recognize(screen, ct);
            if (dialog is null || budget.Selected(screen, ct) is not int value || value < 1) return null;
            lastSelected = value;
            if (expected.HasValue && value != expected) return null;
            // 需要增加才看右箭头。触摸光效或过渡遮挡时等新帧，不把未知状态当成到顶。
            if (value < count && (!daily || expected.HasValue))
            {
                canIncrease = SkipExecutionDialogRecognizer.CanIncrease(screen);
                if (!canIncrease.HasValue) return null;
            }
            return dialog;
        }, GameTiming.RecognitionTimeoutMs, ct);

        var current = openDialog ?? await Observe(null);
        if (current is null && lastSelected is not null)
            return await FailBudgetReadAsync(serial, L.Format($"未能确认略过加次按钮状态，当前 {lastSelected} 次，目标 {count} 次。"), daily, ct);
        if (openDialog is not null) lastSelected = budget.Selected(openDialog.Screen, ct);
        if (current is null || lastSelected is not int selected || selected < 1)
            return await FailBudgetReadAsync(serial, L.Text("未能确认略过次数和执行弹窗。"), daily, ct);
        if (daily)
        {
            // 游戏已限定 HARD 余次。回复窗口关闭后不重发刚被拒绝的批次。
            count = Math.Min(count, selected);
            if (rejected && count == selected) return await FailBudgetReadAsync(serial, L.Text("略过次数或 AP 预览未通过核对。"), daily, ct);
        }
        if (count == 0)
        {
            await _automation.TapAsync(serial, current.Cancel.CenterX, current.Cancel.CenterY, ct);
            return StageSkipResult.ApInsufficient(L.Text("剩余 AP 不足一次略过。"));
        }
        // 普通关卡可能记住很大的次数；回到 1 后逐次增加，每次都读回期望值。
        if (selected > count && selected - count > count)
        {
            await _automation.TapAsync(serial, 630, 477, ct);
            current = await Observe(1);
            selected = 1;
        }
        bool reachedDialogLimit = false;
        while (current is not null && selected != count)
        {
            var increase = selected < count;
            if (increase && canIncrease is not true)
            {
                if (canIncrease is null)
                    return await FailBudgetReadAsync(serial, L.Format($"未能确认略过加次按钮状态，当前 {selected} 次，目标 {count} 次。"), daily, ct);
                _log.Info(L.Format($"略过已达本关上限，本批从 {count} 次调整为 {selected} 次。"));
                count = selected;
                reachedDialogLimit = true;
                break;
            }
            await _automation.TapAsync(serial, increase ? 1157 : 759, 477, ct);
            selected += increase ? 1 : -1;
            current = await Observe(selected);
        }
        if (current is null)
            return await FailBudgetReadAsync(serial, L.Format($"略过调数超时，期望 {selected} 次，最后读到 {lastSelected} 次。"), daily, ct);
        if (budget.OriginalAp(current.Screen, ct) is not int ap ||
            !before.MatchesPreviewBalance(ap) ||
            budget.ProjectedAp(current.Screen, ct) != ap - (long)count * before.Cost || ap < (long)count * before.Cost)
            return await FailBudgetReadAsync(serial, L.Text("略过次数或 AP 预览未通过核对。"), daily, ct);

        _log.Info(L.Format($"本批略过 {count} 次，当前 AP {ap}，每次消耗 {before.Cost}。"));
        // 夺取委托的 AP 预算只在最终确认后扣除，结果丢失也不重发执行。
        if (isRequestCurrent?.Invoke() == false || capture?.TryReserve(count * before.Cost) == false)
        {
            await _automation.TapAsync(serial, current.Cancel.CenterX, current.Cancel.CenterY, ct);
            return StageSkipResult.Fail(L.Text("委托已刷新。"), isUnavailable: true);
        }
        await _automation.TapAsync(serial, current.ExecuteTapX, current.Execute.CenterY, ct);
        // 未耗尽时按钮仍亮。确认扣减后的次数，读取结算后的实际体力以涵盖升级回复。
        int? remainingAp = null;
        bool Returned(ScreenImage f, CancellationToken token)
        {
            if (!budget.OnStage(f, token)) return false;
            var after = budget.ReadConfirmedStage(f, hard, token, checkNormalLimit: true);
            if (after is not null)
            {
                if (after.Cost != before.Cost) return false;
                if (before.Remaining == int.MaxValue || after.Remaining == before.Remaining - count)
                {
                    remainingAp = after.ApCapped ? null : after.Ap;
                    return true;
                }
                // 有明确的余次读数时必须与本批扣减相符。
                if (after.Remaining != int.MaxValue) return false;
            }
            // 关卡页未读到余次、弹窗确认已到顶时，结算后的上限暗态也能确认返回。
            bool usedLast = before.Remaining == count || (before.Remaining == int.MaxValue && reachedDialogLimit);
            if (!usedLast || string.IsNullOrEmpty(_options.SkipCountLimitTemplatePath)) return false;
            var limited = MatchCountLimit(f, LoadPostSkipTemplate(_options.SkipCountLimitTemplatePath),
                layout.Require("skipCountLimit", "关卡布局缺少 skipCountLimit").Roi, new TemplateMatcher(), token) is not null;
            if (limited && daily)
            {
                var balance = budget.ReadBalance(f, token);
                if (balance is null) return false;
                remainingAp = balance.Value.Capped ? null : balance.Value.Ap;
            }
            return limited;
        }
        var result = await CompleteExecutedSkipCoreAsync(serial, layout, _executionDialog is null || capture is not null ? null : current, ct, Returned,
            capture is null ? null : (frame, token) => capture.ReadRewards(frame, count, _automation.GlobalScreens.TextOcr, token),
            daily: daily, stageReader: budget);
        if (!result.Success && !result.AwaitingStageConfirmation) return result;
        // 优先用结算后的实测余额（可能升级回体）。已结算却离开关卡时，仅用已复核过的扣减预览停止末批，
        // 不把预览记成实测余额，也不据此继续消费。
        var stopAtPreview = (result.SettledAtHome || result.AwaitingStageConfirmation) &&
            remainingAp is null && ap - (long)count * before.Cost < before.Cost;
        return result with { ExecutedCount = count, RemainingAp = remainingAp,
            IsApInsufficient = daily && (remainingAp < before.Cost || stopAtPreview) };
    }
}
