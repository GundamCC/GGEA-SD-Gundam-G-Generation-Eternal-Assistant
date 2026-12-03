using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.App.Tasks;

/// <summary>按主数据指定的页签纹理和颜色定位，点击前后均以当前截图核对右边框的选中态。</summary>
internal sealed class DevelopmentTabNavigator(AutomationService automation)
{
    internal sealed record TabView(Roi Bounds, bool Selected);
    internal static TabView? Read(ScreenImage frame, DevelopmentDiagram diagram, CancellationToken ct)
    {
        if (frame.Width != 1920 || frame.Height != 1080 || diagram.Tab is < 1 or > 5) return null;
        ct.ThrowIfCancellationRequested();
        using var sprite = Cv2.ImDecode(File.ReadAllBytes(ConfigService.ResolvePath(diagram.Banner)), ImreadModes.Color);
        if (sprite.Empty()) return null;
        using var art = new Mat();
        Cv2.Resize(sprite, art, new Size(281, 107), interpolation: InterpolationFlags.Area);
        // 两侧纹理排除中间的本地化作品名、左上完成标识和顶部边框扫光。
        using var mask = new Mat(art.Size(), MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(mask, new Rect(7, 32, 19, 48), Scalar.White, -1);
        Cv2.Rectangle(mask, new Rect(256, 27, 17, 55), Scalar.White, -1);
        var top = 154 + 155 * (diagram.Tab - 1);
        using var source = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Bgra);
        using var area = source[new Rect(45, top, 310, 210)];
        using var color = new Mat();
        Cv2.CvtColor(area, color, ColorConversionCodes.BGRA2BGR);
        using var scores = new Mat();
        Cv2.MatchTemplate(color, art, scores, TemplateMatchModes.CCoeffNormed, mask);
        Cv2.PatchNaNs(scores, -1);
        Cv2.MinMaxLoc(scores, out _, out var score, out _, out var at);
        if (!double.IsFinite(score) || score < .60) return null;
        using var actual = color[new Rect(at.X, at.Y, art.Width, art.Height)];
        var expectedColor = Cv2.Mean(art, mask);
        var observed = Cv2.Mean(actual, mask);
        if (Math.Max(Math.Abs(observed.Val0 - expectedColor.Val0), Math.Max(Math.Abs(observed.Val1 - expectedColor.Val1),
            Math.Abs(observed.Val2 - expectedColor.Val2))) > 30) return null;

        var bounds = new Roi(45 + at.X, top + at.Y, art.Width, art.Height);
        for (var x = bounds.X + bounds.Width - 3; x <= bounds.X + bounds.Width + 3; x++)
        {
            var bright = 0;
            for (int y = bounds.CenterY - 27; y < bounds.CenterY + 27; y++)
            {
                int i = (y * frame.Width + x) * 4;
                if (frame.Bgra[i] > 225 && frame.Bgra[i + 1] > 160 && frame.Bgra[i + 2] < 165) bright++;
            }
            if (bright >= 45) return new(bounds, true);
        }
        return new(bounds, false);
    }

    internal async Task<bool> SelectAsync(string serial, DevelopmentDiagram diagram, string titlePath, double titleThreshold, CancellationToken ct,
        Func<byte[], Task<bool>>? matchesUnit = null)
    {
        var title = new TemplateImages(string.IsNullOrWhiteSpace(titlePath)
            ? ConfigService.ResolvePath("resources/templates/develop/title_develop.png") : titlePath);
        var matcher = new TemplateMatcher();
        ScreenImage? lastFrame = null;
        var reason = "";
        async Task<TabView?> Observe(bool requireSelected)
        {
            var result = await StableObservation.FirstAsync(async () =>
            {
                var png = await automation.ScreenshotAsync(serial, ct);
                var f = lastFrame = ImageCodec.DecodePng(png);
                if (title.Match(matcher, f, titleThreshold, new(200, 0, 650, 150), ct) is null &&
                    (matchesUnit is null || !await matchesUnit(png)))
                {
                    reason = $"路线图标题未达到 {titleThreshold:P1}，也未识别到目标机体";
                    return null;
                }
                var tab = Read(f, diagram, ct);
                reason = tab is null ? "未确认目标分图纹理与颜色" : tab.Selected ? "已观察到选中边框" : "未观察到选中边框";
                return requireSelected && tab is not { Selected: true } ? null : tab;
            }, GameTiming.ShortRecognitionTimeoutMs, ct);
            if (result is null && lastFrame is not null)
            {
                ct.ThrowIfCancellationRequested();
                var step = requireSelected ? "点击后确认分图选中" : "定位目标分图";
                automation.Log.Warn($"开发分图 {diagram.Tab}：{step}失败，{reason}，尚未在该分图搜索机体");
                await automation.RecognitionEvidence.SaveContextAsync("development-tab", serial, lastFrame,
                    new { step, reason, diagram.Id, diagram.Tab, titleThreshold });
            }
            return result;
        }
        var current = await Observe(false);
        if (current is null) return false;
        if (current.Selected) return true;
        await automation.TapAsync(serial, current.Bounds.CenterX, current.Bounds.CenterY, ct);
        return await Observe(true) is not null;
    }
}
