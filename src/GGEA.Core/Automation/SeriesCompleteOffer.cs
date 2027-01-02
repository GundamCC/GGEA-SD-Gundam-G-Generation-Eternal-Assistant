using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Automation;

/// <summary>系列完成奖励包是限时商品。只有本帧专属标题和左侧「关闭」可授权操作，右侧「移动」始终在搜索区外。</summary>
internal sealed class SeriesCompleteOffer
{
    internal static readonly Roi TitleArea = new(536, 100, 850, 150);
    internal static readonly Roi CloseArea = new(500, 880, 460, 200);
    private const string TitlePath = "resources/templates/stage/series_complete_title.png";
    private readonly string _closePath = ConfigService.ResolvePath("resources/templates/common/close.png");
    private readonly DialogCloseRecognizer _close = new();
    private readonly Lazy<TemplateImages?> _title = new(() => File.Exists(ConfigService.ResolvePath(TitlePath))
        ? new TemplateImages(TitlePath) : null);
    internal bool CloseSent { get; private set; }
    internal sealed record Observation(TemplateMatchResult? Close);

    // 同一轮等待只发一次关闭。标题仍在但按钮未出现或已按过时，遮罩后面的入口不能接受点击。
    internal Observation? Observe(ScreenImage frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frame.Width != 1920 || frame.Height != 1080 ||
            _title.Value?.MatchesTitle(frame, TitleArea, .90, ct) != true) return null;
        var button = !CloseSent && File.Exists(_closePath)
            ? _close.Match(frame, _closePath, CloseArea, .90, ct) : null;
        CloseSent |= button is not null;
        return new(button);
    }

    /// <summary>推图业务接管本帧后必须重新取图，关闭本身不能证明已进入准备页。</summary>
    internal async Task<bool> HandleAsync(string serial, ScreenImage frame, AutomationService automation, CancellationToken ct)
    {
        var offer = await Task.Run(() => Observe(frame, ct), ct);
        if (offer is null) return false;
        await CloseAsync(serial, offer, automation, ct);
        return true;
    }

    // 输入预检发现遮罩时，先退出本次出击授权，再由原有关闭路径处理，避免在设备锁内嵌套输入。
    internal static async Task CloseAsync(string serial, Observation offer, AutomationService automation, CancellationToken ct)
    {
        if (offer.Close is { } close)
        {
            ct.ThrowIfCancellationRequested();
            await automation.TapAsync(serial, close.CenterX, close.CenterY, ct);
            automation.Log.Info(L.Text("已点击系列完成奖励包的关闭按钮，重新确认当前页面。"));
        }
    }
}
