using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>开发中的只读「单位详情」。右侧「获取途径」只标识页面，唯一允许的操作是关闭。</summary>
internal sealed class DevelopmentUnitInfo
{
    private const string Obtain = "resources/templates/base/character_requests/button_obtain.png";
    private readonly TemplateImages? _obtain = File.Exists(ConfigService.ResolvePath(Obtain)) ? new(Obtain) : null;
    private readonly TemplateImages _close = new("resources/templates/common/close.png");
    private readonly TemplateMatcher _matcher = new();
    private bool _waitingForClose;

    // 复用委托的同款字形。详情页的底色不同，去除背景亮度后只在该页的固定位置比对。
    internal bool Visible(ScreenImage frame, CancellationToken ct) =>
        frame.Width == 1920 && frame.Height == 1080 &&
        _obtain?.MatchesTitle(frame, new(1400, 650, 340, 160), .90, ct) == true;

    internal bool TryRead(ScreenImage frame, CancellationToken ct, out TemplateMatchResult? close)
    {
        close = null;
        if (!_waitingForClose && !Visible(frame, ct)) return false;
        close = _close.Match(_matcher, frame, .90, new(700, 910, 520, 164), ct);
        _waitingForClose = close is null;
        return true;
    }
}
