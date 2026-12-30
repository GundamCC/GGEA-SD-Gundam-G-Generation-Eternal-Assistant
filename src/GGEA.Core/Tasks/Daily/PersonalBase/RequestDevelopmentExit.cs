using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Logging;
using GGEA.App.Vision;
using Stage = GGEA.App.Automation.DevelopmentDialogRecovery.Stage;

namespace GGEA.App.Tasks;

/// <summary>委托超时或跨刷新后，只允许沿开发弹窗、详情、路线图向外退。每层的旧帧不能再次授权退出。</summary>
internal sealed class RequestDevelopmentExit(AutomationService automation, IGgeaLog log, DevelopRequest request)
{
    internal sealed record Layer(string Page, Roi? Button, bool SeriesList = false, bool Roadmap = false);
    private readonly DevelopmentDialogRecovery _dialogs = new(request.ExecuteConfirmTemplatePath);
    private readonly DevelopService _develop = new(automation, log);
    private readonly DevelopmentSeriesNavigator _series = new(automation, log);
    private readonly DevelopmentUnitInfo _info = new();

    internal DevelopmentDialogRecovery.Observation? ReadConfirmation(ScreenImage frame, CancellationToken ct)
        => _dialogs.ReadConfirmation(frame, ct);

    internal async Task<Layer?> ReadAsync(ScreenImage frame, CancellationToken ct, bool roadmapConfirmed = false)
    {
        if (frame.Width != 1920 || frame.Height != 1080) return null;
        if (_info.TryRead(frame, ct, out var close))
            return new("单位详情", _dialogs.Exit(Stage.UnitInfo, close));
        if (_dialogs.ReadDetail(frame, ct) is { } detail)
            return new(detail.Page, detail.Button);
        if (_series.ShowsList(frame, ct)) return new("开发作品列表", null, SeriesList: true);
        var title = string.IsNullOrWhiteSpace(request.DevelopTitleTemplatePath)
            ? ConfigService.ResolvePath("resources/templates/develop/title_develop.png") : request.DevelopTitleTemplatePath;
        // 路线图入场已核实后，返回键可能晚一帧才亮起。仍须看到展开图标，不能只凭旧标题返回。
        if (!await _develop.IsOpenRequestCanvasAsync(frame, title, request.TitleThreshold, ct, roadmapConfirmed)) return null;
        var back = await automation.MatchImageAsync(frame, request.BackButtonTemplatePath,
            new() { Roi = new(0, 0, 225, 120), Threshold = RecognitionRegions.MaximumButtonThreshold }, ct);
        return new("开发路线图", _dialogs.Exit(Stage.Roadmap, back), Roadmap: true);
    }
}
