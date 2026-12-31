using OpenCvSharp;

namespace GGEA.App.Vision;

public sealed partial class FierceEnemyAssaultRecognizer
{
    // 普通与特殊模式共用「强敌来袭」主标题，只有普通卡下方还有 FIERCE ENEMY ASSAULT。
    // 此检查只用于强敌入口，不改变限时活动共用的海报、期别和故事横幅识别。
    public TemplateMatchResult? Match(ScreenImage screen, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var match = MatchAssault(screen, ct);
        if (match is not null || _fallback is null) return match;
        var fallback = _fallback.Value;
        // 简中与通用资源可能是同一张透明图，漏识时无需做两轮完全相同的搜索。
        return _template.Bgra.AsSpan().SequenceEqual(fallback._template.Bgra)
            ? null : fallback.MatchAssault(screen, ct);
    }

    internal bool IsAssaultSelected(ScreenImage screen, CancellationToken ct)
        => Match(screen, ct) is { } card && HasSelectionArrow(screen, card);

    private TemplateMatchResult? MatchAssault(ScreenImage screen, CancellationToken ct)
    {
        if (screen.Width < 400 || screen.Height < 980) return null;
        using var source = Mat.FromPixelData(screen.Height, screen.Width, MatType.CV_8UC4, screen.Bgra);
        using var left = new Mat(source, new Rect(0, 0, 400, 980));
        using var gray = left.CvtColor(ColorConversionCodes.BGRA2GRAY);
        using var original = Mat.FromPixelData(_template.Height, _template.Width, MatType.CV_8UC4, _template.Bgra);
        using var transform = new Mat(2, 3, MatType.CV_64FC1, Scalar.All(0));
        transform.Set(0, 0, 1d);
        transform.Set(1, 1, 1d);
        using var aligned = new Mat();
        TemplateMatchResult? best = null;
        // 列表上、下端的卡片倾斜方向相反。围绕左栏中心校正纵向偏移，不旋转整屏。
        foreach (var slope in new[] { 0, .035, -.035, .0175, -.0175 })
        {
            ct.ThrowIfCancellationRequested();
            transform.Set(1, 0, slope);
            transform.Set(1, 2, -slope * gray.Width / 2);
            Cv2.WarpAffine(gray, aligned, transform, gray.Size(),
                InterpolationFlags.Linear | InterpolationFlags.WarpInverseMap);
            for (int sx = 35; sx <= 39; sx++)
            for (int sy = 33; sy <= 37; sy++)
            {
                ct.ThrowIfCancellationRequested();
                var size = new Size((int)Math.Round(original.Width * sx / 100d),
                    (int)Math.Round(original.Height * sy / 100d));
                if (size.Width < 32 || size.Height < 16 || size.Width > gray.Width || size.Height > gray.Height)
                    continue;
                using var scaled = original.Resize(size, interpolation: InterpolationFlags.Area);
                using var template = scaled.CvtColor(ColorConversionCodes.BGRA2GRAY);
                // 先定位原素材内不透明的英文行，再在同一落点复核整个 Logo。特殊卡得分更高也不会挤掉普通卡。
                var label = new Rect((int)Math.Round(size.Width * .14), (int)Math.Round(size.Height * .73),
                    (int)Math.Round(size.Width * .66), (int)Math.Round(size.Height * .18));
                using var text = new Mat(template, label);
                using var search = new Mat(aligned, new Rect(label.X, label.Y,
                    aligned.Width - size.Width + label.Width, aligned.Height - size.Height + label.Height));
                using var scores = search.MatchTemplate(text, TemplateMatchModes.CCoeffNormed);
                while (true)
                {
                    Cv2.MinMaxLoc(scores, out _, out double subtitle, out _, out var pos);
                    if (!double.IsFinite(subtitle) || subtitle < .75 || subtitle > 1.001) break;
                    var top = Math.Max(0, pos.Y - size.Height / 2);
                    using var row = new Mat(scores, new Rect(0, top, scores.Width, Math.Min(size.Height, scores.Height - top)));
                    row.SetTo(Scalar.All(0));
                    using var candidate = new Mat(aligned, new Rect(pos, size));
                    using var mask = new Mat();
                    Cv2.ExtractChannel(scaled, mask, 3);
                    Cv2.Threshold(mask, mask, 254, 255, ThresholdTypes.Binary);
                    if (Cv2.CountNonZero(mask) < 32) continue;
                    using var score = candidate.MatchTemplate(template, TemplateMatchModes.CCorrNormed, mask);
                    var confidence = score.At<float>(0, 0);
                    if (!float.IsFinite(confidence) || confidence is < .90f or > 1.001f ||
                        !TemplateMatcher.MatchesFixedTexture(candidate, template, .75f, mask)) continue;

                    // 将校正图中的中心映回当前截图。两行均通过完整核验时拒绝猜测。
                    var dy = (int)Math.Round(slope * (pos.X + size.Width / 2 - gray.Width / 2));
                    var region = new Roi(pos.X, pos.Y + dy, size.Width, size.Height);
                    if (region.Y < 0 || region.Y + region.Height > gray.Height) continue;
                    if (best is not null && Math.Abs(best.CenterY - region.CenterY) > size.Height / 2) return null;
                    if (best is null || confidence > best.Confidence)
                        best = new(region, Math.Min(1, confidence));
                }
            }
        }
        return best;
    }
}
