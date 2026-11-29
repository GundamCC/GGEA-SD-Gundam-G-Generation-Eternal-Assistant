using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Localization;

namespace GGEA.App.Tasks;

public sealed partial class DevelopService
{
    /// <summary>从委托跳转的路线图开始。选左侧基准节点，只开发剩余数量，确认返回路线图后退出到原角色。</summary>
    internal async Task<bool> DevelopForCharacterAsync(string serial, DevelopmentOrder order, DevelopRequest request,
        CancellationToken ct)
    {
        var amount = order.Offer.Amount - order.Progress;
        if (amount is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(order));
        var title = string.IsNullOrWhiteSpace(request.DevelopTitleTemplatePath)
            ? ConfigService.ResolvePath("resources/templates/develop/title_develop.png") : request.DevelopTitleTemplatePath;
        if (!await WaitForDevelopTitleAsync(serial, title, request.DevelopLayout, request.TitleThreshold, request.TitleWaitMs,
                request.RoadmapDisplaySettingsTitleTemplatePath, ct)) throw new InvalidOperationException(L.Text("未进入委托开发路线图。"));
        var map = DevelopmentMaps.Get(order.Offer.SeriesId);
        var first = map.Diagrams.First(g => !g.Ultimate);
        if (map.Diagrams.Length > 1 && !await new DevelopmentTabNavigator(_automation).SelectAsync(serial, first, title, request.TitleThreshold, ct))
            throw new InvalidOperationException(L.Text("未能选中委托的开发分图。"));
        var unit = await FindOnRoadmapAsync(serial, ConfigService.ResolvePath(order.Offer.Template), "",
            request.MaxDragsPerDirection, request.DragDurationMs, request.Threshold, title, request.TitleThreshold, ct,
            preferLeftEdge: true) ?? throw new InvalidOperationException(L.Text("未找到委托指定的基准机体。"));
        await _automation.TapAsync(serial, unit.CenterX, unit.CenterY, ct);
        _log.Info(L.Format($"委托开发 {order.Offer.UnitName} ×{amount}。"));
        var result = await BatchDevelopment.ExecuteAsync(_automation, this, serial, amount, request, _log.Info, ct);
        if (result is DevelopResult.InsufficientCoins or DevelopResult.UnitLimitReached or DevelopResult.Unavailable)
        {
            if (!await DevelopmentResourceRecovery.CancelLayersAsync(_automation, serial, 2, _log.Info, ct))
                throw new InvalidOperationException(L.Text("未能退出委托开发预览。"));
        }
        else if (result != DevelopResult.Completed)
            throw new InvalidOperationException(L.Text("委托的批量开发未完成，请查看开发步骤日志。"));

        // 确认开发后只退出一次路线图。角色详情及委托进度由调用方重新识别。
        if (!await WaitForDevelopTitleAsync(serial, title, request.DevelopLayout, request.TitleThreshold,
                request.DevelopWaitTimeoutMs, "", ct)) throw new InvalidOperationException(L.Text("批量开发后未返回路线图。"));
        var back = await _automation.WaitForImageAsync(serial, request.BackButtonTemplatePath,
            new WaitOptions { Roi = new(0, 0, 240, 130), Threshold = .89, TimeoutMs = request.DevelopWaitTimeoutMs }, ct)
            ?? throw new InvalidOperationException(L.Text("开发完成后未找到路线图返回按钮。"));
        await _automation.TapAsync(serial, back.CenterX, back.CenterY, ct);
        return result == DevelopResult.Completed;
    }

    internal Task<bool> WaitForRequestRoadmapAsync(string serial, DevelopRequest request, CancellationToken ct) =>
        WaitForDevelopTitleAsync(serial, request.DevelopTitleTemplatePath, request.DevelopLayout, request.TitleThreshold,
            request.TitleWaitMs, request.RoadmapDisplaySettingsTitleTemplatePath, ct);
}
