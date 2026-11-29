using System.IO;
using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>仅在点选目标机体后使用。任一底部按钮可确认详情页，进入批量预览仍须命中全部开发。</summary>
internal sealed class DevelopmentDetailButtons(string executePath, string bulkPath)
{
    private readonly TemplateImages _enabled = new(executePath);
    private const string DetailEnabledPath = "resources/templates/develop/button/button_detail_execute_enabled.png";
    private readonly TemplateImages? _detailEnabled = File.Exists(ConfigService.ResolvePath(DetailEnabledPath))
        ? new(DetailEnabledPath) : null;
    private readonly TemplateImages _disabled = new(DevelopExecutionButton.DisabledTemplate);
    private readonly TemplateImages _bulk = new(bulkPath);
    private readonly TemplateMatcher _matcher = new();
    private static readonly Roi ExecuteArea = new(915, 898, 480, 182);
    internal sealed record State(DevelopButtonState Execute, Roi? Direct, Roi? Bulk);

    internal State? Read(ScreenImage frame, CancellationToken ct)
    {
        if (frame.Width != 1920 || frame.Height != 1080) return null;
        var enabled = _detailEnabled?.Match(_matcher, frame, .87, ExecuteArea, ct)
            ?? _enabled.Match(_matcher, frame, .87, ExecuteArea, ct);
        var disabled = _disabled.Match(_matcher, frame, .87, ExecuteArea, ct);
        var bulk = _bulk.Match(_matcher, frame, .89, new(1510, 898, 390, 171), ct);
        if (enabled is null && disabled is null && bulk is null) return null;
        var execute = enabled is not null && (disabled is null || enabled.Confidence > disabled.Confidence)
            ? DevelopButtonState.Ready : disabled is not null ? DevelopButtonState.Disabled : DevelopButtonState.Unknown;
        return new(execute, execute == DevelopButtonState.Ready ? enabled!.Region : null, bulk?.Region);
    }
}
