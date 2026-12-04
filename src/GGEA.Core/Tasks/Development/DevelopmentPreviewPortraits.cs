#if DEBUG
using OpenCvSharp;

namespace GGEA.App.Tasks;

/// <summary>只看预览左上「开发单位」的头像内部。下方路线中的前置单位不能证明选对了目标。</summary>
internal sealed class DevelopmentPreviewPortraits : IDisposable
{
    private readonly Dictionary<string, (Mat Image, Mat Mask)> _icons = [];
    internal sealed record Hit(string Id, double Score, double Margin)
    {
        internal bool Accepts(string expected) => Id == expected && Score >= .83 && Margin >= .04;
    }

    internal DevelopmentPreviewPortraits(IEnumerable<string> ids)
    {
        try
        {
            foreach (var id in ids.Distinct(StringComparer.Ordinal))
            {
                using var stream = typeof(DevelopmentPreviewPortraits).Assembly.GetManifestResourceStream($"GGEA.Preview.{id}.png")
                    ?? throw new InvalidDataException($"缺少开发预览头像 {id}");
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                using var original = Cv2.ImDecode(memory.ToArray(), ImreadModes.Unchanged);
                using var scaled = original.Resize(new Size(95, 75));
                using var alpha = scaled.ExtractChannel(3);
                _icons.Add(id, (scaled.CvtColor(ColorConversionCodes.BGRA2BGR), alpha.Threshold(248, 255, ThresholdTypes.Binary)));
            }
        }
        catch { Dispose(); throw; }
    }

    internal Hit Identify(Vision.ScreenImage frame, CancellationToken ct)
    {
        using var bgra = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Bgra);
        using var area = bgra[new Rect(151, 233, 134, 116)];
        using var pixels = area.CvtColor(ColorConversionCodes.BGRA2BGR);
        string id = "";
        double best = -1, next = -1;
        using var scores = new Mat();
        foreach (var icon in _icons)
        {
            ct.ThrowIfCancellationRequested();
            Cv2.MatchTemplate(pixels, icon.Value.Image, scores, TemplateMatchModes.CCoeffNormed, icon.Value.Mask);
            using var valid = scores.InRange(Scalar.All(-1.001), Scalar.All(1.001));
            Cv2.BitwiseNot(valid, valid);
            scores.SetTo(-1, valid);
            Cv2.MinMaxLoc(scores, out _, out double score, out _, out _);
            if (score > best) { next = best; best = score; id = icon.Key; }
            else next = Math.Max(next, score);
        }
        return new(id, best, best - next);
    }

    public void Dispose()
    {
        foreach (var icon in _icons.Values) { icon.Image.Dispose(); icon.Mask.Dispose(); }
        _icons.Clear();
    }
}
#endif
