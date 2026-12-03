using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

internal enum ObtainResult { Unavailable, Produced, UnitNotRecognized }

internal sealed partial class DeliveryDevelopmentService
{
    internal sealed record Landing(Roi? Unit, ScreenImage Frame);

    /// <summary>移动由游戏定位机体。只观察落点画面，保持游戏选中的分图和地图位置。</summary>
    internal async Task<ObtainResult> FromMethodsAsync(string serial, DeliveryOffer offer, DeliveryProtection protection,
        DevelopRequest request, CancellationToken ct)
    {
        if (!await new ObtainMethodsNavigator(automation).OpenDevelopmentAsync(serial, ct)) return ObtainResult.Unavailable;
        if (string.IsNullOrWhiteSpace(request.DevelopTitleTemplatePath))
            request = request with { DevelopTitleTemplatePath = ConfigService.ResolvePath("resources/templates/develop/title_develop.png") };
        var develop = new DevelopService(automation, log, fixedUnitScales: true);
        var template = DevelopmentRequestIndex.DeliveryTemplate(offer.UnitId);
        var unitPath = ConfigService.ResolvePath(template);
        var title = new TemplateImages(request.DevelopTitleTemplatePath);
        var routes = DevelopmentRequestIndex.DeliveryTargets(offer, protection);
        // AGE 的加夫兰位于第二分图左端；获取途径打开后该节点仍在中央区域以左。
        var leftLanding = offer.UnitId == "1400003400" && routes.Any(r => r.Route.DiagramId == "140002")
            ? DevelopmentMaps.Get("4000").Diagrams.Single(d => d.Id == "140002") : null;
        var landing = await ObserveLandingAsync(serial, title, template,
            request.Threshold, request.TitleThreshold, ct, frame => develop.ConfirmRoadmapSettingsAsync(serial, frame,
                request.DevelopLayout, request.RoadmapDisplaySettingsTitleTemplatePath, request.TitleThreshold, ct), leftLanding);
        if (landing.Unit is not null) log.Info($"已在路线图落点识别交付机体 {offer.UnitId}。");
        var result = ObtainResult.UnitNotRecognized;
        if (landing.Unit is {} unit)
        {
            result = ObtainResult.Unavailable;
            var target = routes.Count == 1 ? routes[0] : routes.FirstOrDefault(candidate =>
            {
                var diagram = DevelopmentMaps.Get(candidate.Route.SeriesId).Diagrams.Single(g => g.Id == candidate.Route.DiagramId);
                return DevelopmentTabNavigator.Read(landing.Frame, diagram, ct) is { Selected: true };
            });
            if (target is not null)
            {
                await TapAsync(serial, unit, ct);
                if (await FromUnitDetailAsync(serial, request, develop, ct)) result = ObtainResult.Produced;
            }
        }
        // 此入口的路线图返回键直接回到原委托。调用方再次核对角色、编号和操作按钮。
        if (!await develop.WaitForRequestRoadmapAsync(serial, request, unitPath, ct, exit: true)) throw Unknown();
        return result;
    }

    internal async Task<Landing> ObserveLandingAsync(string serial, TemplateImages title, string template, double threshold,
        double titleThreshold, CancellationToken ct, Func<ScreenImage, Task<bool>>? confirmSettings = null,
        DevelopmentDiagram? leftLanding = null)
    {
        // 游戏按可滚动画布的中心定位节点，左侧分图栏和上下控件不属于画布。
        var wait = new WaitOptions { Threshold = Math.Max(.86, threshold), Roi = new(845, 235, 495, 405), RoadmapFixedScales = true };
        var path = ConfigService.ResolvePath(template);
        Landing? previous = null;
        int misses = 0;
        long firstMiss = 0;
        var deadline = Environment.TickCount64 + GameTiming.RecognitionTimeoutMs;
        do
        {
            ct.ThrowIfCancellationRequested();
            var png = await automation.ScreenshotAsync(serial, ct);
            var frame = ImageCodec.DecodePng(png);
            var match = await automation.MatchRoadmapImageAsync(png, path, wait, ct);
            if (match is not null) return new(match.Region, frame);
            if (leftLanding is not null && DevelopmentTabNavigator.Read(frame, leftLanding, ct) is { Selected: true })
            {
                var left = await automation.MatchRoadmapImageAsync(png, path,
                    new WaitOptions { Threshold = wait.Threshold, Roi = new(360, 235, 485, 405), RoadmapFixedScales = true }, ct);
                if (left is not null)
                {
                    log.Info($"交付落点：分图 {leftLanding.Id} 左侧目标 {left}");
                    return new(left.Region, frame);
                }
            }
            if (Visible(title, frame, new(200, 0, 370, 125), ct, titleThreshold))
            {
                if (misses++ == 0) firstMiss = Environment.TickCount64;
                previous = new(null, frame);
            }
            else
            {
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
        throw Unknown();
    }
}
