using System.IO.Compression;
using GGEA.App.Config;
using GGEA.App.Vision;
using OpenCvSharp;
using OpenCvSharp.Features2D;

namespace GGEA.App.Tasks;

/// <summary>用本分图的原生棋子定位画布。相似机型可以提出多个假设，只有独立位置也吻合或外观唯一时才采用。</summary>
internal sealed class DevelopmentLandmarks(DevelopmentDiagram diagram) : IDisposable
{
    internal sealed record Hit(DevelopmentNode Node, TemplateMatchResult Art, double Scale)
    {
        // 游戏棋子按透视随纵坐标缩放。在同一深度，相邻主数据格约为原生棋子坐标的 210 像素。
        internal double Pitch => 210 * Scale;
        internal Point2d Camera => new(Node.Column - (Art.CenterX - 960) / Pitch, Node.Row - (Art.CenterY - 540) / Pitch);
        internal Point2d Project(DevelopmentNode target) => new(Art.CenterX + (target.Column - Node.Column) * Pitch,
            Art.CenterY + (target.Row - Node.Row) * Pitch);
    }

    internal sealed record View(Hit? Anchor, Hit? Target, Hit[] Candidates)
    {
        internal IReadOnlyList<Hit> Support { get; init; } = [];

        // 相似机体可能只差头部天线。用不同位置共同确认视野，再以同一排的格距和大小缩小检索范围。
        // 单点、同一位置的多种机型假设和目标自己都不能为这种局部检索作证。
        internal Hit? SameRowReference(DevelopmentNode target)
        {
            if (Anchor is null || Support.Count(h => h.Node != target) < 2) return null;
            return Support.Where(h => h.Node.Row == target.Row && h.Node != target)
                .MinBy(h => Math.Abs(h.Node.Column - target.Column));
        }

        internal bool Allows(DevelopmentNode target, TemplateMatchResult proposal)
        {
            if (Target is { } direct && SamePlace(direct.Art, proposal)) return true;
            if (Anchor is { } a)
            {
                var expected = a.Project(target);
                if (Math.Abs(expected.X - proposal.CenterX) > .85 * a.Pitch ||
                    Math.Abs(expected.Y - proposal.CenterY) > .85 * a.Pitch) return false;
            }
            // 单一外观在同一位置符合多台机体，且没有其他实际节点为目标作证。
            return Anchor is not null ||
                !Candidates.Any(h => h.Node != target && SamePlace(h.Art, proposal));
        }
    }

    // 详情只证明当前位置不是目标。相似机的真实 ID 未知时，只按各个可能位置共同支持的方向移动。
    internal sealed class DetailInspection
    {
        private readonly List<(TemplateMatchResult At, byte[] Frame)> _rejected = [];
        private readonly List<TemplateMatchResult> _excluded = [];
        internal DevelopmentRoutePlan.Drag? Correction { get; private set; }

        internal bool Reject(TemplateMatchResult at, byte[] frame)
        {
            if (_rejected.Any(s => SamePlace(s.At, at) && SameCanvas(s.Frame, frame))) return false;
            _rejected.Add((at, frame));
            return true;
        }

        private static bool SameCanvas(byte[] before, byte[] after)
        {
            RoadmapMotion.Measure(before, after, 340, 0, out var stationary);
            return stationary;
        }

        internal bool Excludes(TemplateMatchResult hit) => _excluded.Any(at => SamePlace(at, hit));

        internal View OnReturn(View view, DevelopmentNode target, byte[] frame)
        {
            _excluded.Clear();
            Correction = null;
            foreach (var s in _rejected)
                if ((view.Candidates.Length == 0 || view.Candidates.Any(h => SamePlace(h.Art, s.At))) &&
                    SameCanvas(s.Frame, frame)) _excluded.Add(s.At);
            if (_excluded.Count == 0) return view;
            var remaining = view.Candidates.Where(h => h.Node != target || !Excludes(h.Art)).ToList();
            var possible = remaining.Where(h => Excludes(h.Art)).Select(h => h.Project(target)).ToArray();
            if (possible.Length > 0)
            {
                static int Common(IEnumerable<double> offsets)
                {
                    var low = offsets.Min();
                    var high = offsets.Max();
                    return (int)Math.Round(low > 65 ? low : high < -65 ? high : 0);
                }
                int dx = Common(possible.Select(p => DevelopmentRoutePlan.OffsetX(p.X)));
                int dy = Common(possible.Select(p => DevelopmentRoutePlan.OffsetY(p.Y)));
                if (dx != 0 || dy != 0) Correction = Math.Abs(dx) >= Math.Abs(dy)
                    ? new(Math.Clamp(dx, -700, 700), 0) : new(0, Math.Clamp(dy, -540, 540));
            }
            return Resolve(remaining, target);
        }

