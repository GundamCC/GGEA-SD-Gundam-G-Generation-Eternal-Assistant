using GGEA.App.Automation;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>按顺序只关闭已选的 SR、R，再勾选开发单位。状态回退时只能等待新画面。</summary>
internal enum DismantleFilterStep { Start, DisableSr, DisableR, EnableDevelopment, Confirm }

/// <summary>同一帧的筛选结果。只有两组中其余选项均符合要求时，才会返回可操作的结果。</summary>
internal sealed record DismantleFilterAction(DismantleFilterStep Step, Roi Button);

/// <summary>用 N 图标定位滚动列表，逐个识别复选框。看不见、被遮挡和未勾选是不同的状态。</summary>
internal sealed class DismantleFilterRecognizer(AutomationService automation)
{
    internal const string Confirm = "resources/templates/common/button_confirm.png";
    internal const string Normal = "resources/templates/upgrade/option/rarity_n.png";
    internal const string Checked = "resources/templates/develop/button/warning_checked.png";
    internal const string Unchecked = "resources/templates/develop/button/warning_unchecked.png";
    private readonly TemplateMatcher _matcher = new();
    private readonly TemplateImageCache _images = new();

    private TemplateMatchResult? Find(ScreenImage screen, string path, Roi area, CancellationToken ct) =>
        TemplateFallback.Match(path, file => WorkLogoVision.MatchControlTemplate(_matcher, screen,
            _images.Load(file), area, .90, false, ct), ct, automation.Resources);

    // 从列表顶端到底端，N 始终可见。上排四个稀有度与来源同时完整可见时才允许操作。
    internal int? NormalRow(ScreenImage screen, CancellationToken ct) =>
        Find(screen, Normal, new(184, 145, 155, 755), ct)?.CenterY;

    internal static bool BothRowsVisible(int y) => y is >= 280 and <= 490;

    /// <summary>四列间距 432。来源的「其他」在第 4 列，不能把第 3 列空白当成未勾选。</summary>
    internal DismantleFilterAction? Read(ScreenImage screen, int y, CancellationToken ct)
    {
        if (!BothRowsVisible(y)) return null;
        var rarity = y - 96;
        var source = y + 371;
        if (Box(150, rarity) is not { On: false } || Box(582, rarity) is not { On: false } ||
            Box(150, y) is not { On: true } || Box(1014, rarity) is not { } sr ||
            Box(1446, rarity) is not { } r || Box(150, source) is not { } development ||
            Box(582, source) is not { On: false } || Box(1446, source) is not { On: false })
            return null;

        // 再以当前语言的「开发单位」文字确认来源行，避免把上面的类型或下面的其他条件当成来源。
        var label = development.On ? "option_dev_unit_on.png" : "option_dev_unit_off.png";
        if (Find(screen, "resources/templates/upgrade/option/" + label, new(90, source - 55, 285, 110), ct) is null)
            return null;

        if (sr.On) return new(DismantleFilterStep.DisableSr, sr.Button);
        if (r.On) return new(DismantleFilterStep.DisableR, r.Button);
        if (!development.On) return new(DismantleFilterStep.EnableDevelopment, development.Button);

        // 不能把这一帧的勾选状态带到下一帧才出现的确定按钮上。
        var confirm = automation.MatchTemplates(screen, Confirm, new WaitOptions
            { Region = RecognitionRegion.BottomButtons, Threshold = .85, AllowGlobalContinuation = false }, ct);
        return confirm is null ? null : new(DismantleFilterStep.Confirm, confirm.Region);

        (bool On, Roi Button)? Box(int x, int centerY)
        {
            var area = new Roi(x - 51, centerY - 48, 102, 96);
            var on = Find(screen, Checked, area, ct);
            var off = Find(screen, Unchecked, area, ct);
            if (on is not null && off is null && DismantleService.CountOptionBluePixels(screen, on) >= 100)
                return (true, on.Region);
            if (off is not null && on is null && DismantleService.CountOptionBluePixels(screen, off) <= 20)
                return (false, off.Region);
            return null;
        }
    }
}
