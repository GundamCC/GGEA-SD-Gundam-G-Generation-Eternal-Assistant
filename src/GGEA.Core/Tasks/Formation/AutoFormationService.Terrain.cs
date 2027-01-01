using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.App.Tasks;

public sealed partial class AutoFormationService
{
    /// <summary>只在获准检查的准备页读取「不可出击」。复用整图遮罩与门槛，低分时核对同帧卡片中央的完整字形。</summary>
    internal bool HasTerrainMarker(ScreenImage screen, CancellationToken ct)
    {
        // 大区域内的透明模板在未命中时开销较大，使用推图同一灰度公式的原生搜索。
        using var matcher = new ProgressTemplateMatcher();
        if (matcher.Match(screen, _paths.UnableToSortie, SlotsRoi, Threshold, ct) is not null) return true;
        return TemplateFallback.Any(_paths.UnableToSortie,
            path => ReviewTerrainLabel(screen, Load(path), ct), ct);
    }

    // 半透明字缘在 720p 放大后混有卡片底色。按游戏标签的深色底合成原素材，
    // 对两侧做相同的小范围平滑，再同时验证笔画排列和亮度，避免误认相邻的「移动力减半」。
    private static bool ReviewTerrainLabel(ScreenImage screen, ScreenImage template, CancellationToken ct)
    {
        if (screen.Width != GameResolution.BaseWidth || screen.Height != GameResolution.BaseHeight) return false;
        var pixels = new byte[template.Width * template.Height];
        for (var i = 0; i < pixels.Length; i++)
        {
            var p = 4 * i;
            var gray = (template.Bgra[p + 2] * 299 + template.Bgra[p + 1] * 587 + template.Bgra[p] * 114) / 1000;
            var alpha = template.Bgra[p + 3];
            pixels[i] = (byte)((gray * alpha + 40 * (255 - alpha)) / 255);
        }
        using var original = Mat.FromPixelData(template.Height, template.Width, MatType.CV_8UC1, pixels);
        using var reference = new Mat();
        var kernel = new Size(5, 5);
        Cv2.GaussianBlur(original, reference, kernel, 0);
        using var frame = Mat.FromPixelData(screen.Height, screen.Width, MatType.CV_8UC4, screen.Bgra);
        foreach (var slot in UnitSlots)
        {
            ct.ThrowIfCancellationRequested();
            // 五列标签垂直中心都在 y=474 附近，仅在对应卡片内定位，排除驾驶员、支援和部队标签。
            var box = new Rect(slot.CenterX - 100, 430, 200, 88);
            if (template.Width > box.Width || template.Height > box.Height) return false;
            using var card = frame[box];
            using var gray = card.CvtColor(ColorConversionCodes.BGRA2GRAY);
            Cv2.GaussianBlur(gray, gray, kernel, 0);
            using var scores = gray.MatchTemplate(reference, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out double shape, out _, out var origin);
            if (!double.IsFinite(shape) || shape < Threshold) continue;
            using var hit = gray[new Rect(origin.X, origin.Y, template.Width, template.Height)];
            var similarity = 1 - Cv2.Norm(hit, reference, NormTypes.L2) / (255 * Math.Sqrt(pixels.Length));
            if (similarity >= Threshold) return true;
        }
        return false;
    }
}
