using GGEA.App.Automation;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>警告标记和首张素材卡的锁须同帧出现，才把底部控件解释为上锁机体开发授权。</summary>
internal sealed class LockedPrototypeWarning(string confirmPath)
{
    private const string Root = "resources/templates/develop/button/";
    private readonly TemplateMatcher _matcher = new();
    private readonly TemplateImages _mark = new(Root + "warning_mark.png");
    private readonly TemplateImages _lock = new(Root + "warning_card_lock.png", includeLowResolution: true);
    private readonly TemplateImages _unchecked = new(Root + "warning_unchecked.png");
    private readonly TemplateImages _checked = new(Root + "warning_checked.png");
    private readonly TemplateImages _execute = new(confirmPath);
    private readonly TemplateImages _cancel = new("resources/templates/common/button_cancel.png");
    private static readonly Roi BoxArea = new(980, 795, 125, 115);
    private static readonly byte[] LockMask = CreateLockMask();

    // 同一枚锁左侧会透出不同机体的立绘。仅比较锁形和底色，避开 720p 插值混入的边缘。
    private static byte[] CreateLockMask()
    {
        var mask = new byte[39 * 27];
        for (int y = 2; y < 25; y++) Array.Fill(mask, (byte)255, y * 39 + 13, 22);
        return mask;
    }

    private bool HasLock(ScreenImage frame, Roi area, CancellationToken ct) =>
        _lock.Match(image => _matcher.Match(frame.Bgra, frame.Width, frame.Height,
            image.Bgra, image.Width, image.Height, .90, area,
            image is { Width: 39, Height: 27 } ? LockMask : null, ct), ct) is not null;

    // 仅在直接开发的第二层执行按钮命中后检查左侧前置机体，不读右侧产物的锁。
    internal bool HasLockedSource(ScreenImage frame, CancellationToken ct) =>
        frame.Width == 1920 && frame.Height == 1080 && HasLock(frame, new(210, 280, 77, 68), ct);

    internal bool Visible(ScreenImage frame, CancellationToken ct) =>
        frame.Width == 1920 && frame.Height == 1080 &&
        _mark.Match(_matcher, frame, .90, new(30, 137, 85, 80), ct) is not null &&
        HasLock(frame, new(135, 275, 105, 90), ct);

    // 取消和执行按钮为多种弹窗共用。确认页的两行属性中间各有一个蓝色右箭头。
    private static bool HasComparisonArrows(ScreenImage frame)
    {
        bool Stroke(int x, int y, int backgroundX)
        {
            int p = (y * frame.Width + x) * 4;
            int red = frame.Bgra[p + 2];
            return frame.Bgra[p] - red > 23 && frame.Bgra[(y * frame.Width + backgroundX) * 4 + 2] - red > 65;
        }
        bool Arrow(int y) => Stroke(955, y - 6, 962) && Stroke(962, y, 955) && Stroke(955, y + 6, 962);
        return Arrow(803) && Arrow(859);
    }

    internal TemplateMatchResult? ReadCancel(ScreenImage frame, bool warning, CancellationToken ct)
    {
        if (frame.Width != 1920 || frame.Height != 1080) return null;
        if (!warning && (!HasComparisonArrows(frame) || Execute(frame, ct) is null)) return null;
        if (Visible(frame, ct) != warning) return null;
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

    internal async Task<DevelopResult> CancelConfirmationAsync(AutomationService automation, string serial,
        int timeoutMs, CancellationToken ct, ScreenImage? initialFrame = null)
    {
        var cancel = await StableObservation.FirstAsync(async () =>
        {
            var frame = initialFrame ?? await automation.CaptureScreenAsync(serial, ct);
            initialFrame = null;
            return ReadCancel(frame, false, ct);
        }, timeoutMs, ct);
        if (cancel is null) return DevelopResult.Failed;
        await automation.TapAsync(serial, cancel.CenterX, cancel.CenterY, ct);
        return DevelopResult.LockedPrototypeCanceled;
    }

    internal async Task<DevelopResult?> HandleAsync(AutomationService automation, string serial, DevelopRequest request,
        Action<string> report, CancellationToken ct, ScreenImage? initialFrame = null)
    {
        // 等待结果时命中的警告可能只亮一帧。只给第一次观察使用，任何点击后都重新截图。
        async Task<ScreenImage> NextAsync()
        {
            var frame = initialFrame;
            initialFrame = null;
            return frame ?? await automation.CaptureScreenAsync(serial, ct);
        }

        if (request.ProtectLockedDevelopment)
        {
            report(L.Text("默认开发素材已上锁，正在取消警告和直接开发确认。"));
            var cancel = await StableObservation.FirstAsync(async () => ReadCancel(await NextAsync(), true, ct),
                request.DevelopWaitTimeoutMs, ct);
            if (cancel is null) return DevelopResult.Failed;
            await automation.TapAsync(serial, cancel.CenterX, cancel.CenterY, ct);
            return await CancelConfirmationAsync(automation, serial, request.DevelopWaitTimeoutMs, ct);
        }
        report(L.Text("允许使用上锁机体，正在确认警告页的勾选框与执行按钮。"));
        bool checkedOnce = false;
        while (true)
        {
            var action = await StableObservation.FirstAsync(async () =>
            {
                var frame = await NextAsync();
                if (ReadAuthorization(frame, true, ct) is { } execute) return new Button(execute.Region, true);
                return !checkedOnce && ReadAuthorization(frame, false, ct) is { } box ? new Button(box.Region, false) : null;
            }, request.DevelopWaitTimeoutMs, ct);
            if (action is null || request.IsRequestCurrent?.Invoke() == false) return DevelopResult.Failed;
            await automation.TapAsync(serial, action.Area.CenterX, action.Area.CenterY, ct);
            if (action.Execute) return null;
            checkedOnce = true;
        }
    }

    private sealed record Button(Roi Area, bool Execute);
}
