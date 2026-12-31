using OpenCvSharp;
using OpenCvSharp.Features2D;

namespace GGEA.App.Vision;

public sealed partial class FierceEnemyAssaultRecognizer
{
    // 1920×1080 左栏，避开页标题、底部导航与右侧同名海报。
    private static readonly Roi StoryCards = new(0, 82, 420, 900);
    private static readonly (double X, double Y)[] StoryScales =
        [(.298, .296), (.32, .32), (.245, .245), (.25, .25), (.24, .24)];

    // 前后半共用海报 Logo，左栏通过横幅人物与机体的独立裁图区分。
    private static readonly (double X, double Y)[] PhaseScales =
        [(.45, .45), (.46, .46), (.48, .48), (.50, .50), (.47, .47), (.49, .49)];

    internal TemplateMatchResult? MatchPhaseBanner(ScreenImage screen, CancellationToken ct)
        => Match(screen, StoryCards, PhaseScales, ct);

    internal bool IsPhaseBannerSelected(ScreenImage screen, CancellationToken ct)
        => MatchPhaseBanner(screen, ct) is { } card && HasSelectionArrow(screen, card);

    // 左侧青色选中箭头随当前行移动。只依据本帧重新定位的卡片检查，不沿用点击前的行号。
    private static bool HasSelectionArrow(ScreenImage screen, TemplateMatchResult card)
    {
        for (int y = Math.Max(0, card.CenterY - 28); y < Math.Min(screen.Height, card.CenterY + 16); y++)
        {
            int cyan = 0;
            for (int x = 8; x < 32; x++)
            {
                int i = (y * screen.Width + x) * 4;
                if (screen.Bgra[i] > 210 && screen.Bgra[i + 1] > 180 && screen.Bgra[i + 2] < 135) cyan++;
            }
            if (cyan >= 20) return true;
        }
        return false;
    }

    internal TemplateMatchResult? MatchStoryBanner(ScreenImage screen, CancellationToken ct)
        => Match(screen, StoryCards, StoryScales, ct) ?? MatchStoryFeatures(screen, ct);

    internal TemplateMatchResult? MatchStoryFeatures(ScreenImage screen, CancellationToken ct)
        => MatchLogoFeatures(screen, ct) ?? _fallback?.Value.MatchLogoFeatures(screen, ct);

    /// <summary>先用分散的字形关键点估算实际缩放，再在预测位置核对完整 Logo 的透明遮罩内纹理。</summary>
    private TemplateMatchResult? MatchLogoFeatures(ScreenImage screen, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var width = Math.Min(screen.Width, StoryCards.Width);
        var height = Math.Min(screen.Height - StoryCards.Y, StoryCards.Height);
        if (width <= 0 || height <= 0) return null;
        using var full = Mat.FromPixelData(screen.Height, screen.Width, MatType.CV_8UC4, screen.Bgra);
        using var patch = new Mat(full, new Rect(0, StoryCards.Y, width, height));
        using var scene = new Mat();
        Cv2.CvtColor(patch, scene, ColorConversionCodes.BGRA2GRAY);
        using var original = Mat.FromPixelData(_template.Height, _template.Width, MatType.CV_8UC4, _template.Bgra);
        using var small = new Mat();
        Cv2.Resize(original, small, new Size(), .33, .33, InterpolationFlags.Area);
        using var gray = new Mat();
        using var mask = new Mat();
        Cv2.CvtColor(small, gray, ColorConversionCodes.BGRA2GRAY);
        Cv2.ExtractChannel(small, mask, 3);
        Cv2.Threshold(mask, mask, 248, 255, ThresholdTypes.Binary);
        using var sift = SIFT.Create(2000);
        using var logoDescriptors = new Mat();
        using var sceneDescriptors = new Mat();
        sift.DetectAndCompute(gray, mask, out var logoPoints, logoDescriptors);
        if (logoDescriptors.Rows < 12) return null;
        sift.DetectAndCompute(scene, null, out var scenePoints, sceneDescriptors);
        if (sceneDescriptors.Rows < 12) return null;
        ct.ThrowIfCancellationRequested();
        using var matcher = new BFMatcher(NormTypes.L2);
        var pairs = matcher.KnnMatch(logoDescriptors, sceneDescriptors, 2)
            .Where(p => p.Length == 2 && p[0].Distance < .74 * p[1].Distance)
            .Select(p => p[0]).OrderBy(m => m.Distance).DistinctBy(m => m.TrainIdx).ToArray();
        if (pairs.Length < 12) return null;
        var from = pairs.Select(m => logoPoints[m.QueryIdx].Pt).ToArray();
        var to = pairs.Select(m => scenePoints[m.TrainIdx].Pt).ToArray();
        using var sourcePoints = InputArray.Create(from);
        using var targetPoints = InputArray.Create(to);
        using var inliers = new Mat();
        using var transform = Cv2.EstimateAffinePartial2D(sourcePoints, targetPoints, inliers,
            RobustEstimationAlgorithms.RANSAC, 2.5);
        if (transform is null || transform.Empty()) return null;
        var consistent = from.Where((_, i) => inliers.At<byte>(i) != 0).ToArray();
        if (consistent.Length < 12 || consistent.Length < .55 * pairs.Length ||
            consistent.Max(p => p.X) - consistent.Min(p => p.X) < .30 * small.Width ||
            consistent.Max(p => p.Y) - consistent.Min(p => p.Y) < .20 * small.Height) return null;
        var scale = transform.At<double>(0, 0);
        if (scale * .33 is < .18 or > .45 || Math.Abs(transform.At<double>(1, 0)) > .05 * scale) return null;

        // 锚点只定位候选，固定纹理检查排除不同作品共用的标题字形。
        var cx = transform.At<double>(0, 2) + scale * small.Width / 2 + transform.At<double>(0, 1) * small.Height / 2;
        var cy = transform.At<double>(1, 2) + scale * small.Height / 2 + transform.At<double>(1, 0) * small.Width / 2;
        var w = (int)Math.Round(scale * small.Width);
        var h = (int)Math.Round(scale * small.Height);
        var x = (int)Math.Round(cx - w / 2d);
        var y = (int)Math.Round(cy - h / 2d);
        var left = Math.Max(0, x - 5);
        var top = Math.Max(0, y - 5);
        var right = Math.Min(width, x + w + 5);
        var bottom = Math.Min(height, y + h + 5);
        if (w <= 0 || h <= 0 || right - left < w || bottom - top < h) return null;
        using var search = new Mat(scene, new Rect(left, top, right - left, bottom - top));
        using var scaled = new Mat();
        Cv2.Resize(original, scaled, new Size(w, h), 0, 0, InterpolationFlags.Area);
        Cv2.CvtColor(scaled, gray, ColorConversionCodes.BGRA2GRAY);
        Cv2.ExtractChannel(scaled, mask, 3);
        Cv2.Threshold(mask, mask, 254, 255, ThresholdTypes.Binary);
        using var scores = new Mat();
        Cv2.MatchTemplate(search, gray, scores, TemplateMatchModes.CCoeffNormed, mask);
        Cv2.MinMaxLoc(scores, out _, out double score, out _, out var pos);
        return double.IsFinite(score) && score is >= .75 and <= 1.001
            ? new(new Roi(left + pos.X, StoryCards.Y + top + pos.Y, w, h), Math.Min(1, score)) : null;
    }
}
