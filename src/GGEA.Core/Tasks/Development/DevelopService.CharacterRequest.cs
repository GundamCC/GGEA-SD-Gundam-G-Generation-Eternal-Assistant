using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed partial class DevelopService
{
    /// <summary>从委托跳转的路线图开始。选作品的基准节点，只开发剩余数量，确认返回路线图后退出到原角色。</summary>
    internal async Task<bool> DevelopForCharacterAsync(string serial, DevelopmentOrder order, DevelopRequest request,
        CancellationToken ct)
    {
        var amount = order.Offer.Amount - order.Progress;
        if (amount is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(order));
        var unitPath = ConfigService.ResolvePath(order.Offer.Template);
        using var portraits = new DevelopmentPreviewPortraits(DevelopmentRequestIndex.BaselineUnitIds);
        request = request with { MatchesPreviewUnit = (frame, token) => portraits.Identify(frame, token).Accepts(order.Offer.UnitId) };
        var title = string.IsNullOrWhiteSpace(request.DevelopTitleTemplatePath)
            ? ConfigService.ResolvePath("resources/templates/develop/title_develop.png") : request.DevelopTitleTemplatePath;
        var verified = await DevelopmentSearchBudget.RunAsync(async token =>
        {
            if (!await WaitForRoadmapAsync(serial, title, request.DevelopLayout, request.TitleThreshold, request.TitleWaitMs,
                    request.RoadmapDisplaySettingsTitleTemplatePath, token, unitPath, "", request.Threshold))
                throw new InvalidOperationException(L.Text("未进入委托开发路线图。"));
            const int firstTabX = 198, firstTabY = 255;
            await _automation.TapAsync(serial, firstTabX, firstTabY, token);
            _log.Info(L.Format($"委托开发：点击左侧第一张路线图 ({firstTabX},{firstTabY})。"));
            await GameTiming.DelayIfPositiveAsync(request.StepDelayMs, token);
            var bulk = await OpenRequestUnitAsync(serial, order.Offer, request, unitPath, title, token);
            return await BatchDevelopment.PrepareAsync(_automation, serial, request, _log.Info, token, bulk);
        }, ct);
        if (!verified) throw new InvalidOperationException(L.Text("委托的批量开发未完成，请查看开发步骤日志。"));
        _log.Info(L.Format($"委托开发 {order.Offer.UnitName} ×{amount}。"));
        await BatchDevelopment.SetVerifiedQuantityAsync(_automation, serial, amount, request, _log.Info, ct);
        var blocked = await SubmitDevelopmentAsync(serial, request, ct, null);
        if (blocked is null)
        {
            await ReturnAfterRequestSubmissionAsync(serial, order, request, ct);
            return true; // 仅表示发出了开发和返回。必须回原委托核对进度后才能报告。
        }
        if (blocked is DevelopResult.InsufficientCoins or DevelopResult.UnitLimitReached or DevelopResult.Unavailable)
        {
            if (!await DevelopmentResourceRecovery.CancelLayersAsync(_automation, serial, 2, _log.Info, ct))
                throw new InvalidOperationException(L.Text("未能退出委托开发预览。"));
        }
        else
            throw new InvalidOperationException(L.Text("委托的批量开发未完成，请查看开发步骤日志。"));

        if (!await WaitForRoadmapAsync(serial, title, request.DevelopLayout, request.TitleThreshold,
                request.DevelopWaitTimeoutMs, "", ct, unitPath, "", request.Threshold, request.BackButtonTemplatePath))
            throw new InvalidOperationException(L.Text("批量开发后未返回路线图。"));
        return false;
    }

    // 第二层执行可能已经扣费。立即观察展示页或已恢复的路线图，旧确认框只等待，绝不补发执行。
    internal async Task ReturnAfterRequestSubmissionAsync(string serial, DevelopmentOrder order, DevelopRequest request,
        CancellationToken ct, RecognitionEvidence? evidence = null)
    {
        RequestDevelopmentExit? exit = null;
        bool roadmapConfirmed = false;
        var confirm = new WaitOptions { Region = RecognitionRegion.BottomButtons, Threshold = .85 };
        var deadline = _automation.ActiveTickCount + request.DevelopWaitTimeoutMs;
        bool skipped = false;
        ScreenImage frame;
        string last;
        try
        {
            do
            {
                frame = await _automation.CaptureScreenAsync(serial, ct);
                if (request.IsRequestCurrent?.Invoke() == false) throw new InvalidOperationException(L.Text("委托已刷新。"));
                if (await _automation.MatchImageAsync(frame, request.ExecuteConfirmTemplatePath, confirm, ct) is not null)
                {
                    roadmapConfirmed = false;
                    last = L.Text("第二层确认框");
                }
                else if (_automation.TapToNext.Recognize(frame, ct) is { } next)
                {
                    last = "TAP TO NEXT";
                    roadmapConfirmed = false;
                    if (!skipped)
                    {
                        await _automation.TapAsync(serial, next.CenterX, next.CenterY, ct);
                        skipped = true;
                        _log.Info($"已点击 TAP TO NEXT: ({next.CenterX},{next.CenterY})");
                        deadline = _automation.ActiveTickCount + request.DevelopWaitTimeoutMs;
                    }
                }
                else
                {
                    exit ??= new RequestDevelopmentExit(_automation, _log, request);
                    var page = await exit.ReadAsync(frame, ct, roadmapConfirmed);
                    if (page is not null) roadmapConfirmed = page.Roadmap;
                    if (page is { Roadmap: true, Button: { } back })
                    {
                        await _automation.TapAsync(serial, back.CenterX, back.CenterY, ct);
                        _log.Info(L.Text("已点击开发路线图的返回按钮，正在核对原委托进度。"));
                        return;
                    }
                    last = L.Text(page?.Page ?? "未识别到开发结果或路线图");
                }
            } while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct, _automation.ActiveTickCount));

            await (evidence ?? _automation.RecognitionEvidence).SaveContextAsync("development-request-result", serial, frame,
                new { order.Offer.UnitId, order.Progress, order.Offer.Amount, skipped, last, request.DevelopWaitTimeoutMs });
            _log.Warn(L.Format($"等待委托开发路线图和返回按钮超时，最后画面为「{last}」。"));
            if (await _automation.GlobalScreens.DiagnoseFailureAsync(serial, ct) is { } reason)
                throw new ConnectionErrorException(reason);
            throw new InvalidOperationException(L.Text("已提交开发，未能确认返回路线图。请先查看原委托进度。"));
        }
        catch (ConnectionErrorException ex)
        {
            throw new ConnectionErrorException($"{ex.Message}，开发结果待确认");
        }
    }

    // 机体立绘命中只授权选点。详情入口才证明游戏收到这次选点，恢复只发生在进入批量开发之前。
    internal async Task<TemplateMatchResult> OpenRequestUnitAsync(string serial, DevelopmentOffer offer,
        DevelopRequest request, string unitPath, string title, CancellationToken ct,
        DevelopmentDiagram? diagram = null, Action<string, byte[]>? record = null)
    {
        var map = DevelopmentMaps.Get(offer.SeriesId);
        diagram ??= map.Diagrams.Single(d => d.Tab == 1 && !d.Ultimate);
        var sprite = DevelopmentMaps.NativeSprite(unitPath);
        if (!map.Diagrams.Contains(diagram) || diagram.FindNode(sprite, offer.UnitId) is null)
            throw new InvalidOperationException(L.Text("目标机体 ID 与该作品分图的节点资料不符。"));
        var wait = BallFactoryService.BulkDevelopmentWait;
        var detailPath = ConfigService.ResolvePath("resources/templates/develop/delivery/unit_detail.png");
        var detailTitle = File.Exists(detailPath) ? new TemplateImages(detailPath) : null;
        using var portrait = DevelopmentDetailArt.For(offer.UnitId);
        var inspection = portrait is null ? null : new DevelopmentLandmarks.DetailInspection();
        bool retriedMap = false;
        for (int attempt = 1; ; attempt++)
        {
            byte[]? selectedFrame = null;
            var initialFrame = await DevelopmentMinimap.ConfirmAsync(_automation, serial, offer.SeriesId, diagram.Id, request.TitleWaitMs, ct);
            var unit = await FindOnRoadmapCoreAsync(serial, unitPath, "", request.MaxDragsPerDirection,
                request.DragDurationMs, request.Threshold, title, request.TitleThreshold, ct, preferLeftEdge: true,
                requestMap: map, selectedDiagram: diagram, targetUnitId: offer.UnitId, onMatchedFrame: png => selectedFrame = png,
                settleDraggedSelection: true, initialFrame: initialFrame, detailInspection: inspection);
            if (unit is null) throw new InvalidOperationException(attempt == 1 ? L.Text("未找到委托指定的基准机体。") :
                L.Format($"仍在路线图，重新查找时未能定位「{offer.UnitName}」。"));
            if (request.IsRequestCurrent?.Invoke() == false) throw new InvalidOperationException(L.Text("委托已刷新。"));
            await _automation.TapAsync(serial, unit.CenterX, unit.CenterY, ct);
            // 先用识别帧的坐标点选，避免大量 PNG 写盘时画布已经继续移动。
            if (selectedFrame is not null) record?.Invoke($"map-{attempt}", selectedFrame);
            _log.Info(L.Format($"已点选「{offer.UnitName}」的候选机体 ({unit.CenterX},{unit.CenterY})，等待机体详情。"));
            var started = Environment.TickCount64;
            var deadline = started + request.DevelopWaitTimeoutMs;
            // 留足切页时间。之后仍清楚显示完整画布时即可恢复，加载中或不明页面继续等到原超时。
            var retryAfter = started + Math.Max(request.StepDelayMs, GameTiming.AnimationSettleMs);
            ScreenImage last;
            bool onMap = false;
            bool savedTitle = false;
            bool closedWrong = false;
            double? lastScore = null;
            bool seenTarget = false;
            do
            {
                var png = await _automation.ScreenshotAsync(serial, ct);
                last = ImageCodec.DecodePng(png);
                var bulk = await _automation.MatchImageAsync(last, request.DevelopAllTemplatePath, wait, ct);
                if (bulk is not null && portrait is null)
                {
                    record?.Invoke($"detail-{attempt}", png);
                    return bulk;
                }
                if (bulk is not null || savedTitle || detailTitle?.MatchesTitle(last, new(0, 0, 720, 155), .85, ct) == true)
                {
                    bool firstDetail = !savedTitle;
                    savedTitle = true;
                    var decision = portrait?.Observe(last, ref lastScore, ct);
                    if (decision == DevelopmentDetailArt.Decision.Target)
                    {
                        seenTarget = true;
                        if (bulk is not null)
                        {
                            record?.Invoke($"detail-{attempt}", png);
                            _log.Info(L.Format($"详情左侧立绘已核对 {offer.UnitId}，匹配 {lastScore:P1}。"));
                            return bulk;
                        }
                    }
                    else if (decision == DevelopmentDetailArt.Decision.Different)
                    {
                        seenTarget = false;
                        var cancelArea = new WaitOptions { Roi = new(550, 920, 410, 158), Threshold = .88 };
                        var cancel = await _automation.MatchImageAsync(last,
                            ConfigService.ResolvePath("resources/templates/develop/delivery/cancel.png"), cancelArea, ct)
                            ?? await _automation.MatchImageAsync(last,
                                ConfigService.ResolvePath("resources/templates/common/button_cancel.png"), cancelArea, ct);
                        if (cancel is not null)
                        {
                            record?.Invoke($"detail-{attempt}", png);
                            await _automation.TapAsync(serial, cancel.CenterX, cancel.CenterY, ct);
                            _log.Warn(L.Format($"「{offer.UnitName}」的详情立绘匹配 {lastScore:P1}，低于 {DevelopmentDetailArt.MinimumScore:P0}，已取消并重新定位。"));
                            if (selectedFrame is null || !inspection!.Reject(unit, selectedFrame))
                                throw new InvalidOperationException(L.Text("再次选中已排除的相似机体。"));
                            closedWrong = true;
                            break;
                        }
                    }
                    if (firstDetail) record?.Invoke($"detail-{attempt}", png);
                }
                if (!savedTitle && !retriedMap && Environment.TickCount64 >= retryAfter &&
                    (onMap = await IsOpenRequestCanvasAsync(last, title, request.TitleThreshold, ct))) break;
            } while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct));
            if (closedWrong)
            {
                if (request.IsRequestCurrent?.Invoke() == false) throw new InvalidOperationException(L.Text("委托已刷新。"));
                continue;
            }
            if (savedTitle && portrait is not null && !seenTarget)
            {
                await _automation.RecognitionEvidence.SaveContextAsync("development-request-detail", serial, last,
                    new { expected = offer.UnitId, score = lastScore, minimum = DevelopmentDetailArt.MinimumScore, diagram.Id, attempt });
                throw new InvalidOperationException(L.Text("未能从开发目标单位信息左侧立绘确认目标机体。"));
            }
            onMap = onMap || await IsOpenRequestCanvasAsync(last, title, request.TitleThreshold, ct);
            var reason = onMap ? L.Format($"点选「{offer.UnitName}」后仍在路线图，未打开机体详情。") :
                L.Format($"点选「{offer.UnitName}」后未识别到全部开发，无法确认当前页面。");
            if (selectedFrame is not null)
                await _automation.RecognitionEvidence.SaveContextAsync("development-request-selection", serial, last,
                    new { step = "点选委托机体后等待全部开发", offer.UnitId, offer.UnitName, attempt, onMap, unit.CenterX, unit.CenterY,
                        unit.Width, unit.Height, unit.Confidence }, new RecognitionAttachment("selection.png", selectedFrame));
            if (!onMap || retriedMap) throw new InvalidOperationException(reason);
            retriedMap = true;
            if (request.IsRequestCurrent?.Invoke() == false) throw new InvalidOperationException(L.Text("委托已刷新。"));
            _log.Warn(reason + L.Text("重新定位机体后再点选一次。"));
        }
    }

    internal async Task<bool> IsOpenRequestCanvasAsync(ScreenImage frame, string title, double titleThreshold, CancellationToken ct,
        bool titleConfirmed = false) =>
        (titleConfirmed || await _automation.MatchImageAsync(frame, title, new() { Roi = new(200, 0, 370, 125), Threshold = titleThreshold }, ct) is not null) &&
        await _automation.MatchImageAsync(frame, ConfigService.ResolvePath("resources/templates/base/character_requests/roadmap_expand.png"),
            new() { Roi = new(1720, 938, 195, 142), Threshold = .85 }, ct) is not null;

    internal Task<bool> WaitForRequestRoadmapAsync(string serial, DevelopRequest request, string unitPath, CancellationToken ct, bool exit = false) =>
        WaitForRoadmapAsync(serial, request.DevelopTitleTemplatePath, request.DevelopLayout, request.TitleThreshold,
            request.TitleWaitMs, request.RoadmapDisplaySettingsTitleTemplatePath, ct, unitPath, "", request.Threshold,
            exit ? request.BackButtonTemplatePath : null);
}
