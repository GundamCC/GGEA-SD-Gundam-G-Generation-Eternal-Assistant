using System.IO;
using GGEA.App.Config;
using OpenCvSharp;

namespace GGEA.App.Vision;

/// <summary>推图专用的灰度 SSD 加速匹配：复用每帧灰度和固定模板，原阈值及最终分数公式保持不变。</summary>
public sealed class ProgressTemplateMatcher : IDisposable
{
    /// <summary>固定模板的灰度、有效像素与原生视图由本关缓存独占，任务结束统一释放。</summary>
    private sealed record Template(Mat Gray, Mat? Mask, byte[] Pixels, byte[]? Valid,
        int Width, int Height, int Count) : IDisposable
    {
        /// <summary>释放本关拥有的原生模板，不影响共享 OCR 或其他任务。</summary>
        public void Dispose() { Gray.Dispose(); Mask?.Dispose(); }
    }

    private readonly Dictionary<(string Path, string? Mask), Template> _templates = new();
    private byte[]? _lastFrame;
    private byte[] _grayPixels = [];
    private Mat? _gray;
    private bool _disposed;

    /// <summary>原生搜索定位最小平方差；只复算一个候选的精确整数 SSD，避免浮点误差改变置信度授权。</summary>
    public TemplateMatchResult? Match(ScreenImage screen, string path, Roi roi, double threshold, CancellationToken ct)
        => Match(screen, path, roi, threshold, ct, null);

    internal TemplateMatchResult? Match(ScreenImage screen, string path, Roi roi, double threshold, CancellationToken ct,
        string? maskPath)
        => TemplateFallback.Match(path, candidate => MatchSingle(screen, candidate, roi, threshold, ct, maskPath), ct);

