using GGEA.App.Config;

namespace GGEA.App.Vision;

internal enum PrototypeWarningKind { None, Locked, Multiple }

/// <summary>按同帧警告标记和原型卡片分类。只有单机上锁警告可以读取授权控件。</summary>
internal sealed class DevelopmentWarningRecognizer(string confirmPath)
{
    private const string Root = "resources/templates/develop/button/";
    private const string Mark = Root + "warning_mark.png";
    private const string Lock = Root + "warning_card_lock.png";
    private const string Level = "resources/templates/upgrade/first_card_lv.png";
    private const string Cancel = "resources/templates/common/button_cancel.png";

    internal static bool TemplatesAvailable(string confirmPath) =>
        new[] { Mark, Lock, Level, Cancel, confirmPath }.All(path => File.Exists(ConfigService.ResolvePath(path)));

    private readonly TemplateMatcher _matcher = new();
    private readonly TemplateImages _mark = new(Mark);
    private readonly TemplateImages _lock = new(Lock, includeLowResolution: true);
    private readonly TemplateImages _level = new(Level, includeLowResolution: true);
    private readonly Lazy<TemplateImages> _unchecked = new(() => new(Root + "warning_unchecked.png"));
    private readonly Lazy<TemplateImages> _checked = new(() => new(Root + "warning_checked.png"));
    private readonly TemplateImages _execute = new(confirmPath);
    private readonly TemplateImages _cancel = new(Cancel);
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

    internal bool HasWarningMark(ScreenImage frame, CancellationToken ct) =>
        frame.Width == 1920 && frame.Height == 1080 &&
        _mark.Match(_matcher, frame, .90, new(30, 137, 85, 80), ct) is not null;

    internal PrototypeWarningKind ReadKind(ScreenImage frame, CancellationToken ct)
    {
        if (!HasWarningMark(frame, ct)) return PrototypeWarningKind.None;

        // 四行说明把原型卡下移了 135 像素。只读相邻两张卡的 LV 字形，等级位数、机体和锁标都可变。
        // 短版警告若同样列出多台，优先保护库存，不能按首卡的锁标进入单机授权流程。
        bool LevelAt(int x, int y) => _level.Match(_matcher, frame, .90, new(x, y, 78, 53), ct) is not null;
        if (LevelAt(76, 460) && LevelAt(256, 460)) return PrototypeWarningKind.Multiple;
        if (LevelAt(256, 325))
            return LevelAt(76, 325) ? PrototypeWarningKind.Multiple : PrototypeWarningKind.None;
        // 第二张卡淡入时可能只出现锁。此时等卡片画全，禁止按第一枚锁授权。
        if (!HasLock(frame, new(135, 275, 105, 90), ct) || HasLock(frame, new(315, 275, 105, 90), ct))
            return PrototypeWarningKind.None;
        return PrototypeWarningKind.Locked;
    }

    internal bool Visible(ScreenImage frame, CancellationToken ct) => ReadKind(frame, ct) != PrototypeWarningKind.None;

    // 取消和执行按钮为多种弹窗共用。确认页的两行属性中间各有一个蓝色右箭头。
    internal static bool HasComparisonArrows(ScreenImage frame)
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
        // 警告淡出时卡片可能先消失，不能把仍有警告标记的混合帧当作下一层确认。
        if (warning ? !Visible(frame, ct) :
            !HasComparisonArrows(frame) || HasWarningMark(frame, ct) || Execute(frame, ct) is null) return null;
        return _cancel.Match(_matcher, frame, .85, new(555, 911, 430, 164), ct);
    }

    private TemplateMatchResult? Execute(ScreenImage frame, CancellationToken ct) =>
        _execute.Match(_matcher, frame, .85, new(925, 900, 450, 180), ct);

    internal TemplateMatchResult? ReadAuthorization(ScreenImage frame, bool ready, CancellationToken ct)
    {
        if (ReadKind(frame, ct) != PrototypeWarningKind.Locked) return null;
        var on = _checked.Value.Match(_matcher, frame, .90, BoxArea, ct);
        var off = _unchecked.Value.Match(_matcher, frame, .90, BoxArea, ct);
        var selected = on is not null && (off is null || on.Confidence > off.Confidence);
        return ready ? (selected ? Execute(frame, ct) : null) : (selected ? null : off);
    }
}
