using GGEA.App.Automation;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>选点前仅拦截遮挡画布的开发操作，选点后才可据此判断可用的开发方式。</summary>
internal sealed class DevelopmentDetailButtons(string executePath, string bulkPath)
{
    private readonly TemplateImages _enabled = new(executePath);
    private readonly TemplateImages _disabled = new(DevelopExecutionButton.DisabledTemplate);
    private readonly TemplateImages _bulk = new(bulkPath);
    private readonly TemplateMatcher _matcher = new();
    private static readonly Roi ExecuteArea = new(915, 898, 480, 182);
    internal sealed record State(DevelopButtonState Execute, Roi? Direct, Roi? Bulk, bool WrongUnit = false,
        Roi? InfoClose = null);

    // 灰态可确认详情已打开，但不能授权操作。只有整段等待结束后才用它决定是否取消详情。
    internal async Task<State?> WaitForActionAsync(Func<Task<ScreenImage>> capture, bool bulkOnly,
        int timeoutMs, CancellationToken ct, DevelopmentDetailArt? target = null)
    {
        State? inactive = null;
        double? score = null;
        var info = new DevelopmentUnitInfo();
        var action = await StableObservation.FirstAsync(async () =>
        {
            var frame = await capture();
            // 可能先看到开发按钮置灰，随后弹出前置机体详情。旧灰态不能证明当前还在开发页。
            inactive = null;
            if (info.TryRead(frame, ct, out var close))
                return close is null ? null : new State(DevelopButtonState.Unknown, null, null, InfoClose: close.Region);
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
        // 低亮度的路线图背景也可能通过灰态按钮的像素阈值。复核同一位置的字形与边框，
        // 避免误挡正常落点，或在选点后把残留的画布当成已打开的开发页。
        var disabled = _disabled.Match(template =>
        {
            var hit = _matcher.Match(frame.Bgra, frame.Width, frame.Height, template.Bgra,
                template.Width, template.Height, .87, ExecuteArea, ct: ct);
            return hit is not null && TemplateMatcher.MatchesFixedTexture(frame, template, hit.Region, .87) ? hit : null;
        }, ct);
        var bulk = _bulk.Match(_matcher, frame, .89, new(1510, 898, 390, 171), ct);
        if (enabled is null && disabled is null && bulk is null) return null;
        var execute = enabled is not null && (disabled is null || enabled.Confidence > disabled.Confidence)
            ? DevelopButtonState.Ready : disabled is not null ? DevelopButtonState.Disabled : DevelopButtonState.Unknown;
        return new(execute, execute == DevelopButtonState.Ready ? enabled!.Region : null, bulk?.Region);
    }
}
