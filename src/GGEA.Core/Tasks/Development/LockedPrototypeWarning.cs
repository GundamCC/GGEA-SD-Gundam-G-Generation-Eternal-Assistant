using GGEA.App.Automation;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>警告标记和首张素材卡的锁须同帧出现，才把底部控件解释为上锁机体开发授权。</summary>
internal sealed class LockedPrototypeWarning(string confirmPath)
{
    private const string Root = "resources/templates/develop/button/";
    private readonly TemplateMatcher _matcher = new();
    private readonly TemplateImages _mark = new(Root + "warning_mark.png");
    private readonly TemplateImages _lock = new(Root + "warning_card_lock.png");
    private readonly TemplateImages _unchecked = new(Root + "warning_unchecked.png");
    private readonly TemplateImages _checked = new(Root + "warning_checked.png");
    private readonly TemplateImages _execute = new(confirmPath);
    private readonly TemplateImages _cancel = new("resources/templates/common/button_cancel.png");
    private static readonly Roi BoxArea = new(980, 795, 125, 115);

    internal bool Visible(ScreenImage frame, CancellationToken ct) =>
        frame.Width == 1920 && frame.Height == 1080 &&
        _mark.Match(_matcher, frame, .90, new(30, 137, 85, 80), ct) is not null &&
        _lock.Match(_matcher, frame, .90, new(135, 275, 105, 90), ct) is not null;

    internal TemplateMatchResult? ReadCancel(ScreenImage frame, bool warning, CancellationToken ct)
    {
        if (Visible(frame, ct) != warning || (!warning && Execute(frame, ct) is null)) return null;
        return _cancel.Match(_matcher, frame, .85, new(555, 911, 430, 164), ct);
    }

    private TemplateMatchResult? Execute(ScreenImage frame, CancellationToken ct) =>
        _execute.Match(_matcher, frame, .85, new(925, 900, 450, 180), ct);

    internal TemplateMatchResult? ReadAuthorization(ScreenImage frame, bool ready, CancellationToken ct)
    {
        if (!Visible(frame, ct)) return null;
        var on = _checked.Match(_matcher, frame, .90, BoxArea, ct);
        var off = _unchecked.Match(_matcher, frame, .90, BoxArea, ct);
        var selected = on is not null && (off is null || on.Confidence > off.Confidence);
        return ready ? (selected ? Execute(frame, ct) : null) : (selected ? null : off);
    }

    internal async Task<DevelopResult?> HandleAsync(AutomationService automation, string serial, DevelopRequest request,
        Action<string> report, CancellationToken ct)
    {
        async Task<bool> TapAsync(Func<ScreenImage, TemplateMatchResult?> read, bool requireCurrent = false)
        {
            var area = await StableObservation.WaitAsync(async () => read(await automation.CaptureScreenAsync(serial, ct)) is { } hit ? new Button(hit.Region) : null,
                (a,b) => a == b, request.DevelopWaitTimeoutMs, ct);
            if (area is null || (requireCurrent && request.IsRequestCurrent?.Invoke() == false)) return false;
            await automation.TapAsync(serial, area.Area.CenterX, area.Area.CenterY, ct);
            return true;
        }

        if (request.ProtectLockedDevelopment)
        {
            report("默认开发素材已上锁，正在取消警告和直接开发确认。");
            return await TapAsync(f => ReadCancel(f, true, ct)) && await TapAsync(f => ReadCancel(f, false, ct))
                ? DevelopResult.LockedPrototypeCanceled : DevelopResult.Failed;
        }
        report("允许使用上锁机体，正在确认警告页的勾选框与执行按钮。");
        var frame = await automation.CaptureScreenAsync(serial, ct);
        if (ReadAuthorization(frame, true, ct) is null &&
            !await TapAsync(f => ReadAuthorization(f, false, ct), true)) return DevelopResult.Failed;
        return await TapAsync(f => ReadAuthorization(f, true, ct), true) ? null : DevelopResult.Failed;
    }

    private sealed record Button(Roi Area);
}
