using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Localization;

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
        var title = string.IsNullOrWhiteSpace(request.DevelopTitleTemplatePath)
            ? ConfigService.ResolvePath("resources/templates/develop/title_develop.png") : request.DevelopTitleTemplatePath;
        if (!await WaitForRoadmapAsync(serial, title, request.DevelopLayout, request.TitleThreshold, request.TitleWaitMs,
                request.RoadmapDisplaySettingsTitleTemplatePath, ct, unitPath, "", request.Threshold)) throw new InvalidOperationException(L.Text("未进入委托开发路线图。"));
        // 委托挑战已定位到正确作品。第一项位于固定位置，直接切回后从新画面找基准机体。
        const int firstTabX = 198, firstTabY = 255;
        await _automation.TapAsync(serial, firstTabX, firstTabY, ct);
        _log.Info(L.Format($"委托开发：点击左侧第一张路线图 ({firstTabX},{firstTabY})。"));
        await GameTiming.DelayIfPositiveAsync(request.StepDelayMs, ct);
        var unit = await FindOnRoadmapCoreAsync(serial, unitPath, "",
            request.MaxDragsPerDirection, request.DragDurationMs, request.Threshold, title, request.TitleThreshold, ct,
            preferLeftEdge: true, requestMap: DevelopmentMaps.Get(order.Offer.SeriesId), targetUnitId: order.Offer.UnitId)
            ?? throw new InvalidOperationException(L.Text("未找到委托指定的基准机体。"));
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
        if (!await WaitForRoadmapAsync(serial, title, request.DevelopLayout, request.TitleThreshold,
                request.DevelopWaitTimeoutMs, "", ct, unitPath, "", request.Threshold, request.BackButtonTemplatePath))
            throw new InvalidOperationException(L.Text("批量开发后未返回路线图。"));
        return result == DevelopResult.Completed;
    }

    internal Task<bool> WaitForRequestRoadmapAsync(string serial, DevelopRequest request, string unitPath, CancellationToken ct, bool exit = false) =>
        WaitForRoadmapAsync(serial, request.DevelopTitleTemplatePath, request.DevelopLayout, request.TitleThreshold,
            request.TitleWaitMs, request.RoadmapDisplaySettingsTitleTemplatePath, ct, unitPath, "", request.Threshold,
            exit ? request.BackButtonTemplatePath : null);
}
