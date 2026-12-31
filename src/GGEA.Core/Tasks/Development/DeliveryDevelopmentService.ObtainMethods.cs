using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

internal enum ObtainResult { Unavailable, Produced, UnitNotRecognized }

internal sealed partial class DeliveryDevelopmentService
{
    internal sealed record Landing(Roi? Unit, ScreenImage Frame);
    private sealed record Selection(ObtainResult Result, DevelopmentDetailButtons.State? Detail = null);

    /// <summary>移动由游戏定位机体。直达详情时先取消，再在游戏选中的原分图核对落点。</summary>
    internal async Task<ObtainResult> FromMethodsAsync(string serial, DeliveryOffer offer, DeliveryProtection protection,
        DevelopRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.DevelopTitleTemplatePath))
            request = request with { DevelopTitleTemplatePath = ConfigService.ResolvePath("resources/templates/develop/title_develop.png") };
        var develop = new DevelopService(automation, log, fixedUnitScales: true);
        var template = DevelopmentRequestIndex.DeliveryTemplate(offer.UnitId);
        var unitPath = ConfigService.ResolvePath(template);
        var title = new TemplateImages(request.DevelopTitleTemplatePath);
        var routes = DevelopmentRequestIndex.DeliveryTargets(offer, protection);
        var overlay = string.IsNullOrWhiteSpace(request.ExecuteDevelopTemplatePath) ||
            string.IsNullOrWhiteSpace(request.DevelopAllTemplatePath) ? null :
            new DevelopmentDetailButtons(request.ExecuteDevelopTemplatePath, request.DevelopAllTemplatePath);
        // 「移动」可能在画布出现后自动打开开发页，选点会落在前置机体上。所有重选都在
        // 首次提交之前完成，共用一次查找预算，不能把执行开发或批量预览放进重试。
        var selection = await DevelopmentSearchBudget.RunAsync(async token =>
        {
            if (!await new ObtainMethodsNavigator(automation).OpenDevelopmentAsync(serial, token)) return null;
            for (var attempt = 1; ; attempt++)
            {
                var landing = await ObserveLandingAsync(serial, title, template, request.Threshold, request.TitleThreshold,
                    token, frame => develop.ConfirmRoadmapSettingsAsync(serial, frame, request.DevelopLayout,
                        request.RoadmapDisplaySettingsTitleTemplatePath, request.TitleThreshold, token), overlay,
                    routes: routes, request: request, callerToken: ct);
                if (landing.Unit is not { } unit) return new Selection(ObtainResult.UnitNotRecognized);
                log.Info($"已在路线图落点识别交付机体 {offer.UnitId}。");
                var target = routes.Count == 1 ? routes[0] : routes.FirstOrDefault(candidate =>
                {
                    var diagram = DevelopmentMaps.Get(candidate.Route.SeriesId).Diagrams.Single(g => g.Id == candidate.Route.DiagramId);
                    return DevelopmentTabNavigator.Read(landing.Frame, diagram, token) is { Selected: true };
                });
                if (target is null) return new Selection(ObtainResult.Unavailable);
                if (request.IsRequestCurrent?.Invoke() == false) throw new InvalidOperationException(L.Text("委托已刷新。"));
                await TapAsync(serial, unit, token);
                var detail = await ReadDetailAsync(serial, offer.UnitId, request, false, token);
                if (detail.InfoClose is not { } close) return new Selection(ObtainResult.Unavailable, detail);
                if (attempt != 1) throw UnexpectedUnitInfo();
                await TapAsync(serial, close, token);
                log.Info(L.Format($"选点 ({unit.CenterX},{unit.CenterY}) 后打开了前置机体的单位详情，已点关闭，返回路线图重新核对 {offer.UnitId}。"));
            }
        }, ct);
        if (selection is null) return ObtainResult.Unavailable;
        var result = selection.Result;
        if (selection.Detail is { } selected &&
            await FromUnitDetailAsync(serial, offer.UnitId, request, develop, ct, selected)) result = ObtainResult.Produced;
        // 此入口的路线图返回键直接回到原委托。调用方再次核对角色、编号和操作按钮。
        if (!await develop.WaitForRequestRoadmapAsync(serial, request, unitPath, ct, exit: true)) throw Unknown();
        return result;
    }

    internal async Task<Landing> ObserveLandingAsync(string serial, TemplateImages title, string template, double threshold,
        double titleThreshold, CancellationToken ct, Func<ScreenImage, Task<bool>>? confirmSettings = null,
        DevelopmentDetailButtons? overlay = null, RecognitionEvidence? evidence = null,
        IReadOnlyList<DevelopmentTarget>? routes = null, DevelopRequest? request = null, CancellationToken? callerToken = null)
    {
        // 先核对游戏定位的中心。允许边缘机体的一部分伸入侧栏，中心必须在无遮挡的画布内。
        var wait = new WaitOptions
        {
            Threshold = Math.Max(.86, threshold), Roi = new(845, 235, 495, 405),
            RoadmapFixedScales = true, RoadmapAdaptiveSmall = true, RoadmapControls = true, RoadmapDeliveryLanding = true
        };
        var expanded = wait with { Roi = RoadmapViewport.ArtworkBounds };
        var path = ConfigService.ResolvePath(template);
        // 只有三个节点的极限开发页无法单靠小地图区分作品。其它页签的明确选中态也能拦截选点。
        var otherTabs = routes is { Count: > 0 } && routes.All(t => t.Route.SeriesId == routes[0].Route.SeriesId)
            ? DevelopmentMaps.Get(routes[0].Route.SeriesId).Diagrams
                .Where(d => !routes.Any(t => t.Route.DiagramId == d.Id)).ToArray() : [];
        var detail = new TemplateImages(Root + "unit_detail.png");
        var info = new DevelopmentUnitInfo();
        (string? Page, Roi? Cancel) ReadOverlay(ScreenImage image)
        {
            if (info.Visible(image, ct)) return (L.Text("单位详情"), null);
            if (Visible(_preview, image, PreviewArea, ct)) return (L.Text("开发预览"), null);
            var cancel = _cancel.Match(_matcher, image, .90, new(665, 920, 225, 135), ct);
            if (detail.MatchesTitle(image, new(0, 0, 720, 155), .85, ct))
                return (L.Text("开发目标单位信息"), cancel?.Region);
            // 底部动作可能先于标题出现或晚于标题消失。单独出现只拦截透出的棋子。
            return cancel is not null || overlay?.Read(image, ct) is not null
                ? (L.Text("等待确认开发按钮所属页面"), null) : default;
        }
        bool WrongTabSelected(ScreenImage image) =>
            otherTabs.Any(d => DevelopmentTabNavigator.Read(image, d, ct) is { Selected: true });
        bool Selectable(TemplateMatchResult? hit) => hit is not null && hit.Confidence >= wait.Threshold &&
            RoadmapViewport.CanSelect(hit.CenterX, hit.CenterY);
        bool detailClosed = false;
        string? relocatedDiagram = null;
        (string Series, string Diagram)? seen = null;
        byte[] png = [];
        ScreenImage? frame = null;
        string lastPage = L.Text("未识别页面");
        bool wrongDiagram = false;
        int misses = 0;
        long firstMiss = 0;
        async Task<TemplateMatchResult?> RelocateAsync(DevelopmentTarget route, DevelopmentMap map, DevelopmentDiagram diagram)
        {
            relocatedDiagram = diagram.Id;
            log.Info(L.Format($"交付落点未命中，在原分图 {diagram.Id} 重新定位机体 {route.UnitId}。"));
            bool Guard(byte[] next, ScreenImage image)
            {
                if (ReferenceEquals(png, next)) return true;
                png = next;
                frame = image;
                var blocked = ReadOverlay(image).Page;
                seen = blocked is null ? DevelopmentMinimap.Identify(image, ct) : null;
                // 拖动只改变视野。确认原分图和遮挡状态即可，标题的短暂消失不影响选点。
                if (seen == (route.Route.SeriesId, diagram.Id) && !WrongTabSelected(image)) return true;
                lastPage = blocked ?? L.Text("未确认原开发分图");
                misses = 0;
                return false;
            }
            var develop = new DevelopService(automation, log, fixedUnitScales: true);
            return await develop.FindOnRoadmapCoreAsync(serial, path, "", request?.MaxDragsPerDirection ?? 0,
                request?.DragDurationMs ?? 700, wait.Threshold, "", titleThreshold, ct, preferLeftEdge: true,
                requestMap: map, selectedDiagram: diagram, targetUnitId: route.UnitId, settleDraggedSelection: true,
                initialFrame: png, landingGuard: Guard);
        }

        async Task<Landing?> ObserveAsync()
        {
            var deadline = automation.ActiveTickCount + GameTiming.RecognitionTimeoutMs;
            do
            {
                ct.ThrowIfCancellationRequested();
                png = await automation.ScreenshotAsync(serial, ct);
                frame = ImageCodec.DecodePng(png);
                // 「移动」可能直接打开机体详情。详情按钮不能证明机体身份，只允许取消一次，
                // 然后用新画面核对委托指定的节点。旧详情和预览都不能授权选点或执行开发。
                var (page, cancel) = ReadOverlay(frame);
                if (page is not null)
                {
                    lastPage = page;
                    seen = null;
                    misses = 0;
                    if (!detailClosed && cancel is { } button)
                    {
                        await TapAsync(serial, button, ct);
                        detailClosed = true;
                        log.Info(L.Text("获得方法直接打开了机体详情，已点取消，等待在路线图核对交付机体。"));
                        deadline = automation.ActiveTickCount + GameTiming.RecognitionTimeoutMs;
                    }
                    await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
                    continue;
                }
                seen = routes is { Count: > 0 } ? DevelopmentMinimap.Identify(frame, ct) : null;
                var route = seen is { } current ? routes!.FirstOrDefault(t =>
                    (t.Route.SeriesId, t.Route.DiagramId) == current) : null;
                // 从未读到缩略图时沿用立绘识别。见过错误分图后，过渡帧不能解除拦截。
                if (WrongTabSelected(frame)) wrongDiagram = true;
                else if (seen.HasValue) wrongDiagram = route is null;
                if (!wrongDiagram)
                {
                    var match = await automation.MatchRoadmapImageAsync(png, path, wait, ct);
                    if (Selectable(match)) return new(match!.Region, frame);
                    match = await automation.MatchRoadmapImageAsync(png, path, expanded, ct);
                    if (Selectable(match))
                    {
                        log.Info($"交付落点：扩大画布范围后命中目标 {match}");
                        return new(match!.Region, frame);
                    }
                }
                if (wrongDiagram)
                {
                    lastPage = L.Text("未确认原开发分图");
                    misses = 0;
                }
                else if (route is not null || Visible(title, frame, new(200, 0, 370, 125), ct, titleThreshold))
                {
                    lastPage = L.Text("开发路线图");
                    if (misses++ == 0) firstMiss = automation.ActiveTickCount;
                    if (route is not null && misses >= 2 && automation.ActiveTickCount - firstMiss >= GameTiming.RecognitionIntervalMs)
                    {
                        var map = DevelopmentMaps.Get(route.Route.SeriesId);
                        var diagram = map.Diagrams.Single(d => d.Id == route.Route.DiagramId && d.Tab == route.Route.Tab);
                        if (diagram.FindNode(DevelopmentMaps.NativeSprite(path), route.UnitId) is not null)
                        {
                            var hit = await RelocateAsync(route, map, diagram);
                            if (hit is not null) return new(hit.Region, frame);
                            break;
                        }
                    }
                }
                else
                {
                    lastPage = L.Text("未识别页面");
                    if (confirmSettings is not null && await confirmSettings(frame))
                    {
                        confirmSettings = null;
                        deadline = automation.ActiveTickCount + GameTiming.RecognitionTimeoutMs;
                    }
                    misses = 0;
                }
                await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
            } while (automation.ActiveTickCount < deadline);
            ct.ThrowIfCancellationRequested();
            return null;
        }

        long MissDuration() => misses == 0 ? 0 : automation.ActiveTickCount - firstMiss;
        Task SaveAsync(string reason) => (evidence ?? automation.RecognitionEvidence).SaveAsync("delivery-development-landing",
            new RecognitionFrame(serial, png, frame!, []), new
            {
                step = "从获得方法进入开发路线图", reason,
                target = System.IO.Path.GetFileName(template), unitId = routes?.FirstOrDefault()?.UnitId,
                candidateRoutes = routes?.Select(t => new { t.Route.SeriesId, t.Route.DiagramId, t.Route.Tab, t.Route.TabCount }),
                detailClosed, lastPage, misses, missDurationMs = MissDuration(), seenSeries = seen?.Series, seenDiagram = seen?.Diagram,
                relocatedDiagram, titleThreshold, threshold = wait.Threshold,
                centerRoi = wait.Roi, expandedRoi = expanded.Roi, wait.RoadmapFixedScales, wait.RoadmapAdaptiveSmall,
                wait.RoadmapDeliveryLanding
            });
        try
        {
            if (await ObserveAsync() is { } found) return found;
        }
        catch (OperationCanceledException) when (frame is not null && ct.IsCancellationRequested &&
            callerToken is { IsCancellationRequested: false })
        {
            // 只在外层查找预算耗尽时保留现有截图。用户主动中止不产生误报。
            await SaveAsync("search-timeout");
            throw;
        }
        var unitMissing = misses >= 2 && MissDuration() >= GameTiming.RecognitionIntervalMs;
        await SaveAsync(unitMissing ? "unit-not-recognized" : "landing-unconfirmed");
        if (unitMissing) return new(null, frame!);
        throw new InvalidOperationException(L.Format($"补开发未确认路线图落点，最后画面：{lastPage}。"));
    }
}
