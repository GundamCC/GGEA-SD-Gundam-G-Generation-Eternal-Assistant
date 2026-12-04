using System.IO.Compression;
using GGEA.App.Config;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.App.Tasks;

/// <summary>只核对当前委托目标的大立绘。未加载的左栏不提供否定证据。</summary>
internal sealed class DevelopmentDetailArt : IDisposable
{
    internal const double MinimumScore = .86;
    internal static IReadOnlyList<string> Targets { get; } = Array.AsReadOnly<string>([
        "1330001700", "1370001300", "1330001800", "1300002200",
        "1300003600", "1230001200", "1210001300", "1150000500"]);
    private readonly Mat _color;
    private readonly Mat _mask;

    internal static DevelopmentDetailArt? For(string unitId) =>
        Targets.Contains(unitId, StringComparer.Ordinal) ? new(unitId) : null;

    private DevelopmentDetailArt(string unitId)
    {
        using var archive = ZipFile.OpenRead(ConfigService.ResolvePath("resources/data/development_detail_art.zip"));
        using var stream = (archive.GetEntry(unitId + ".webp") ?? throw new InvalidDataException(unitId)).Open();
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        using var image = Cv2.ImDecode(bytes.ToArray(), ImreadModes.Unchanged);
        using var alpha = image.ExtractChannel(3);
        _mask = alpha.Threshold(246, 255, ThresholdTypes.Binary);
        _color = image.CvtColor(ColorConversionCodes.BGRA2BGR);
    }

    internal double? Score(ScreenImage frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var raw = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Bgra);
        using var region = raw[new Rect(80, 84, 712, 512)];
        using var small = region.Resize(new Size(178, 128), interpolation: InterpolationFlags.Area);
        using var gray = small.CvtColor(ColorConversionCodes.BGRA2GRAY);
        using var edges = gray.Canny(35, 80);
        // 标题和底部控件不在本区域。光带或一条边线不足以说明立绘已经绘制。
        using var tiles = edges.Resize(new Size(4, 4), interpolation: InterpolationFlags.Area);
        using var textured = tiles.Threshold(9, 255, ThresholdTypes.Binary);
        if (Cv2.CountNonZero(textured) < 3) return null;
        using var color = small.CvtColor(ColorConversionCodes.BGRA2BGR);
        using var scores = color.MatchTemplate(_color, TemplateMatchModes.CCoeffNormed, _mask);
        using var valid = scores.InRange(Scalar.All(-1.001), Scalar.All(1.001));
        Cv2.BitwiseNot(valid, valid);
        scores.SetTo(-1, valid);
        Cv2.MinMaxLoc(scores, out _, out double best, out _, out _);
        return best;
    }

    internal enum Decision { Waiting, Target, Different }

    // 分数只属于一次选点后的当前详情。正例当帧可用；淡入或空白时不能据此排除目标。
    internal Decision Observe(ScreenImage frame, ref double? lastScore, CancellationToken ct)
    {
        var prior = lastScore;
        lastScore = Score(frame, ct);
        if (lastScore >= MinimumScore) return Decision.Target;
        return lastScore < MinimumScore && prior < MinimumScore ? Decision.Different : Decision.Waiting;
    }

    public void Dispose() { _color.Dispose(); _mask.Dispose(); }
}
