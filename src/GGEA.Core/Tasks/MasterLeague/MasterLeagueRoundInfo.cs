using System.Runtime.InteropServices;
using GGEA.App.Config;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.App.Tasks;

/// <summary>同名情报窗有两种布局，只有旧版标题能授权右上角的固定落点。</summary>
internal sealed class MasterLeagueRoundInfo
{
    internal const string ClosePath = "resources/templates/common/close.png";
    private readonly TemplateImages _title = new(MasterLeagueService.RoundStageInfoTemplate);
    private readonly TemplateMatcher _matcher = new();
    private readonly DialogCloseRecognizer _close = new();
    private readonly ScreenImage _compact;

    /// <summary>全屏版标题缩至原字形的约 88%，只在本次联盟任务内生成一次。</summary>
    internal MasterLeagueRoundInfo()
    {
        var image = _title.Primary;
        using var source = Mat.FromPixelData(image.Height, image.Width, MatType.CV_8UC4, image.Bgra);
        using var scaled = new Mat();
        Cv2.Resize(source, scaled, new Size(500, 55), interpolation: InterpolationFlags.Area);
        var pixels = new byte[scaled.Width * scaled.Height * 4];
        Marshal.Copy(scaled.Data, pixels, 0, pixels.Length);
        _compact = new ScreenImage { Width = scaled.Width, Height = scaled.Height, Bgra = pixels };
    }

    /// <summary>标题先出现时仍由弹窗独占当前帧。只允许紧随该标题的新帧补认一次流光中的关闭按钮。</summary>
    internal (bool Visible, (int X, int Y)? Close) Observe(ScreenImage screen, bool awaitingButton, CancellationToken ct)
    {
        if (screen.Width != GameResolution.BaseWidth || screen.Height != GameResolution.BaseHeight)
            return (false, null);
        var title = _matcher.Match(screen.Bgra, screen.Width, screen.Height, _compact.Bgra,
            _compact.Width, _compact.Height, .90, new Roi(700, 35, 520, 74), ct: ct);
        if (title is null && _title.Match(_matcher, screen, .90, new Roi(668, 148, 584, 79), ct) is not null)
            return (true, (1547, 188));
        if (title is null && !awaitingButton) return (false, null);
        var button = _close.Match(screen, ConfigService.ResolvePath(ClosePath), new Roi(710, 880, 500, 200), .90, ct);
        if (button is not null) return (true, (button.CenterX, button.CenterY));
        return (title is not null, null);
    }
}
