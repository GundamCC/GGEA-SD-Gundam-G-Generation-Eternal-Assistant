using GGEA.App.Automation;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>仅在点选目标机体后使用。任一底部按钮可确认详情页，进入批量预览仍须命中全部开发。</summary>
internal sealed class DevelopmentDetailButtons(string executePath, string bulkPath)
{
    private readonly TemplateImages _enabled = new(executePath);
    private readonly TemplateImages _disabled = new(DevelopExecutionButton.DisabledTemplate);
    private readonly TemplateImages _bulk = new(bulkPath);
    private readonly TemplateMatcher _matcher = new();
    private static readonly Roi ExecuteArea = new(915, 898, 480, 182);
    internal sealed record State(DevelopButtonState Execute, Roi? Direct, Roi? Bulk, bool WrongUnit = false);

    // 灰态可确认详情已打开，但不能授权操作。只有整段等待结束后才用它决定是否取消详情。
    internal async Task<State?> WaitForActionAsync(Func<Task<ScreenImage>> capture, bool bulkOnly,
        int timeoutMs, CancellationToken ct, DevelopmentDetailArt? target = null)
    {
        State? inactive = null;
        double? score = null;
        var action = await StableObservation.FirstAsync(async () =>
        {
            var frame = await capture();
            var state = Read(frame, ct);
            if (state is null) return null;
            if (target is not null)
            {
                var identity = target.Observe(frame, ref score, ct);
                if (identity == DevelopmentDetailArt.Decision.Different)
                    return new State(DevelopButtonState.Unknown, null, null, WrongUnit: true);
                if (identity == DevelopmentDetailArt.Decision.Waiting) return null;
            }
            if (state.Bulk is not null || (!bulkOnly && state.Direct is not null)) return state;
            inactive = state;
            return null;
        }, timeoutMs, ct);
        return action ?? inactive;
    }

    internal State? Read(ScreenImage frame, CancellationToken ct)
    {
        if (frame.Width != 1920 || frame.Height != 1080) return null;
        var enabled = _enabled.Match(_matcher, frame, .87, ExecuteArea, ct);
        var disabled = _disabled.Match(_matcher, frame, .87, ExecuteArea, ct);
        var bulk = _bulk.Match(_matcher, frame, .89, new(1510, 898, 390, 171), ct);
        if (enabled is null && disabled is null && bulk is null) return null;
        var execute = enabled is not null && (disabled is null || enabled.Confidence > disabled.Confidence)
            ? DevelopButtonState.Ready : disabled is not null ? DevelopButtonState.Disabled : DevelopButtonState.Unknown;
        return new(execute, execute == DevelopButtonState.Ready ? enabled!.Region : null, bulk?.Region);
    }
}
