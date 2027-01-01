using OpenCvSharp;

namespace GGEA.App.Vision;

/// <summary>强化和返回共用的单位资料标题。仅确认页面身份，不代替等级、弹窗或可点击按钮的检查。</summary>
internal static class UnitInfoTitle
{
    internal const string Key = "upgrade/title_unit_info";
    internal const double Threshold = .85;
    internal static readonly Roi Area = new(175, 0, 390, 108);

    internal static TemplateMatchResult? Match(TemplateImages titles, TemplateMatcher matcher,
        ScreenImage frame, Roi area, double threshold, CancellationToken ct) =>
        titles.Match(matcher, frame, threshold, area, ct) ?? Review(titles, frame, threshold, ct);

    // 亮色机体会透过标题栏。整图未命中时，只在原单位标题区寻找白色字形，不能凭更宽的导航区放行。
    internal static TemplateMatchResult? Review(TemplateImages titles, ScreenImage frame, double threshold, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frame.Width < Area.X + Area.Width || frame.Height < Area.Y + Area.Height) return null;
        using var source = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Bgra);
        using var crop = source[new Rect(Area.X, Area.Y, Area.Width, Area.Height)];
        using var gray = crop.CvtColor(ColorConversionCodes.BGRA2GRAY);
        using var ink = Strokes(gray);
        // 低分辨率候选仅用于原有整图匹配。复核始终以原始笔画为准，避免二次模糊抹掉字间差异。
        var title = titles.Primary;
        if (title.Width > Area.Width || title.Height > Area.Height || title.Width < 4 || title.Height < 5) return null;
        using var pixels = Mat.FromPixelData(title.Height, title.Width, MatType.CV_8UC4, title.Bgra);
        using var reference = pixels.CvtColor(ColorConversionCodes.BGRA2GRAY);
        using var strokes = Strokes(reference);
        using var scores = ink.MatchTemplate(strokes, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double shape, out _, out var origin);
        if (shape is not (>= .90 and <= 1.001)) return null;

        var rect = new Rect(origin.X, origin.Y, title.Width, title.Height);
        using var actual = gray[rect];
        using var observed = ink[rect];
        // 相关性不随整体变暗而降低。对白色实笔画按原匹配器的灰度均方根误差复核，拒绝弹窗下的暗标题。
        using var mask = reference.Threshold(219, 255, ThresholdTypes.Binary);
        int count = Cv2.CountNonZero(mask);
        if (count == 0) return null;
        var brightness = 1 - Cv2.Norm(actual, reference, NormTypes.L2, mask) / (255 * Math.Sqrt(count));
        if (brightness < threshold) return null;
        ct.ThrowIfCancellationRequested();
        var edges = EdgeAgreement(strokes, observed);
        if (edges < .90) return null;
        return new(new(Area.X + origin.X, Area.Y + origin.Y, rect.Width, rect.Height),
            Math.Min(brightness, Math.Min(shape, edges)));
    }

    // 只压低暗背景，保留灰度 150 到 235 之间经缩放的抗锯齿边缘。
    private static Mat Strokes(Mat gray)
    {
        var ink = new Mat();
        gray.ConvertTo(ink, MatType.CV_8UC1, 3, -450);
        return ink;
    }

    // 同一落点分四段比较横纵笔画的方向。缺字、纯亮块或局部相似不能由其余三段抵消。
    private static double EdgeAgreement(Mat template, Mat candidate)
    {
        using var tx = template.Sobel(MatType.CV_32F, 1, 0, 5);
        using var ty = template.Sobel(MatType.CV_32F, 0, 1, 5);
        using var cx = candidate.Sobel(MatType.CV_32F, 1, 0, 5, borderType: BorderTypes.Reflect101 | BorderTypes.Isolated);
        using var cy = candidate.Sobel(MatType.CV_32F, 0, 1, 5, borderType: BorderTypes.Reflect101 | BorderTypes.Isolated);
        double weakest = 1;
        for (var i = 0; i < 4; i++)
        {
            int left = template.Width * i / 4, right = template.Width * (i + 1) / 4;
            var segment = new Rect(left, 0, right - left, template.Height);
            using var x = tx[segment];
            using var y = ty[segment];
            using var u = cx[segment];
            using var v = cy[segment];
            double scale = Math.Sqrt((x.Dot(x) + y.Dot(y)) * (u.Dot(u) + v.Dot(v)));
            if (scale <= 0) return 0;
            weakest = Math.Min(weakest, (x.Dot(u) + y.Dot(v)) / scale);
        }
        return weakest;
    }
}
