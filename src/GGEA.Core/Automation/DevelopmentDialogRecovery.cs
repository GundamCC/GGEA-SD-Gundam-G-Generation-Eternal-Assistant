using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.App.Automation;

/// <summary>委托列表与主界面共用的开发退出顺序。每次恢复单独记录，绝不授权勾选或执行。</summary>
internal sealed class DevelopmentDialogRecovery(string confirmPath)
{
    internal enum Stage { None, Warning, Confirm, UnitInfo, Preview, Detail, Roadmap }
    internal sealed record Observation(string Page, Roi? Button);
    private Stage _sent;
    internal bool ExitSent => _sent != Stage.None;
    private readonly TemplateMatcher _matcher = new();
    private readonly Lazy<DevelopmentWarningRecognizer?> _warning = new(() =>
        !string.IsNullOrWhiteSpace(confirmPath) && DevelopmentWarningRecognizer.TemplatesAvailable(confirmPath)
            ? new DevelopmentWarningRecognizer(confirmPath) : null);
    private readonly Lazy<TemplateImages?> _preview = DeliveryTemplate("preview");
    private readonly Lazy<TemplateImages?> _detail = DeliveryTemplate("unit_detail");
    private readonly Lazy<TemplateImages?> _cancel = DeliveryTemplate("cancel", includeLowResolution: true);

    // 部分游戏语言未提供交付开发素材，缺失时不影响通用的主页恢复。
    private static Lazy<TemplateImages?> DeliveryTemplate(string name, bool includeLowResolution = false) => new(() =>
    {
        var path = $"resources/templates/develop/delivery/{name}.png";
        return File.Exists(ConfigService.ResolvePath(path)) ? new TemplateImages(path, includeLowResolution) : null;
    });

    // 页面已确认但取消尚未亮起、或刚取消后仍看到旧帧时，保留遮罩，不能点击下层页面。
    internal Observation? ReadConfirmation(ScreenImage frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frame.Width != 1920 || frame.Height != 1080 || _warning.Value is not { } warning) return null;
        var kind = warning.ReadKind(frame, ct);
        if (kind != PrototypeWarningKind.None)
            return new(kind == PrototypeWarningKind.Locked ? "上锁机体开发警告" : "复数机体开发警告",
                Exit(Stage.Warning, warning.ReadCancel(frame, true, ct)));
        return DevelopmentWarningRecognizer.HasComparisonArrows(frame)
            ? new("确认执行开发", Exit(Stage.Confirm, warning.ReadCancel(frame, false, ct))) : null;
    }

    internal Observation? ReadDetail(ScreenImage frame, CancellationToken ct)
    {
        if (frame.Width != 1920 || frame.Height != 1080) return null;
        if (_preview.Value?.Match(_matcher, frame, .90, new(840, 40, 242, 110), ct) is not null)
            return new("开发预览", Exit(Stage.Preview, Cancel()));
        if (_detail.Value?.MatchesTitle(frame, new(0, 0, 720, 155), .85, ct) == true)
            return new("开发目标单位信息", Exit(Stage.Detail, Cancel()));
        return null;

        TemplateMatchResult? Cancel() => _cancel.Value?.Match(_matcher, frame, .90, new(665, 920, 225, 135), ct);
    }

    // 单位详情和路线图由委托流程独立核验，同样受本轮单向退出顺序约束。
    internal Roi? Exit(Stage stage, TemplateMatchResult? match)
    {
        if (match is null || stage <= _sent) return null;
        _sent = stage;
        return match.Region;
    }
}
