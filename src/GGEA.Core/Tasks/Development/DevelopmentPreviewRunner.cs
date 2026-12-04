#if DEBUG
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.Logging;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>只允许选作品、分图、机体、全部开发以及退出。预览以目标头像核对，执行开发不在本任务调用链内。</summary>
internal sealed class DevelopmentPreviewRunner(AutomationService automation, IGgeaLog log, string serial,
    DevelopRequest request, DevelopmentPreviewReport report, DevelopmentPreviewPortraits portraits)
{
    private readonly DevelopmentSeriesNavigator _series = new(automation, log);
    private readonly DevelopService _develop = new(automation, log, fixedUnitScales: true);
    private readonly TemplateMatcher _matcher = new();
    private readonly TemplateImages _cancel = new("resources/templates/common/button_cancel.png", includeLowResolution: true);
    private readonly TemplateImages? _dialogCancel = Optional("resources/templates/develop/delivery/cancel.png");
    private readonly DevelopmentDetailButtons _detail = new(request.ExecuteDevelopTemplatePath, request.DevelopAllTemplatePath);
    private readonly TemplateImages? _preview = Optional("resources/templates/develop/delivery/preview.png");
    private readonly TemplateImages _minimum = new("resources/templates/develop/button/set_min_button_disabled.png", true);
    private readonly TemplateImages _minimumOn = new("resources/templates/develop/button/set_min_button.png", true);
    private readonly TemplateImages _plus = new("resources/templates/develop/button/increment_button.png", true);
    private readonly TemplateImages _plusOff = new("resources/templates/develop/button/increment_button_disabled.png", true);
    private static TemplateImages? Optional(string path) => File.Exists(ConfigService.ResolvePath(path)) ? new(path, true) : null;

    private bool ShowsPreview(ScreenImage f, CancellationToken ct)
    {
        if (_preview?.Match(_matcher, f, .89, new(840, 40, 242, 110), ct) is not null) return true;
        // 数量两端的独立控件没有文字，适用于未带本地化标题的游戏语言和低分辨率采样。
        var left = new Roi(1020, 765, 240, 135);
        var right = new Roi(1490, 765, 215, 135);
        return (_minimum.Match(_matcher, f, .88, left, ct) ?? _minimumOn.Match(_matcher, f, .88, left, ct)) is not null &&
               (_plus.Match(_matcher, f, .88, right, ct) ?? _plusOff.Match(_matcher, f, .88, right, ct)) is not null;
    }

    internal async Task StartAtListAsync(Func<CancellationToken, Task<bool>> ensureHome, CancellationToken ct)
    {
        if (_series.ShowsList(await automation.CaptureScreenAsync(serial, ct), ct)) return;
        if (!await ensureHome(ct)) throw new InvalidOperationException(L.Text("请从主界面或开发作品列表开始验证。"));
        var nav = request.MainLayout.Require("navDevelop", "缺少开发入口");
        await automation.TapAsync(serial, nav.CenterX, nav.CenterY, ct);
        await _series.ConfirmListAsync(serial, ct);
    }

    internal async Task ProbeAsync(DevelopmentPreviewReport.Entry entry, CancellationToken ct)
    {
        var task = entry.Task;
        var target = task.Target;
        var map = DevelopmentMaps.Get(target.SeriesId);
        var unit = ConfigService.ResolvePath(target.Template);
        for (int attempt = 1; ; attempt++)
        {
            entry.Stage = "series";
            bool absent = false;
            if (!await _series.OpenAsync(serial, target.SeriesId, ct, (page, png) =>
            {
                report.Screenshot(entry, $"series-page-{page}", png);
                if (!absent && map.StoryEventId is not null && task.Id.StartsWith("base-", StringComparison.Ordinal))
                    absent = DevelopmentSeriesNavigator.EventCardAbsent(target.SeriesId, ImageCodec.DecodePng(png), ct);
            }))
            {
                if (absent) throw new DevelopmentSeriesNotListedException(
                    L.Format($"已核对相邻卡位，本轮普通开发列表未列出「{task.SeriesName}」。该基准单位关联活动 {map.StoryEventId}，开发预览未验证。"));
                throw new InvalidOperationException(L.Format($"本轮开发作品列表未识别到「{task.SeriesName}」({target.SeriesId})，可核对已保存的列表截图。"));
            }
            entry.Stage = "diagram";
            if (!await _develop.WaitForRequestRoadmapAsync(serial, request, unit, ct))
                throw new InvalidOperationException(L.Text("未进入委托开发路线图。"));
            var frame = await automation.ScreenshotAsync(serial, ct);
            var seen = DevelopmentMinimap.Identify(ImageCodec.DecodePng(frame), ct);
            entry.ObservedSeriesId = seen?.Series;
            entry.ObservedDiagramId = seen?.Diagram;
            if (seen is null || seen.Value.Series == target.SeriesId) break;
            report.Screenshot(entry, $"wrong-series-{attempt}", frame);
            var reason = L.Format($"缩略图显示作品 {seen.Value.Series}，目标作品为 {target.SeriesId}。");
            log.Warn(reason);
            if (attempt == 2 || !await ReturnToListAsync(entry, ct)) throw new InvalidOperationException(reason);
        }
        var diagram = map.Diagrams.Single(d => d.Id == task.DiagramId && !d.Ultimate);
        if (map.Diagrams.Length > 1 && !await new DevelopmentTabNavigator(automation).SelectAsync(serial, diagram,
                request.DevelopTitleTemplatePath, request.TitleThreshold, ct,
                png => _develop.MatchesRoadmapUnitAsync(png, unit, "", request.Threshold, ct)))
            throw new InvalidOperationException(L.Text("未能选中委托的开发分图。"));
        entry.Stage = "unit";
        var bulk = await _develop.OpenRequestUnitAsync(serial, target, request, unit, request.DevelopTitleTemplatePath, ct,
            diagram, (stage, png) =>
            {
                if (stage.StartsWith("map-", StringComparison.Ordinal))
                {
                    var seen = DevelopmentMinimap.Identify(ImageCodec.DecodePng(png), ct);
                    entry.ObservedSeriesId = seen?.Series;
                    entry.ObservedDiagramId = seen?.Diagram;
                }
                report.Screenshot(entry, stage, png);
            });
        entry.Stage = "preview";
        await automation.TapAsync(serial, bulk.CenterX, bulk.CenterY, ct);
        var deadline = Environment.TickCount64 + request.DevelopWaitTimeoutMs;
        byte[]? lastPreview = null;
        byte[] png;
        do
        {
            png = await automation.ScreenshotAsync(serial, ct);
            var frame = ImageCodec.DecodePng(png);
            if (!ShowsPreview(frame, ct)) continue;
            bool firstPreview = lastPreview is null;
            if (firstPreview) report.Screenshot(entry, "preview", png);
            lastPreview = png;
            entry.Portrait = portraits.Identify(frame, ct);
            if (entry.Portrait.Accepts(target.UnitId))
            {
                if (!firstPreview) report.Screenshot(entry, "preview", png);
                return;
            }
        } while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct));
        report.Screenshot(entry, lastPreview is null ? "after-detail" : "preview", lastPreview ?? png);
        throw new InvalidOperationException(lastPreview is null ? L.Text("未确认开发预览。") : L.Text("预览头像与目标不符或未能唯一识别。"));
    }

    // 根据确认的页面只点取消或返回。慢帧上重复出现同一张旧页面时先等切页，再允许一次安全导航补点。
    internal async Task<bool> ReturnToListAsync(DevelopmentPreviewReport.Entry entry, CancellationToken ct)
    {
        string? last = null;
        long tapped = 0;
        int attempts = 0;
        var deadline = Environment.TickCount64 + request.DevelopWaitTimeoutMs;
        var finalDeadline = deadline + 2L * request.DevelopWaitTimeoutMs;
        byte[] png;
        do
        {
            png = await automation.ScreenshotAsync(serial, ct);
            var frame = ImageCodec.DecodePng(png);
            if (entry.Status == "failed" && entry.Screenshots.Count == 0)
                report.Screenshot(entry, "failed", png);
            string stage;
            TemplateMatchResult? button;
            if (_series.ShowsList(frame, ct)) return true;
            // 展开控件与标题同时出现才是可交互画布。避免将下方机体或连线误当成详情按钮。
            if (await _develop.IsOpenRequestCanvasAsync(frame, request.DevelopTitleTemplatePath, request.TitleThreshold, ct))
            {
                stage = "map";
                button = await automation.MatchImageAsync(frame, request.BackButtonTemplatePath,
                    new() { Roi = new(0, 0, 360, 145), Threshold = .85 }, ct);
            }
            else
            {
                bool preview = ShowsPreview(frame, ct);
                if (!preview && _detail.Read(frame, ct) is null) continue;
                stage = preview ? "preview" : "detail";
                button = _dialogCancel?.Match(_matcher, frame, .90, new(665, 920, 225, 135), ct)
                    ?? _cancel.Match(_matcher, frame, .85, new(445, 904, 600, 176), ct);
            }
            if (button is null) continue;
            if (stage != last) { last = stage; attempts = 0; }
            if (attempts >= 2 || (attempts == 1 && Environment.TickCount64 - tapped < GameTiming.AnimationSettleMs)) continue;
            await automation.TapAsync(serial, button.CenterX, button.CenterY, ct);
            attempts++;
            tapped = Environment.TickCount64;
            if (attempts == 1) deadline = Math.Min(finalDeadline, tapped + request.DevelopWaitTimeoutMs);
        } while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct));
        report.Screenshot(entry, "return-failed", png);
        return false;
    }
}
#endif
