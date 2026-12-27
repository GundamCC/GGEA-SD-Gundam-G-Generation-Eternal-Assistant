using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.App.Tasks;

/// <summary>从机体下方的持有数框还原可见节点。仅在整张缩略图和可见节点共同唯一定位时局部复核机体。</summary>
internal static class DevelopmentNodeLayout
{
    internal static TemplateMatchResult? Match(ScreenImage frame, DevelopmentDiagram diagram, string unitId,
        string artPath, CancellationToken ct, out (int X, int Y)? reveal)
    {
        reveal = null;
        var target = diagram.Nodes?.FirstOrDefault(n => n.UnitId == unitId);
        if (target is null || frame.Width != 1920 || frame.Height != 1080) return null;
        using var raw = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Bgra);
        using var gray = raw.CvtColor(ColorConversionCodes.BGRA2GRAY);
        var plates = ReadPlates(gray, ct);
        reveal = RevealCoveredArt(plates);
        if (plates.Count < 3) return null;
        // 同一行或同一列不能独立给出二维位置。
        var size = plates.Select(p => p.Width).Order().ElementAt(plates.Count / 2);
        if (plates.Max(p => p.X) - plates.Min(p => p.X) < size || plates.Max(p => p.Y) - plates.Min(p => p.Y) < size)
            return null;
        var cell = size * 1.85;
        Rect? predicted = null;
        var origin = plates.MinBy(p => p.Y);
        foreach (var anchor in diagram.Nodes!)
        {
            ct.ThrowIfCancellationRequested();
            DevelopmentNode? At(Rect p)
            {
                double x = anchor.Column + (p.X - origin.X) / cell, y = anchor.Row + (p.Y - origin.Y) / cell;
                return diagram.Nodes.FirstOrDefault(n => Math.Abs(n.Column - x) < .36 && Math.Abs(n.Row - y) < .36);
            }
            var fitted = plates.Select(At).ToArray();
            if (fitted.Any(n => n is null) || fitted.Distinct().Count() != plates.Count) continue;
            int index = Array.IndexOf(fitted, target);
            if (index < 0 || predicted is { } other && other != plates[index]) return null;
            predicted = plates[index];
        }
        if (predicted is not { } plate || DevelopmentMinimap.Identify(frame, ct)?.Diagram != diagram.Id) return null;

