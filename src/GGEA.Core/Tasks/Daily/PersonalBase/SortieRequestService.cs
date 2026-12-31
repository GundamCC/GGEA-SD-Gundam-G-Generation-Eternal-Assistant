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

    // 挑战正常结束和本栏异常退出使用同一组页面证据，其他页面的通用返回箭头不能单独授权点击。
    internal TemplateMatchResult? FindStageBack(ScreenImage frame, CancellationToken ct) =>
        _back.Match(_matcher, frame, .90, new(0, 0, 220, 130), ct) is { } back &&
        _budget.OnStage(frame, ct, forReturn: true) ? back : null;

    internal async Task<(int Units, int SpentAp)> CaptureAsync(string serial, SortieOrder order, long refresh, CancellationToken ct, Func<bool>? isRequestCurrent = null)
    {
        var budget = new CaptureRequestBudget(refresh, CaptureApLimit);
        var units = await RunAsync(serial, order, ct, budget, isRequestCurrent);
        return (units, CaptureApLimit - budget.RemainingAp);
    }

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
            var back = await StableObservation.FirstAsync(async () =>
            {
                var frame = await automation.CaptureScreenAsync(serial, ct);
                return FindStageBack(frame, ct);
            }, GameTiming.RecognitionTimeoutMs, ct)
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
        // BOSS 等普通关也可能有日限。每个序号只尝试一批，换关后只补已核实结算之外的缺口。
        while (node is { Position: { } position } && done < needed && isRequestCurrent?.Invoke() != false)
        {
            bool hard = position.Kind == WorkStageKind.Hard;
            bool expert = position.Kind == WorkStageKind.Expert;
            if (!hard && !expert && (!node.HasPassed || position.Kind is not (WorkStageKind.Normal or WorkStageKind.Boss or WorkStageKind.SideStory))) break;
            stages.Context.SetWorkStageList(serial, StageMapMode.Main, work.Id, hard ? position.Number : null);
            if (!expert && node.HasPassed)
            {
                // 入场动画可能切回 EX，读取略过次数时须确认仍选中已通关的目标 HARD。
                var budget = hard && work.HasExpert
                    ? new StageSkipBudget(ocr, automation.Resources,
                        (frame, token) => stages.IsPassedMainTargetSelected(frame, work, position.Number, layout, token))
                    : _budget;
                var batch = await skip.SkipWithinBudgetAsync(serial, layout, budget, needed - done, hard, ct, isRequestCurrent: isRequestCurrent);
                if (batch.SettledAtHome || (!batch.Success && !batch.IsUnavailable)) throw new InvalidOperationException(batch.Message);
                if (batch.Success) done += batch.ExecutedCount;
                if (isRequestCurrent?.Invoke() == false || done == needed || batch.IsApInsufficient || batch.RemainingAp == 0) break;
            }
            // EXPERT 1 紧接在最后一个 HARD 右侧。保留 EX 次数，从左邻继续原有的回退流程。
            if (expert || hard && position.Number > 1)
            {
                int targetHard = expert ? work.HardCount : position.Number - 1;
                var selected = await stages.SelectHardStageAsync(serial, layout, works, work.Id, targetHard, ct);
                if (!selected.Success) throw new InvalidOperationException(selected.Message);
                node = await stages.ReadRequestNodeAsync(serial, work, ct);
                if (node?.Position is not { Kind: WorkStageKind.Hard } next || next.Number != targetHard) throw UnexpectedStage();
                continue;
            }
            // 结算后轨道可能重新居中。原节点只给出作品内序号，点击位置和选中结果均重新读取。
            if (position.OverallIndex <= 1) break;
            node = await stages.SelectRequestStageAsync(serial, work, position.OverallIndex - 1, ct, isRequestCurrent);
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
            // EXPERT 的次数独立保留给玩家勾选的 AP 方案，不把它当作普通夺取关卡。
            if (node.HasPassed && node.Kind != WorkStageKind.Expert)
            {
                var reward = await StableObservation.FirstAsync(async () =>
                {
                    var frame = await automation.CaptureScreenAsync(serial, ct);
                    return _budget.OnStage(frame, ct) ? new StageReward(capture.OffersCapture(frame, ct)) : null;
                }, GameTiming.RecognitionTimeoutMs, ct) ?? throw new InvalidOperationException(L.Text("无法确认夺取委托选关页的报酬栏。"));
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
        var digits = await StableObservation.FirstAsync(async () =>
        {
            var frame = await automation.CaptureScreenAsync(serial, ct);
            if (!_budget.OnStage(frame, ct)) return null;
            var number = numbers.Recognize(frame, new(left, 620, x + 65 - left, 170), x, ct);
            return number.Number == expected && number.Region.HasValue ? number : null;
        }, GameTiming.RecognitionTimeoutMs, ct)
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