    /// <summary>剧情 MENU、SKIP 的透明素材只留下白字。连同字间空隙搜索形状，避免闪白或战斗亮光被判成剧情。</summary>
    internal TemplateMatchResult? MatchStoryLabel(ScreenImage screen, string path, Roi roi, double threshold,
        CancellationToken ct) => TemplateFallback.Match(path, candidate =>
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        var template = Load(candidate, null);
        if (template.Mask is null || template.Count == 0) return null;
        var width = Math.Min(screen.Width - roi.X, roi.Width) - template.Width;
        var height = Math.Min(screen.Height - roi.Y, roi.Height) - template.Height;
        if (width < 0 || height < 0) return null;

        // 只取字形与箭头的包围框，包含笔画间的暗底，排除会随剧情变化的外框和背景。
        // 在整个搜索区直接按形状选峰值，避免高亮色块抢占唯一一次出现的真实按钮。
        var box = Cv2.BoundingRect(template.Mask);
        using var glyph = new Mat(template.Mask, box);
        using var region = new Mat(GrayFrame(screen, ct),
            new Rect(roi.X + box.X, roi.Y + box.Y, width + box.Width, height + box.Height));
        using var scores = new Mat();
        Cv2.MatchTemplate(region, glyph, scores, TemplateMatchModes.CCoeffNormed);
        ct.ThrowIfCancellationRequested();
        Cv2.MinMaxLoc(scores, out _, out var score, out _, out var location);
        if (!double.IsFinite(score) || score < threshold) return null;

        // 归一化相关性不约束亮度，淡入时还需有清楚的白字和深色间隙才允许点击。
        using var hit = new Mat(region, new Rect(location.X, location.Y, box.Width, box.Height));
        var ink = Cv2.Mean(hit, glyph).Val0;
        var gaps = box.Width * box.Height - template.Count;
        if (gaps <= 0 || ink < 175 || (Cv2.Sum(hit).Val0 - ink * template.Count) / gaps > 135) return null;
        return new TemplateMatchResult(new Roi(roi.X + location.X, roi.Y + location.Y,
            template.Width, template.Height), score);
    }, ct);

    private Mat GrayFrame(ScreenImage screen, CancellationToken ct)
    {
        if (!ReferenceEquals(screen.Bgra, _lastFrame))
        {
            _gray?.Dispose();
            _grayPixels = ToGray(screen.Bgra, ct);
            _gray = Mat.FromPixelData(screen.Height, screen.Width, MatType.CV_8UC1, _grayPixels);
            _lastFrame = screen.Bgra;
        }
        return _gray!;
    }

    /// <summary>完整验证当前物理素材，复合条件不得跨候选拼接。</summary>
    private TemplateMatchResult? MatchSingle(ScreenImage screen, string path, Roi roi, double threshold, CancellationToken ct, string? maskPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        if (!double.IsFinite(threshold) || threshold < 0 || threshold > 1)
            throw new ArgumentOutOfRangeException(nameof(threshold));
        return Search(screen, Load(path, maskPath), roi, threshold, ct);
    }

    // 导航标题还包含低分辨率模拟图，沿用原候选顺序与透明遮罩，只共享当前帧的灰度图。
    internal TemplateMatchResult? MatchImages(ScreenImage screen, TemplateImages images, Roi roi,
        double threshold, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!double.IsFinite(threshold) || threshold < 0 || threshold > 1)
            throw new ArgumentOutOfRangeException(nameof(threshold));
        return images.Match(image =>
        {
            using var template = CreateTemplate(image, null);
            return Search(screen, template, roi, threshold, ct);
        }, ct);
    }

    private TemplateMatchResult? Search(ScreenImage screen, Template template, Roi roi, double threshold, CancellationToken ct)
    {
        var left = Math.Max(0, roi.X);
        var top = Math.Max(0, roi.Y);
        var right = Math.Min(screen.Width, roi.X + roi.Width);
        var bottom = Math.Min(screen.Height, roi.Y + roi.Height);
        if (right - left < template.Width || bottom - top < template.Height || template.Count == 0) return null;
        using var region = new Mat(GrayFrame(screen, ct), new Rect(left, top, right - left, bottom - top));
        using var scores = new Mat();
        if (template.Mask is { } mask)
            Cv2.MatchTemplate(region, template.Gray, scores, TemplateMatchModes.SqDiff, mask);
        else Cv2.MatchTemplate(region, template.Gray, scores, TemplateMatchModes.SqDiff);
        ct.ThrowIfCancellationRequested();
        Cv2.MinMaxLoc(scores, out var minimum, out _, out var location, out _);
        if (!double.IsFinite(minimum)) return null;
        var x = left + location.X;
        var y = top + location.Y;
        double ssd = 0;
        for (var row = 0; row < template.Height; row++)
        {
            ct.ThrowIfCancellationRequested();
            for (var column = 0; column < template.Width; column++)
            {
                var index = row * template.Width + column;
                if (template.Valid is not null && template.Valid[index] == 0) continue;
                var delta = _grayPixels[(y + row) * screen.Width + x + column] - template.Pixels[index];
                ssd += delta * delta;
            }
        }
        var confidence = Math.Clamp(1 - Math.Sqrt(ssd / (template.Count * 255.0 * 255.0)), 0, 1);
        return confidence < threshold ? null : new(new Roi(x, y, template.Width, template.Height), confidence);
    }

    /// <summary>每关只转换一次固定模板；Alpha 小于 128 的像素继续排除，不改变透明素材的授权范围。</summary>
    private Template Load(string path, string? maskPath)
    {
        if (_templates.TryGetValue((path, maskPath), out var template)) return template;
        var image = ImageCodec.DecodePng(File.ReadAllBytes(path));
        // 基地可配置独立的白色有效遮罩；未配置时沿用模板自身的透明通道。
        var external = string.IsNullOrWhiteSpace(maskPath) ? null : ImageCodec.DecodePng(
            File.ReadAllBytes(ConfigService.Resources.ResolveTemplateCompanion(path, maskPath)));
        return _templates[(path, maskPath)] = CreateTemplate(image, external);
    }

    private static Template CreateTemplate(ScreenImage image, ScreenImage? external)
    {
        if (external is not null && (external.Width != image.Width || external.Height != image.Height))
            throw new InvalidDataException("模板遮罩尺寸与素材不符。");
        var pixels = ToGray(image.Bgra, default);
        var valid = new byte[pixels.Length];
        var count = 0;
        for (var i = 0; i < valid.Length; i++)
            if (external is null ? image.Bgra[i * 4 + 3] >= 128 : external.Bgra[i * 4 + 2] > 128) { valid[i] = 1; count++; }
        var gray = Mat.FromPixelData(image.Height, image.Width, MatType.CV_8UC1, pixels);
        var mask = count == pixels.Length ? null : Mat.FromPixelData(image.Height, image.Width, MatType.CV_8UC1, valid);
        return new(gray, mask, pixels, mask is null ? null : valid, image.Width, image.Height, count);
    }

    /// <summary>沿用原匹配器的整数灰度权重与舍入，不能用另一种颜色转换悄悄改变分数。</summary>
    private static byte[] ToGray(byte[] bgra, CancellationToken ct)
    {
        var gray = new byte[bgra.Length / 4];
        for (var i = 0; i < gray.Length; i++)
        {
            if ((i & 65535) == 0) ct.ThrowIfCancellationRequested();
            var offset = i * 4;
            gray[i] = (byte)((bgra[offset + 2] * 299 + bgra[offset + 1] * 587 + bgra[offset] * 114) / 1000);
        }
        return gray;
    }

    /// <summary>任务成功、失败和取消均由 using 收尾，及时释放灰度帧与模板的原生内存。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _gray?.Dispose();
        foreach (var template in _templates.Values) template.Dispose();
        _templates.Clear();
        _grayPixels = [];
        _lastFrame = null;
    }
}