        // 标题和奖励可能遮住头部。只在已定位节点附近验证躯干，并用同一帧的立绘位置作为落点。
        using var art = Cv2.ImDecode(File.ReadAllBytes(artPath), ImreadModes.Unchanged);
        using var color = raw.CvtColor(ColorConversionCodes.BGRA2BGR);
        TemplateMatchResult? best = null;
        foreach (var nativeWidth in new[] { 120, 114, 108, 103, 99 })
        {
            ct.ThrowIfCancellationRequested();
            double scale = (double)plate.Width / nativeWidth;
            using var scaled = art.Resize(default, scale, scale);
            var part = new Rect(scaled.Width / 5, scaled.Height * 2 / 5,
                scaled.Width * 4 / 5 - scaled.Width / 5, scaled.Height * 17 / 20 - scaled.Height * 2 / 5);
            int x = (int)(plate.X - plate.Width * .12) - scaled.Width / 2;
            int y = (int)(plate.Y - plate.Width * 1.5) - scaled.Height / 2;
            int range = (int)(plate.Width * .45);
            var region = new Rect(x + part.X - range, y + part.Y - range, part.Width + 2 * range, part.Height + 2 * range)
                .Intersect(new Rect(360, 100, 1560, 980));
            if (region.Width < part.Width || region.Height < part.Height) continue;
            using var patch = scaled[part];
            using var rgb = patch.CvtColor(ColorConversionCodes.BGRA2BGR);
            using var alpha = patch.ExtractChannel(3);
            using var mask = alpha.Threshold(249, 255, ThresholdTypes.Binary);
            if (Cv2.CountNonZero(mask) < 64) continue;
            using var roi = color[region];
            using var scores = roi.MatchTemplate(rgb, TemplateMatchModes.CCoeffNormed, mask);
            Cv2.PatchNaNs(scores, -1);
            Cv2.Threshold(scores, scores, 1.001, 0, ThresholdTypes.TozeroInv);
            Cv2.MinMaxLoc(scores, out _, out double score, out _, out var at);
            if (score < .80 || best is not null && score <= best.Confidence) continue;
            var hit = new TemplateMatchResult(new(region.X + at.X - part.X, region.Y + at.Y - part.Y, scaled.Width, scaled.Height), score);
            if (RoadmapViewport.CanSelect(hit.CenterX, hit.CenterY) &&
                RoadmapUnitTemplate.AcceptsLandmark(target.Sprite, color, new Rect(hit.X, hit.Y, hit.Width, hit.Height)))
                best = hit;
        }
        return best;
    }

    // 雷电的先锋式和工兵失败帧只剩顶排的持有数框，机体被标题或奖励盖住。
    // 单个数框只提供取景方向，不能确定机体身份或授权点击。
    private static (int X, int Y)? RevealCoveredArt(List<Rect> plates)
    {
        (int X, int Y)? best = null;
        foreach (var p in plates)
        {
            int x = (int)(p.X - .12 * p.Width), y = (int)(p.Y - 1.5 * p.Width);
            if (RoadmapViewport.CanSelect(x, y) && x >= 430 && y >= 225 && y <= 1000) return null;
            int dx = Math.Clamp(Math.Clamp(x, 565, 1580) - x, -320, 320);
            int dy = Math.Clamp(Math.Clamp(y, 385, 810) - y, -340, 340);
            if (best is null || Math.Abs(dx) + Math.Abs(dy) < Math.Abs(best.Value.X) + Math.Abs(best.Value.Y))
                best = (dx, dy);
        }
        return best;
    }

    // 定向移动仍未命中时，画面中央的其他机体不能否决顶栏下被遮住的节点。
    internal static (int X, int Y)? RevealTopRow(ScreenImage frame, CancellationToken ct)
    {
        using var raw = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Bgra);
        using var gray = raw.CvtColor(ColorConversionCodes.BGRA2GRAY);
        var clipped = ReadPlates(gray, ct).Where(p => p.Y - 1.5 * p.Width < 225).ToList();
        return RevealCoveredArt(clipped);
    }

    private static List<Rect> ReadPlates(Mat gray, CancellationToken ct)
    {
        var plates = new List<Rect>();
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        foreach (var threshold in new[] { 12, 30 })
        {
            ct.ThrowIfCancellationRequested();
            using var edges = gray.Canny(threshold, threshold * 2);
            using var closed = edges.MorphologyEx(MorphTypes.Close, kernel);
            Cv2.FindContours(closed, out Point[][] contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
            foreach (var contour in contours)
            {
                var p = Cv2.BoundingRect(contour);
                if (!RoadmapViewport.CanSelect(p.X + p.Width / 2, p.Y + p.Height / 2) ||
                    p.Width is < 45 or > 170 || p.Height is < 15 or > 65 ||
                    (double)p.Width / p.Height is < 2.55 or > 3.3 || Cv2.ContourArea(contour) < .76 * p.Width * p.Height ||
                    plates.Any(r => Math.Abs(r.X - p.X) + Math.Abs(r.Y - p.Y) < 10)) continue;
                using var inside = gray[new Rect(p.X + 5, p.Y + 4, p.Width - 10, p.Height - 8)];
                using var text = inside.Threshold(138, 255, ThresholdTypes.Binary);
                var fraction = Cv2.CountNonZero(text) / (double)inside.Total();
                if (fraction is >= .02 and <= .55 && inside.Mean().Val0 <= 110) plates.Add(p);
            }
        }
        return plates;
    }
}
