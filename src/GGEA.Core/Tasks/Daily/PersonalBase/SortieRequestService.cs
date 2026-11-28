using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.Logging;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>从挑战直达的作品关卡开始，按委托剩余量略过。消费和奖励结算与每日 AP 共用。</summary>
public sealed class SortieRequestService(AutomationService automation, StageService stages, StageSkipService skip,
    UiLayout layout, IReadOnlyList<HardStageEntry> works, OnnxTextRecognizer ocr, IGgeaLog log)
{
    private readonly StageSkipBudget _budget = new(ocr, automation.Resources);
    private readonly TemplateImages _back = new("resources/templates/stage/history_back.png");
    private readonly TemplateMatcher _matcher = new();

    public int CaptureApLimit { get; init; } = AppConfig.DefaultCaptureApLimit;

    internal Task<int> CaptureAsync(string serial, SortieOrder order, long refresh, CancellationToken ct, Func<bool>? isRequestCurrent = null) =>
        RunAsync(serial, order, ct, new CaptureRequestBudget(refresh, CaptureApLimit), isRequestCurrent);

    internal async Task<int> RunAsync(string serial, SortieOrder order, CancellationToken ct, CaptureRequestBudget? capture = null, Func<bool>? isRequestCurrent = null)
    {
        var key = int.Parse(order.Offer.SeriesId, System.Globalization.CultureInfo.InvariantCulture);
        // 作品配置提供换关需要的关卡数量。这里只按配置键查表，挑战入口已选定作品。
        var file = FormattableString.Invariant($"logo_l_series_{key:D4}.webp");
        var work = works.SingleOrDefault(w => w.Screenshot == file) ??
            throw new InvalidOperationException(L.Format($"{order.Offer.Title}：作品 {key} 未配置关卡。"));
        var needed = order.Offer.Amount - order.Progress;
        stages.Context.Invalidate();
        try
        {
            log.Info(L.Format($"{order.Offer.Title}：作品 {key}，当前进度 {order.Progress}/{order.Offer.Amount}。"));
            await WaitForStageAsync(serial, order.Offer.Title, ct);
            int done = capture is null
                ? await RunSortieStagesAsync(serial, work, needed, ct, isRequestCurrent)
                : await CaptureStagesAsync(serial, work, needed, capture, ct, isRequestCurrent);
            var back = await StableObservation.WaitAsync(async () =>
            {
                var frame = await automation.CaptureScreenAsync(serial, ct);
                return _budget.OnStage(frame, ct) ? _back.Match(_matcher, frame, .90, new(0, 0, 220, 130), ct) : null;
            }, (a, b) => a.Region == b.Region, GameTiming.RecognitionTimeoutMs, ct)
                ?? throw new InvalidOperationException(L.Format($"{order.Offer.Title}：返回委托前未找到选关页的返回按钮。"));
            await automation.TapAsync(serial, back.CenterX, back.CenterY, ct);
            if (capture is null) log.Info(L.Format($"请求出击本轮完成 {done} 次。"));
            return done;
        }
        finally { stages.Context.Invalidate(); }
    }

    private async Task WaitForStageAsync(string serial, string title, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + GameTiming.RecognitionTimeoutMs;
        do
        {
            var frame = await automation.CaptureScreenAsync(serial, ct);
            if (_budget.OnStage(frame, ct)) return;
            await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
        } while (Environment.TickCount64 < deadline);
        throw new InvalidOperationException(L.Format($"{title}：点击挑战后未识别到选关页。"));
    }

    private async Task<int> RunSortieStagesAsync(string serial, HardStageEntry work, int needed, CancellationToken ct, Func<bool>? isRequestCurrent)
    {
        int done = 0;
        var node = await stages.ReadRequestNodeAsync(serial, work, ct);
        // 已经解锁的较低编号 HARD 可以分摊超过单关日限的委托。
        while (node is { Kind: WorkStageKind.Hard, Number: int hard, Position: not null } && done < needed && isRequestCurrent?.Invoke() != false)
        {
            stages.Context.SetWorkStageList(serial, StageMapMode.Main, work.Id, hard);
            if (node.HasPassed)
            {
                var batch = await skip.SkipWithinBudgetAsync(serial, layout, _budget, needed - done, true, ct, isRequestCurrent: isRequestCurrent);
                if (!batch.Success && !batch.IsUnavailable) throw new InvalidOperationException(batch.Message);
                done += batch.ExecutedCount;
                if (isRequestCurrent?.Invoke() == false || done == needed || batch.IsApInsufficient || batch.RemainingAp == 0) break;
            }
            if (hard == 1)
            {
                // 所有 HARD 次数用完时，选中紧邻的普通关卡并核对其编号和已通关状态。
                var start = StageSlotPlanner.GetViewportStart(work.NormalCount, work.HardCount, hard, work.SideStories);
                int target = StageSlotPlanner.GetOverallIndex(work.NormalCount, 1, work.SideStories) - 1;
                if (!StageSlotPlanner.TryGetVisibleSlot(start, target, out var index)) break;
                var slot = layout.Require($"stageSlot{index}", "关卡布局缺少普通关卡槽位");
                await automation.TapAsync(serial, slot.CenterX, slot.CenterY, ct);
                await stages.ConfirmBeforeHardAsync(serial, work, ct);
                node = await stages.ReadRequestNodeAsync(serial, work, ct);
                if (node?.Position?.OverallIndex != target) throw UnexpectedStage();
                break;
            }
            var selected = await stages.SelectHardStageAsync(serial, layout, works, work.Id, hard - 1, ct);
            if (!selected.Success) throw new InvalidOperationException(selected.Message);
            node = await stages.ReadRequestNodeAsync(serial, work, ct);
            if (node?.Kind != WorkStageKind.Hard || node.Number != hard - 1) throw UnexpectedStage();
        }
        if (isRequestCurrent?.Invoke() != false && done < needed && node is { HasPassed: true, Kind: WorkStageKind.Normal or WorkStageKind.Boss or WorkStageKind.SideStory })
        {
            var batch = await skip.SkipWithinBudgetAsync(serial, layout, _budget, needed - done, false, ct, isRequestCurrent: isRequestCurrent);
            if (!batch.Success && !batch.IsUnavailable) throw new InvalidOperationException(batch.Message);
            done += batch.ExecutedCount;
        }
        return done;
    }

    // 当前关卡次数用完或没有夺取奖励时才向左移动。两种难度共用同一预算和奖励计数。
    private async Task<int> CaptureStagesAsync(string serial, HardStageEntry work, int needed,
        CaptureRequestBudget capture, CancellationToken ct, Func<bool>? isRequestCurrent)
    {
        var node = await ConfirmCaptureNodeAsync(serial, work, null, ct);
        using var numbers = new OnnxStageNumberRecognizer(ocr);
        int units = 0;
        while (isRequestCurrent?.Invoke() != false && units < needed && capture.RemainingAp > 0)
        {
            int currentIndex = node.Position!.OverallIndex;
            if (node.HasPassed)
            {
                var reward = await StableObservation.WaitAsync(async () =>
                {
                    var frame = await automation.CaptureScreenAsync(serial, ct);
                    return _budget.OnStage(frame, ct) ? new StageReward(capture.OffersCapture(frame, ct)) : null;
                }, (a, b) => a == b, GameTiming.RecognitionTimeoutMs, ct) ?? throw new InvalidOperationException(L.Text("无法确认夺取委托选关页的报酬栏。"));
                if (reward.HasCapture)
                {
                    var batch = await skip.SkipWithinBudgetAsync(serial, layout, _budget, needed - units,
                        node.Kind == WorkStageKind.Hard, ct, capture, isRequestCurrent);
                    if (isRequestCurrent?.Invoke() == false) break;
                    if (batch.Success)
                    {
                        var gained = batch.CapturedUnits ?? throw new InvalidOperationException(L.Text("无法核对略过结算的夺取数量。"));
                        units += gained;
                        log.Info(L.Format($"本批略过 {batch.ExecutedCount} 次，奖励页确认夺取 {gained} 台。"));
                        if (units >= needed || capture.RemainingAp == 0 || batch.RemainingAp == 0) break;
                        // 结算转场后须确认仍选中同一个节点，才能继续消费或向左换关。
                        node = await ConfirmCaptureNodeAsync(serial, work, currentIndex, ct);
                        continue;
                    }
                    if (!batch.IsUnavailable) throw new InvalidOperationException(batch.Message);
                }
            }
            if (currentIndex == 1) break;
            node = await SelectPreviousAsync(serial, work, node, numbers, ct);
        }
        return units;
    }

    private async Task<StageNodeRecognition> SelectPreviousAsync(string serial, HardStageEntry work,
        StageNodeRecognition current, OnnxStageNumberRecognizer numbers, CancellationToken ct)
    {
        int target = current.Position!.OverallIndex - 1;
        // 轨道可以偏移。以双帧确认的光圈为锚点，只有实际读到左邻编号才点击。
        const int nodeSpacing = 190;
        if (current.CenterX - nodeSpacing < StageService.StagePedestalMargin)
        {
            current = await ConfirmCaptureNodeAsync(serial, work, target + 1, ct,
                minCenterX: nodeSpacing + StageService.StagePedestalMargin);
        }
        int x = current.CenterX - nodeSpacing;
        int left = Math.Max(0, x - 65);
        int expected = target <= work.NormalCount ? target : target <= work.NormalCount + work.SideStories
            ? target - work.NormalCount : target - work.NormalCount - work.SideStories;
        var digits = await StableObservation.WaitAsync(async () =>
        {
            var frame = await automation.CaptureScreenAsync(serial, ct);
            if (!_budget.OnStage(frame, ct)) return null;
            var number = numbers.Recognize(frame, new(left, 620, x + 65 - left, 170), x, ct);
            return number.Number == expected && number.Region.HasValue ? number : null;
        }, (a, b) => Math.Abs(a.Region!.Value.CenterX - b.Region!.Value.CenterX) <= 8 &&
            Math.Abs(a.Region.Value.CenterY - b.Region.Value.CenterY) <= 12, GameTiming.RecognitionTimeoutMs, ct)
            ?? throw UnconfirmedNeighbor();
        await automation.TapAsync(serial, digits.Region!.Value.CenterX, digits.Region.Value.CenterY, ct);
        return await ConfirmCaptureNodeAsync(serial, work, target, ct);
    }

    // 入口尚不知道选中序号。只在挑战直达的选关页移动视口一次，移动后仍由原识别器双帧确认。
    // 已知序号（含结算返回和换关）始终绑定原目标；拖动本身不能授权点击或消耗 AP。
    private async Task<StageNodeRecognition> ConfirmCaptureNodeAsync(string serial, HardStageEntry work, int? expected,
        CancellationToken ct, int minCenterX = StageService.StagePedestalMargin)
    {
        var end = Environment.TickCount64 + GameTiming.RecognitionTimeoutMs;
        bool revealed = false;
        do
        {
            var selected = await stages.ReadRequestNodeAsync(serial, work, ct);
            int? observed = selected?.Position?.OverallIndex;
            expected ??= observed;
            if (observed.HasValue && observed == expected && selected!.CenterX >= minCenterX &&
                (!revealed || StageService.IsPedestalVisible(selected.CenterX)) &&
                selected.State != WorkStageNodeState.Unknown)
            {
                if (revealed) stages.LogRevealedStage(selected);
                return selected;
            }

            if (!revealed && (observed is null || (observed == expected && selected!.CenterX < minCenterX)) &&
                _budget.OnStage(await automation.CaptureScreenAsync(serial, ct), ct))
            {
                await stages.RevealLeftStageAsync(serial, ct);
                revealed = true;
                end = Environment.TickCount64 + GameTiming.RecognitionTimeoutMs;
                continue;
            }
            await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
        } while (Environment.TickCount64 < end);
        throw UnconfirmedNeighbor();
    }

    private static InvalidOperationException UnconfirmedNeighbor() => new(L.Text("未能确认夺取委托的相邻关卡。"));
    private sealed record StageReward(bool HasCapture);

    private static InvalidOperationException UnexpectedStage() => new(L.Text("请求出击换关后，选中关卡与目标编号不符。"));
}
