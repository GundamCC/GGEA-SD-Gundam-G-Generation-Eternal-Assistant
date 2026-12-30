using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.Logging;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>从角色列表的底部导航进入指定作品。在目标详情直接开发或通过批量预览开发一台，再退回开发作品列表。</summary>
internal sealed partial class DeliveryDevelopmentService(AutomationService automation, IGgeaLog log, OnnxTextRecognizer ocr)
{
    private const string Root = "resources/templates/develop/delivery/";
    private readonly TemplateMatcher _matcher = new();
    private readonly TemplateImages _preview = new(Root + "preview.png");
    private readonly TemplateImages _cancel = new(Root + "cancel.png");
    private static readonly Roi PreviewArea = new(840, 40, 242, 110);
    private sealed record Button(Roi Area);
    private sealed record Preview(bool CanDevelop);

    internal async Task<bool> TryProduceAsync(string serial, DevelopmentTarget target, DevelopRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.DevelopTitleTemplatePath))
            request = request with { DevelopTitleTemplatePath = ConfigService.ResolvePath("resources/templates/develop/title_develop.png") };
        var navigator = new DevelopmentSeriesNavigator(automation, log);
        var develop = new DevelopService(automation, log, fixedUnitScales: true);
        var unitPath = ConfigService.ResolvePath(target.Template);
        bool opened = false;
        var selected = await DevelopmentSearchBudget.RunAsync(async token =>
        {
            using var requests = new CharacterRequestPage(ocr);
            if (await FirstAsync(serial, f => requests.ReadList(f, token), token) is null) throw Unknown();
            var nav = request.MainLayout.Require("navDevelop", "缺少开发入口");
            var bar = request.MainLayout.Require("navBase", "缺少个人基地入口");
            await automation.TapAsync(serial, nav.CenterX, bar.CenterY, token);
            opened = await navigator.OpenAsync(serial, target.Route.SeriesId, token);
            if (!opened) return false;
            if (!await develop.WaitForRequestRoadmapAsync(serial, request, unitPath, token)) throw Unknown();
            log.Info(L.Format($"补开发机体 {target.UnitId}，作品 {target.Route.SeriesId}，路线图 {target.Route.DiagramId}。"));
            var map = DevelopmentMaps.Get(target.Route.SeriesId);
            var diagram = map.Diagrams.Single(g => g.Id == target.Route.DiagramId && g.Tab == target.Route.Tab);
            if (map.Diagrams.Length > 1 && !await new DevelopmentTabNavigator(automation).SelectAsync(serial, diagram,
                    request.DevelopTitleTemplatePath, request.TitleThreshold, token,
                    png => develop.MatchesRoadmapUnitAsync(png, unitPath, "", request.Threshold, token))) return false;
            var unit = await develop.FindOnRoadmapCoreAsync(serial, unitPath, "",
                request.MaxDragsPerDirection, request.DragDurationMs, request.Threshold,
                request.DevelopTitleTemplatePath, request.TitleThreshold, token,
                preferLeftEdge: true, requestMap: null, selectedDiagram: diagram, targetUnitId: target.UnitId);
            if (unit is null) return false;
            await automation.TapAsync(serial, unit.CenterX, unit.CenterY, token);
            return true;
        }, ct);
        if (!opened) return false;
        var made = selected && await FromUnitDetailAsync(serial, target.UnitId, request, develop, ct);
        if (!await develop.WaitForRequestRoadmapAsync(serial, request, unitPath, ct, exit: true)) throw Unknown();
        await navigator.ConfirmListAsync(serial, ct);
        return made;
    }

    private async Task<DevelopmentDetailButtons.State> ReadDetailAsync(string serial, string unitId,
        DevelopRequest request, bool bulkOnly, CancellationToken ct)
    {
        var buttons = new DevelopmentDetailButtons(request.ExecuteDevelopTemplatePath, request.DevelopAllTemplatePath);
        using var portrait = DevelopmentDetailArt.For(unitId);
        return await buttons.WaitForActionAsync(() => automation.CaptureScreenAsync(serial, ct), bulkOnly,
            GameTiming.RecognitionTimeoutMs, ct, portrait)
            ?? throw new InvalidOperationException(L.Text("补开发：未识别到执行开发或全部开发按钮。"));
    }

    private static InvalidOperationException UnexpectedUnitInfo() =>
        new(L.Text("补开发：打开了前置机体的单位详情，未能确认委托目标，停止本栏开发。"));

    private async Task<bool> FromUnitDetailAsync(string serial, string unitId, DevelopRequest request,
        DevelopService develop, CancellationToken ct, DevelopmentDetailButtons.State? selected = null)
    {
        var detail = selected ?? await ReadDetailAsync(serial, unitId, request, false, ct);
        if (detail.InfoClose is not null) throw UnexpectedUnitInfo();
        if (request.IsRequestCurrent?.Invoke() == false) throw Unknown();
        if (detail.Direct is { } direct)
        {
            log.Info(L.Text("已识别目标机体的亮态执行开发按钮，准备核对本次开发资格。"));
            var result = await develop.ConfirmAsync(serial, request, ct, direct);
            if (result == DevelopResult.Completed) return true;
            if (result == DevelopResult.Unavailable)
            {
                await CancelDetailAsync();
                return false;
            }
            if (result is not (DevelopResult.LockedPrototypeCanceled or DevelopResult.MultiplePrototypesCanceled))
                throw Unknown();
            detail = await ReadDetailAsync(serial, unitId, request, true, ct);
            if (detail.InfoClose is not null) throw UnexpectedUnitInfo();
            if (request.IsRequestCurrent?.Invoke() == false) throw Unknown();
            log.Info(L.Text("已返回开发目标单位信息，改用全部开发。"));
        }
        if (detail.WrongUnit)
        {
            log.Warn(L.Format($"补开发：详情立绘与目标机体 {unitId} 不符，取消本次开发。"));
            await CancelDetailAsync();
            return false;
        }
        if (detail.Bulk is not { } bulk)
        {
            log.Info(L.Text("补开发：当前没有可用的开发操作，等待确认取消按钮。"));
            await CancelDetailAsync();
            return false;
        }
        await TapAsync(serial, bulk, ct);

        // 批量从根节点制造，不选择库存前置。新打开的预览默认为 1，若记住了旧数量则先重置。
        await RequirePageAsync(serial, _preview, PreviewArea, ct);
        var quantity = await FirstAsync(serial, frame => ReadNumber(frame, new(1424, 809, 54, 55), ct), ct);
        if (quantity != "1" && quantity is not null)
            await new DevelopmentQuantityService(automation).SetAsync(serial, 1, request.ExecuteDevelopTemplatePath, log.Info, ct);
        var preview = await FirstAsync(serial, frame => ReadPreview(frame, ct) is { } allowed
            ? new Preview(allowed) : null, ct);
        if (preview?.CanDevelop != true)
            log.Info(L.Text("补开发预览未满足本次委托的开发条件。"));
        if (preview?.CanDevelop == true)
        {
            var result = await develop.ConfirmAsync(serial, request, ct);
            if (result == DevelopResult.Completed) return true;
            if (result is not (DevelopResult.Unavailable or DevelopResult.UnitLimitReached or DevelopResult.InsufficientCoins)) throw Unknown();
        }
        await CancelAsync(serial, _preview, PreviewArea, ct);
        await CancelDetailAsync();
        return false;

        async Task CancelDetailAsync()
        {
            var buttons = new DevelopmentDetailButtons(request.ExecuteDevelopTemplatePath, request.DevelopAllTemplatePath);
            var info = new DevelopmentUnitInfo();
            var cancel = await FirstAsync(serial, frame =>
                !info.Visible(frame, ct) && !Visible(_preview, frame, PreviewArea, ct) && buttons.Read(frame, ct) is not null &&
                _cancel.Match(_matcher, frame, .90, new(665, 920, 225, 135), ct) is { } hit ? new Button(hit.Region) : null, ct);
            if (cancel is null) throw new InvalidOperationException(L.Text("补开发：未能同时确认单位详情操作按钮和取消按钮。"));
            await TapAsync(serial, cancel.Area, ct);
        }
    }

    internal bool? ReadPreview(ScreenImage frame, CancellationToken ct)
    {
        if (!Visible(_preview, frame, PreviewArea, ct)) return null;
        var count = ReadNumber(frame, new(1424, 809, 54, 55), ct);
        return count is null ? null : count == "1";
    }

    private string? ReadNumber(ScreenImage frame, Roi area, CancellationToken ct) =>
        NumericOcr.Read(ocr, frame, area, true, NumericFormat.Integer, ct);

    private Task CancelAsync(string serial, TemplateImages page, Roi area, CancellationToken ct) =>
        TapOnPageAsync(serial, page, area, _cancel, new(665, 920, 225, 135), ct);

    private bool Visible(TemplateImages image, ScreenImage frame, Roi area, CancellationToken ct, double threshold = .90) =>
        frame.Width == 1920 && frame.Height == 1080 &&
        image.Match(_matcher, frame, threshold, area, ct) is not null;

    private async Task RequirePageAsync(string serial, TemplateImages page, Roi area, CancellationToken ct)
    {
        if (await FirstAsync(serial, f => Visible(page, f, area, ct) ? "ok" : null, ct) is null) throw new InvalidOperationException(L.Text("补开发：点击全部开发后未确认批量预览页面。"));
    }

    private async Task<bool> TryTapOnPageAsync(string serial, TemplateImages page, Roi area, TemplateImages button,
        Roi buttonArea, CancellationToken ct, double threshold, double? pageThreshold = null)
    {
        var match = await FirstAsync(serial, f => Visible(page, f, area, ct, pageThreshold ?? threshold)
            && button.Match(_matcher, f, Math.Min(threshold, RecognitionRegions.MaximumButtonThreshold), buttonArea, ct) is { } hit ? new Button(hit.Region) : null, ct);
        if (match is null) return false;
        await TapAsync(serial, match.Area, ct);
        return true;
    }

    private async Task TapOnPageAsync(string serial, TemplateImages page, Roi area, TemplateImages button,
        Roi buttonArea, CancellationToken ct, double threshold = .90, double? pageThreshold = null)
    {
        if (!await TryTapOnPageAsync(serial, page, area, button, buttonArea, ct, threshold, pageThreshold))
            throw Unknown();
    }

    private Task TapAsync(string serial, Roi area, CancellationToken ct) => automation.TapAsync(serial, area.CenterX, area.CenterY, ct);

    private Task<T?> FirstAsync<T>(string serial, Func<ScreenImage, T?> read, CancellationToken ct) where T : class =>
        StableObservation.FirstAsync(async () => read(await automation.CaptureScreenAsync(serial, ct)), GameTiming.RecognitionTimeoutMs, ct);

    private static InvalidOperationException Unknown() => new(L.Text("无法核对补开发页面或结果，已停止本轮。"));
}
