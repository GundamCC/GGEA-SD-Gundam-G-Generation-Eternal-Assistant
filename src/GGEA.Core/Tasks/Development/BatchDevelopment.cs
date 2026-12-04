using GGEA.App.Automation;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>从已选机体详情进入全部开发，设置本批台数并执行；结算后的导航由各任务负责。</summary>
internal static class BatchDevelopment
{
    internal static async Task<DevelopResult> ExecuteAsync(AutomationService automation, IDevelopService develop,
        string serial, int quantity, DevelopRequest request, Action<string> report, CancellationToken ct,
        TemplateMatchResult? bulk = null)
    {
        if (!await PrepareAsync(automation, serial, request, report, ct, bulk)) return DevelopResult.Failed;
        return await ExecuteVerifiedAsync(automation, develop, serial, quantity, request, report, ct);
    }

    internal static async Task<bool> PrepareAsync(AutomationService automation, string serial, DevelopRequest request,
        Action<string> report, CancellationToken ct, TemplateMatchResult? bulk)
    {
        // 委托在确认点选结果时可能只看到一帧入口，直接用该帧继续同一批开发。
        bulk ??= await BallFactoryService.WaitForBulkDevelopmentAsync(automation, serial, request.DevelopAllTemplatePath, ct);
        if (bulk is null)
        {
            report(L.Text("未找到批量开发入口。"));
            return false;
        }
        await automation.TapAsync(serial, bulk.CenterX, bulk.CenterY, ct);
        var button = await DevelopExecutionButton.WaitAsync(automation, serial, request.ExecuteDevelopTemplatePath,
            request.MatchesPreviewUnit is null ? GameTiming.RecognitionTimeoutMs : request.DevelopWaitTimeoutMs, ct,
            classifyShortage: false, matchesUnit: request.MatchesPreviewUnit);
        if (button.Match is null)
        {
            if (request.MatchesPreviewUnit is not null)
                throw new InvalidOperationException(L.Text("未能在开发预览中同时确认目标机体小图和执行按钮，已停止开发。"));
            report(L.Text("未找到批量开发预览的执行按钮。"));
            return false;
        }
        return true;
    }

    // 身份通过后才进入数量和消费阶段，查找超时不能打断已经发出的开发交易。
    internal static async Task<DevelopResult> ExecuteVerifiedAsync(AutomationService automation, IDevelopService develop,
        string serial, int quantity, DevelopRequest request, Action<string> report, CancellationToken ct)
    {
        await new DevelopmentQuantityService(automation).SetAsync(serial, quantity, request.ExecuteDevelopTemplatePath,
            report, ct, current: null);
        // 数量调整后交给共用确认入口重新判断按钮亮态。
        report(L.Text("正在执行开发并等待 TAP TO NEXT…"));
        return await develop.ConfirmAsync(serial, request, ct);
    }
}
