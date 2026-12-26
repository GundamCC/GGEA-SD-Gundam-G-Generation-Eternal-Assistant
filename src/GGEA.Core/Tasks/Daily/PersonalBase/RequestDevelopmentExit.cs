using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Logging;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>委托超时或跨刷新后，只允许沿开发弹窗、详情、路线图向外退。每层的旧帧不能再次授权退出。</summary>
internal sealed class RequestDevelopmentExit(AutomationService automation, IGgeaLog log, DevelopRequest request)
{
    internal sealed record Layer(string Page, Roi? Button, bool SeriesList = false, bool Roadmap = false);
    private enum Stage { None, LockedWarning, Confirm, UnitInfo, Preview, Detail, Roadmap }
    private Stage _sent;
    private LockedPrototypeWarning? _warning;
    private readonly DevelopService _develop = new(automation, log);
    private readonly DevelopmentSeriesNavigator _series = new(automation, log);
    private readonly TemplateMatcher _matcher = new();
    private readonly DevelopmentUnitInfo _info = new();
    private readonly TemplateImages _preview = new("resources/templates/develop/delivery/preview.png");
    private readonly TemplateImages _detail = new("resources/templates/develop/delivery/unit_detail.png");
    private readonly TemplateImages _cancel = new("resources/templates/develop/delivery/cancel.png");

    // 恢复时即使允许使用上锁机体，也只能逐层取消。已识别的警告须挡住下层页面，不能穿透点击。
    internal Layer? ReadConfirmation(ScreenImage frame, CancellationToken ct)
    {
        if (frame.Width != 1920 || frame.Height != 1080 || string.IsNullOrWhiteSpace(request.ExecuteConfirmTemplatePath)) return null;
        _warning ??= new(request.ExecuteConfirmTemplatePath);
        if (_warning.Visible(frame, ct))
            return Exit(Stage.LockedWarning, "上锁机体开发警告", _warning.ReadCancel(frame, true, ct));
        return _warning.ReadCancel(frame, false, ct) is { } cancel
            ? Exit(Stage.Confirm, "确认执行开发", cancel) : null;
    }

    internal async Task<Layer?> ReadAsync(ScreenImage frame, CancellationToken ct, bool roadmapConfirmed = false)
    {
        if (frame.Width != 1920 || frame.Height != 1080) return null;
        if (_info.TryRead(frame, ct, out var close))
            return Exit(Stage.UnitInfo, "单位详情", close);
        if (_preview.Match(_matcher, frame, .90, new(840, 40, 242, 110), ct) is not null)
            return Exit(Stage.Preview, "开发预览", Cancel());
        if (_detail.MatchesTitle(frame, new(0, 0, 720, 155), .85, ct))
            return Exit(Stage.Detail, "开发目标单位信息", Cancel());
        if (_series.ShowsList(frame, ct)) return new("开发作品列表", null, SeriesList: true);
        var title = string.IsNullOrWhiteSpace(request.DevelopTitleTemplatePath)
            ? ConfigService.ResolvePath("resources/templates/develop/title_develop.png") : request.DevelopTitleTemplatePath;
        // 路线图入场已核实后，返回键可能晚一帧才亮起。仍须看到展开图标，不能只凭旧标题返回。
        if (!await _develop.IsOpenRequestCanvasAsync(frame, title, request.TitleThreshold, ct, roadmapConfirmed)) return null;
        var back = await automation.MatchImageAsync(frame, request.BackButtonTemplatePath,
            new() { Roi = new(0, 0, 225, 120), Threshold = RecognitionRegions.MaximumButtonThreshold }, ct);
        return Exit(Stage.Roadmap, "开发路线图", back);

        TemplateMatchResult? Cancel() => _cancel.Match(_matcher, frame, .90, new(665, 920, 225, 135), ct);
    }

    private Layer Exit(Stage stage, string page, TemplateMatchResult? match)
    {
        if (match is null || stage <= _sent) return new(page, null, Roadmap: stage == Stage.Roadmap);
        _sent = stage;
        return new(page, match.Region, Roadmap: stage == Stage.Roadmap);
    }
}
