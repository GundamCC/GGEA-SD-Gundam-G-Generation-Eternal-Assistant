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
                        request.RoadmapDisplaySettingsTitleTemplatePath, request.TitleThreshold, token), overlay);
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
        DevelopmentDetailButtons? overlay = null)
    {
        // 游戏按可滚动画布的中心定位节点，左侧分图栏和上下控件不属于画布。
        var wait = new WaitOptions { Threshold = Math.Max(.86, threshold), Roi = new(845, 235, 495, 405), RoadmapFixedScales = true };
        var expanded = wait with { Roi = new(360, 104, 1560, 836) };
        var path = ConfigService.ResolvePath(template);
        var detail = new TemplateImages(Root + "unit_detail.png");
        var info = new DevelopmentUnitInfo();
        bool detailClosed = false;
        ScreenImage frame;
        string lastPage;
        Landing? previous = null;
        int misses = 0;
        long firstMiss = 0;
        var deadline = Environment.TickCount64 + GameTiming.RecognitionTimeoutMs;
        do
        {
            ct.ThrowIfCancellationRequested();
            var png = await automation.ScreenshotAsync(serial, ct);
            frame = ImageCodec.DecodePng(png);
            // 「移动」可能直接打开机体详情。详情按钮不能证明机体身份，只允许取消一次，
            // 然后用新画面核对委托指定的节点。旧详情和预览都不能授权选点或执行开发。
            var preview = Visible(_preview, frame, PreviewArea, ct);
            var unitInfo = info.Visible(frame, ct);
            var onDetail = detail.MatchesTitle(frame, new(0, 0, 720, 155), .85, ct);
            var cancel = _cancel.Match(_matcher, frame, .90, new(665, 920, 225, 135), ct);
            // 底部动作可能比标题先绘制，也可能晚于标题消失。单独出现只拦截透出的棋子。
            if (unitInfo || preview || onDetail || cancel is not null || overlay?.Read(frame, ct) is not null)
            {
                lastPage = unitInfo ? L.Text("单位详情") : preview ? L.Text("开发预览") :
                    onDetail ? L.Text("开发目标单位信息") : L.Text("等待确认开发按钮所属页面");
                previous = null;
                misses = 0;
                if (!unitInfo && !preview && onDetail && !detailClosed && cancel is not null)
                {
                    await TapAsync(serial, cancel.Region, ct);
                    detailClosed = true;
                    log.Info(L.Text("获得方法直接打开了机体详情，已点取消，等待在路线图核对交付机体。"));
                    deadline = Environment.TickCount64 + GameTiming.RecognitionTimeoutMs;
                }
                await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
                continue;
            }
            var match = await automation.MatchRoadmapImageAsync(png, path, wait, ct);
            if (match is not null) return new(match.Region, frame);
            match = await automation.MatchRoadmapImageAsync(png, path, expanded, ct);
            if (match is not null)
            {
                log.Info($"交付落点：扩大画布范围后命中目标 {match}");
                return new(match.Region, frame);
            }
            if (Visible(title, frame, new(200, 0, 370, 125), ct, titleThreshold))
            {
                lastPage = L.Text("开发路线图");
                if (misses++ == 0) firstMiss = Environment.TickCount64;
                previous = new(null, frame);
            }
            else
            {
                lastPage = L.Text("未识别页面");
                if (confirmSettings is not null && await confirmSettings(frame))
                {
                    confirmSettings = null;
                    deadline = Environment.TickCount64 + GameTiming.RecognitionTimeoutMs;
                }
                previous = null;
                misses = 0;
            }
            await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
        } while (Environment.TickCount64 < deadline);
        // 只有在路线图上留足查找时间后才报告未识别目标。
        if (previous is { Unit: null } && misses >= 2 && Environment.TickCount64 - firstMiss >= GameTiming.RecognitionIntervalMs)
            return previous;
        ct.ThrowIfCancellationRequested();
        await automation.RecognitionEvidence.SaveContextAsync("delivery-development-landing", serial, frame,
            new { step = "从获得方法进入开发路线图", target = System.IO.Path.GetFileName(template), detailClosed, lastPage, misses });
        throw new InvalidOperationException(L.Format($"补开发未确认路线图落点，最后画面：{lastPage}。"));
    }
}