        internal static Hit? Candidate(View view, DevelopmentNode target) =>
            view.Anchor is null ? view.Candidates.Where(h => h.Node == target && h.Art.Confidence >= .80 &&
                RoadmapViewport.CanSelect(h.Art.CenterX, h.Art.CenterY)).MaxBy(h => h.Art.Confidence) : null;
    }

    private sealed class Reference(Mat bgr, Mat mask, KeyPoint[] points, Mat descriptors) : IDisposable
    {
        internal Mat Color => bgr;
        internal Mat Mask => mask;
        internal KeyPoint[] Points => points;
        internal Mat Descriptors => descriptors;
        public void Dispose() { bgr.Dispose(); mask.Dispose(); descriptors.Dispose(); }
    }

    private readonly Dictionary<string, Reference> _references = [];
    private readonly SIFT _sift = SIFT.Create(1600, 3, .022);
    private ZipArchive? _archive;
    private const double SceneScale = 2d / 3;

    private Reference Read(string key)
    {
        if (_references.TryGetValue(key, out var reference)) return reference;
        _archive ??= ZipFile.OpenRead(ConfigService.ResolvePath("resources/data/development_landmarks.zip"));
        using var entry = (_archive.GetEntry(key + ".webp") ?? throw new InvalidDataException(key)).Open();
        using var bytes = new MemoryStream();
        entry.CopyTo(bytes);
        using var image = Cv2.ImDecode(bytes.ToArray(), ImreadModes.Unchanged);
        using var alpha = image.ExtractChannel(3);
        using var gray = image.CvtColor(ColorConversionCodes.BGRA2GRAY);
        using var solid = alpha.Threshold(220, 255, ThresholdTypes.Binary);
        var descriptors = new Mat();
        _sift.DetectAndCompute(gray, solid, out var points, descriptors);
        return _references[key] = new(image.CvtColor(ColorConversionCodes.BGRA2BGR),
            alpha.Threshold(245, 255, ThresholdTypes.Binary), points, descriptors);
    }

