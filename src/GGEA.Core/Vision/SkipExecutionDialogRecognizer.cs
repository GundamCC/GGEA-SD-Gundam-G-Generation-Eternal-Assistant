using GGEA.App.Config;

namespace GGEA.App.Vision;

/// <summary>标准 HARD 略过确认页的当前证据；原始帧只在单次略过期间持有，不跨关卡复用。</summary>
public sealed record SkipExecutionDialog(ScreenImage Screen, TemplateMatchResult Execute, TemplateMatchResult Cancel)
{
    internal bool IsBottomRow { get; init; }

    // 标准行的按钮中心与下层「首次」「SECRET」奖励重叠。点按钮内左侧，避免弹窗切换时打开道具详情。
    internal int ExecuteTapX => IsBottomRow ? Execute.CenterX : Execute.X + Execute.Width / 6;
}

/// <summary>验证执行与取消双按钮，并复核原弹窗标题、次数和 AP 数值，防止恢复时发起另一笔略过。</summary>
public sealed class SkipExecutionDialogRecognizer(bool eventLayout = false)
{
    private readonly StageEntryButtonRecognizer _buttons = new();
    private readonly string _execute = ConfigService.ResolvePath("resources/templates/dialog/execute.png");
    private readonly string _cancel = ConfigService.ResolvePath("resources/templates/dialog/cancel.png");
    private static readonly Roi ExecuteRegion = new(950, 770, 410, 160);
    private static readonly Roi CancelRegion = new(560, 770, 410, 160);
    // 只比较不动的字形和数字，不把按钮发光及弹窗外的动态背景当成选择变化。
    private static readonly Roi[] IdentityRegions =
    [new(850, 210, 220, 60), new(900, 440, 170, 70), new(940, 590, 120, 55), new(1330, 590, 120, 55)];

    private static readonly Roi[] EventIdentity = [new(850, 150, 220, 65), new(913, 330, 130, 102),
        new(895, 700, 135, 75), new(1295, 700, 150, 75)];

    /// <summary>匹配当前语言的完整按钮与中央文字；蓝色亮态是执行授权的额外条件。</summary>
    public SkipExecutionDialog? Recognize(ScreenImage screen, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (screen.Width != 1920 || screen.Height != 1080) return null;
        var execute = _buttons.Match(screen, _execute, eventLayout ? new(945, 910, 445, 170) : ExecuteRegion, .90, ct);
        if (execute is null || !StageEntryButtonRecognizer.HasEnabledBlueFill(screen, execute)) return null;
        var cancel = FindCancel(screen, ct);
        // 低分辨率画面归一化后「取消」的细笔画会变淡。仅在标准略过结构完整时复核，仍要求原按钮和字形都过 0.90。
        if (cancel is null && !eventLayout && HasQuantityControls(screen) && ProjectedApStart(screen).HasValue)
            cancel = _buttons.MatchResampledLabel(screen, _cancel, CancelRegion, .90, ct);
        return cancel is null ? null : new(screen, execute, cancel) { IsBottomRow = eventLayout };
    }

    // 已确认略过窗口但本批次数不可达时，只需定位取消，执行按钮的亮度不影响退出。
    internal TemplateMatchResult? FindCancel(ScreenImage screen, CancellationToken ct) =>
        _buttons.Match(screen, _cancel, eventLayout ? new(555, 910, 435, 170) : CancelRegion, .90, ct);

    // 只有右侧单箭头和「最大」箭头状态一致时，才把当前选择判作可增加或已到顶。
    // 一般关卡可能记住上次选择，不能单凭预选值截断本批。
    internal static bool? CanIncrease(ScreenImage screen)
    {
        var step = Arrow(screen, 1165, 1);
        return step == Arrow(screen, 1283, 1) ? step : null;
    }

    // 恢复时允许触摸光效遮住单箭头，仍须在数量条两端看到相向的调数控件。
    internal static bool HasQuantityControls(ScreenImage screen) =>
        Arrow(screen, 630, -1).HasValue && Arrow(screen, 1283, 1).HasValue &&
        (Arrow(screen, 749, -1).HasValue || Arrow(screen, 1165, 1).HasValue);

    private static bool? Arrow(ScreenImage screen, int tip, int direction)
    {
        if (screen.Width != 1920 || screen.Height != 1080) return null;
        // 沿箭头两条斜边取样，同时检查笔画与两侧底色的反差，纯色和触摸光效都不能授权加次。
        int bright = 0, dim = 0;
        for (int dy = -16; dy <= 16; dy++)
        {
            int x = tip - direction * Math.Abs(dy);
            int i = ((478 + dy) * screen.Width + x) * 4 + 1;
            int ink = screen.Bgra[i];
            int contrast = ink - Math.Max(screen.Bgra[i - 40], screen.Bgra[i + 40]);
            if (ink >= 190 && contrast >= 50) bright++;
            if (ink is >= 60 and <= 110 && contrast >= 14) dim++;
        }
        return bright >= 27 ? true : dim >= 27 ? false : null;
    }

    // 红色下降箭头随余额位数右移。箭头顶端三行高于所有数码，必须整段连续才可用。
    internal static int? ProjectedApStart(ScreenImage screen)
    {
        if (screen.Width != 1920 || screen.Height != 1080) return null;
        int left = -1, right = -1;
        for (int x = 1250; x < 1436; x++)
        {
            bool red = true;
            for (int y = 601; y <= 603; y++)
            {
                int i = (y * screen.Width + x) * 4;
                if (screen.Bgra[i + 2] - screen.Bgra[i] <= 26) red = false;
            }
            if (!red) continue;
            if (left < 0) left = x;
            else if (x != right + 1) return null;
            right = x;
        }
        return right - left is < 11 or > 19 ? null : right + 4;
    }

    /// <summary>固定字形区域逐像素比较，AP 或次数的一处变化就拒绝，不能被大片相同底色稀释。</summary>
    public bool IsSameSelection(SkipExecutionDialog original, SkipExecutionDialog current, CancellationToken ct)
    {
        foreach (var region in eventLayout ? EventIdentity : IdentityRegions)
        {
            if (!TemplateMatcher.MatchesUnchangedText(original.Screen, current.Screen, region, ct)) return false;
        }
        return true;
    }

}