    internal View Observe(ScreenImage image, DevelopmentNode target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var raw = Mat.FromPixelData(image.Height, image.Width, MatType.CV_8UC4, image.Bgra);
        using var color = raw.CvtColor(ColorConversionCodes.BGRA2BGR);
        using var allowed = new Mat(raw.Size(), MatType.CV_8UC1, Scalar.Black);
        foreach (var roi in RoadmapViewport.UnobstructedAreas)
            Cv2.Rectangle(allowed, new Rect(roi.X, roi.Y, roi.Width, roi.Height), Scalar.White, -1);
        using var gray = raw.CvtColor(ColorConversionCodes.BGRA2GRAY);
        using var scene = gray.Resize(default, SceneScale, SceneScale, InterpolationFlags.Area);
        using var usable = allowed.Resize(scene.Size(), interpolation: InterpolationFlags.Nearest);
        using var descriptors = new Mat();
        _sift.DetectAndCompute(scene, usable, out var points, descriptors);
        if (points.Length < 5) return new(null, null, []);
        using var matcher = new BFMatcher(NormTypes.L2);
        var hits = new List<Hit>();
        foreach (var group in diagram.Nodes!.GroupBy(n => n.Sprite))
        {
            ct.ThrowIfCancellationRequested();
            var reference = Read(group.Key);
            if (reference.Descriptors.Empty()) continue;
            var pairs = matcher.KnnMatch(reference.Descriptors, descriptors, 2)
                .Where(p => p.Length == 2 && p[0].Distance < .77 * p[1].Distance).Select(p => p[0])
                .OrderBy(p => p.Distance).DistinctBy(p => p.TrainIdx).ToArray();
            if (pairs.Length < 5) continue;
            var src = pairs.Select(p => reference.Points[p.QueryIdx].Pt).ToArray();
            var dst = pairs.Select(p => points[p.TrainIdx].Pt * (1 / SceneScale)).ToArray();
            using var from = InputArray.Create(src);
            using var to = InputArray.Create(dst);
            using var inliers = new Mat();
            using var matrix = Cv2.EstimateAffinePartial2D(from, to, inliers, RobustEstimationAlgorithms.RANSAC, 4);
            if (matrix is null || matrix.Empty() || Cv2.CountNonZero(inliers) < 5) continue;
            double scale = matrix.At<double>(0, 0), skew = matrix.At<double>(0, 1);
            if (scale is < .18 or > 2.1 || Math.Abs(skew) > .10 * scale) continue;
            int w = reference.Color.Width, h = reference.Color.Height;
            int cx = (int)Math.Round(matrix.At<double>(0, 2) + (scale * w + skew * h) / 2);
            int cy = (int)Math.Round(matrix.At<double>(1, 2) + (scale * h - skew * w) / 2);
            using var aligned = color.WarpAffine(matrix, reference.Color.Size(), InterpolationFlags.Linear | InterpolationFlags.WarpInverseMap);
            using var visible = allowed.WarpAffine(matrix, reference.Color.Size(), InterpolationFlags.Nearest | InterpolationFlags.WarpInverseMap);
            Cv2.BitwiseAnd(visible, reference.Mask, visible);
            if (Cv2.CountNonZero(visible) < Math.Max(80, Cv2.CountNonZero(reference.Mask) * .28)) continue;
            using var scores = aligned.MatchTemplate(reference.Color, TemplateMatchModes.CCoeffNormed, visible);
            double score = scores.At<float>(0);
            if (!double.IsFinite(score) || score is < .60 or > 1.001) continue;
            if (!RoadmapUnitTemplate.AcceptsLandmark(group.Key, aligned, new Rect(0, 0, w, h))) continue;
            int width = (int)Math.Round(w * scale), height = (int)Math.Round(h * scale);
            var art = new TemplateMatchResult(new(cx - width / 2, cy - height / 2, width, height), score);
            foreach (var node in group) hits.Add(new(node, art, scale));
        }
        return Resolve(hits, target);
    }

    private static bool SamePlace(TemplateMatchResult a, TemplateMatchResult b) =>
        Math.Abs(a.CenterX - b.CenterX) < Math.Max(30, (a.Width + b.Width) / 5) &&
        Math.Abs(a.CenterY - b.CenterY) < Math.Max(30, (a.Height + b.Height) / 5);

    internal static View Resolve(List<Hit> hits, DevelopmentNode target)
    {
        // 比较每个可见位置为相机给出的坐标。成对的位置证据能区别同色同姿势的派生机。
        var fits = hits.Select(anchor =>
        {
            List<Hit> support = [];
            foreach (var h in hits.Where(h => Math.Abs(h.Camera.X - anchor.Camera.X) < .65 &&
                         Math.Abs(h.Camera.Y - anchor.Camera.Y) < .65).OrderByDescending(h => h.Art.Confidence))
                if (!support.Any(s => SamePlace(s.Art, h.Art))) support.Add(h);
            return (anchor, support, score: support.Sum(h => h.Art.Confidence));
        }).OrderByDescending(f => f.support.Count).ThenByDescending(f => f.score)
            .ThenByDescending(f => f.anchor.Art.Confidence).ToArray();
        if (fits.Length == 0) return new(null, null, []);
        var best = fits[0];
        var competing = fits.Where(f => Math.Abs(f.anchor.Camera.X - best.anchor.Camera.X) >= .65 ||
            Math.Abs(f.anchor.Camera.Y - best.anchor.Camera.Y) >= .65).FirstOrDefault();
        bool unique = best.support.Count > 1 || best.anchor.Art.Confidence >= .68;
        if (!unique || competing.support is not null && best.score - competing.score < .047)
            return new(null, null, [.. hits]);
        var direct = best.support.FirstOrDefault(h => h.Node == target && h.Art.Confidence >= .68 &&
            RoadmapViewport.CanSelect(h.Art.CenterX, h.Art.CenterY));
        return new(best.anchor, direct, [.. hits]) { Support = best.support };
    }

    public void Dispose()
    {
        foreach (var r in _references.Values) r.Dispose();
        _archive?.Dispose();
        _sift.Dispose();
    }
}
