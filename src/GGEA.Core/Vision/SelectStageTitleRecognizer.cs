using System.IO;
using GGEA.App.Config;
using OpenCvSharp;

namespace GGEA.App.Vision;

/// <summary>透明标题按有效笔画匹配；不透明旧素材继续使用白色字形与空隙确认。</summary>
public sealed class SelectStageTitleRecognizer
{
    private readonly ScreenImage _template;
    private readonly Lazy<SelectStageTitleRecognizer>? _fallback;
    private readonly byte[] _reference;
    private readonly byte[] _glyphMask;
    private readonly AlphaMaskedTemplateMatcher? _transparentMatcher;

    /// <summary>每关读取一次原有标题素材，不引入作品专属模板。</summary>
    public SelectStageTitleRecognizer(string path) : this(ConfigService.Resources.TemplateCandidates(path).ToArray()) { }

    /// <summary>次选延迟加载；语言命中不读取通用文件，损坏素材仍按原错误语义停止。</summary>
    internal SelectStageTitleRecognizer(string[] candidates, bool glyphsOnly = false) : this(candidates[0], glyphsOnly)
    {
        if (candidates.Length > 1) _fallback = new(() => new SelectStageTitleRecognizer(candidates[1], glyphsOnly));
    }

    /// <summary>物理路径构造不再次解析语言，防止通用回退重新指回语言素材。</summary>
    private SelectStageTitleRecognizer(string path, bool glyphsOnly)
    {
        _template = ImageCodec.DecodePng(File.ReadAllBytes(path));
        _reference = WhiteGlyphs(_template, new(0, 0, _template.Width, _template.Height));
        _glyphMask = CreateGlyphMask(_reference, _template.Width, _template.Height);
        // 字形模板可把遮挡和活动海报指定为透明；模板未采样的像素不能算作文字周围的负空间。
        if (glyphsOnly)
            for (int i = 0; i < _glyphMask.Length; i++)
                if (_template.Bgra[i * 4 + 3] < 128) _glyphMask[i] = 0;
        // Alpha 是有效像素范围，透明处不再作为黑色背景参与评分。
        if (!glyphsOnly && Enumerable.Range(0, _template.Width * _template.Height).Any(i => _template.Bgra[i * 4 + 3] < 255))
            _transparentMatcher = new AlphaMaskedTemplateMatcher(_template);
        // 常量模板的归一化相关没有意义，不能让损坏素材使任意画面被认作返回页。
        if (!_reference.Contains((byte)255) || !_reference.Contains((byte)0))
            throw new InvalidOperationException("选关标题素材缺少有效字形或字间空隙。");
    }

    /// <summary>仅在页首搜索完整标题；透明与不透明素材分别使用适合的匹配路径。</summary>
    public bool Recognize(ScreenImage screen, CancellationToken ct)
        => Recognize(screen, 1000, 120, ct);

    internal bool Recognize(ScreenImage screen, int width, int height, CancellationToken ct) =>
        Find(screen, new(0, 0, Math.Min(width, screen.Width), Math.Min(height, screen.Height)), ct) is not null;

    internal TemplateMatchResult? Find(ScreenImage screen, Roi area, CancellationToken ct, int? smoothGlyphBrightness = null) =>
        FindSingle(screen, area, ct, smoothGlyphBrightness) ?? _fallback?.Value.FindSingle(screen, area, ct, smoothGlyphBrightness);

    private TemplateMatchResult? FindSingle(ScreenImage screen, Roi area, CancellationToken ct, int? smoothGlyphBrightness)
    {
        ct.ThrowIfCancellationRequested();
        var width = area.Width;
        var height = area.Height;
        if (width < _template.Width || height < _template.Height) return null;
        if (_transparentMatcher is not null)
        {
            var match = _transparentMatcher.Match(screen, area, .90, ct);
            if (match is not null || smoothGlyphBrightness is null) return match;
        }
        TemplateMatchResult Hit(int x, int y, double score) => new(new(area.X + x, area.Y + y, _template.Width, _template.Height), score);
        var pixels = WhiteGlyphs(screen, area);
        using var frame = Mat.FromPixelData(height, width, MatType.CV_8UC1, pixels);
        using var template = Mat.FromPixelData(_template.Height, _template.Width, MatType.CV_8UC1, _reference);
        using var scores = new Mat();
        Cv2.MatchTemplate(frame, template, scores, TemplateMatchModes.CCoeffNormed);
        ct.ThrowIfCancellationRequested();
        Cv2.MinMaxLoc(scores, out _, out double maximum, out _, out var best);
        if (double.IsFinite(maximum) && maximum >= .90) return Hit(best.X, best.Y, maximum);
        if (smoothGlyphBrightness is int brightness)
        {
            // 两边同样平滑一像素，抵消放大造成的笔画偏移。保留完整字形和所有负空间，
            // 历史列表使用更亮的笔画排除浅色海报。不要原地修改后续局部校验使用的原图。
            var bright = brightness == 180 ? pixels : WhiteGlyphs(screen, area, brightness);
            using var original = Mat.FromPixelData(height, width, MatType.CV_8UC1, bright);
            using var strokes = new Mat();
            using var reference = new Mat();
            Cv2.GaussianBlur(original, strokes, new Size(3, 3), 0);
            Cv2.GaussianBlur(template, reference, new Size(3, 3), 0);
            Cv2.MatchTemplate(strokes, reference, scores, TemplateMatchModes.CCoeffNormed);
            ct.ThrowIfCancellationRequested();
            Cv2.MinMaxLoc(scores, out _, out maximum, out _, out best);
            if (double.IsFinite(maximum) && maximum >= .90) return Hit(best.X, best.Y, maximum);
        }
        // 透明标题补查必须包含完整字形和字间空隙，不再裁掉周围负空间。
        if (_transparentMatcher is not null) return null;
        // ZZ 海报的亮光进入标题背景时，整块负空间会拉低评分。只排除远离笔画的背景，
        // 保留完整字形与三像素邻域的暗描边/空隙；仍用原阈值，不能仅凭一片白色判为标题。
        using var mask = Mat.FromPixelData(_template.Height, _template.Width, MatType.CV_8UC1, _glyphMask);
        Cv2.MatchTemplate(frame, template, scores, TemplateMatchModes.CCoeffNormed, mask);
        var rows = scores.Rows;
        var columns = scores.Cols;
        for (var y = 0; y < rows; y++)
        {
            ct.ThrowIfCancellationRequested();
            for (var x = 0; x < columns; x++)
            {
                var value = scores.At<float>(y, x);
                if (float.IsFinite(value) && value >= .90) return Hit(x, y, value);
            }
        }
        return null;
    }

    /// <summary>从既有文字生成局部校验遮罩，保留邻近负空间，避免把整块海报背景作为标题特征。</summary>
    private static byte[] CreateGlyphMask(byte[] glyphs, int width, int height)
    {
        var mask = new byte[glyphs.Length];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            if (glyphs[y * width + x] == 0) continue;
            for (var my = Math.Max(0, y - 3); my <= Math.Min(height - 1, y + 3); my++)
            for (var mx = Math.Max(0, x - 3); mx <= Math.Min(width - 1, x + 3); mx++)
                mask[my * width + mx] = 255;
        }
        return mask;
    }

    /// <summary>剔除彩色海报与暗色描边；保留白色笔画和所有负空间，避免只匹配亮点。</summary>
    private static byte[] WhiteGlyphs(ScreenImage image, Roi area, int minBrightness = 180)
    {
        var width = area.Width;
        var height = area.Height;
        var result = new byte[width * height];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var i = ((area.Y + y) * image.Width + area.X + x) * 4;
                var min = Math.Min(image.Bgra[i], Math.Min(image.Bgra[i + 1], image.Bgra[i + 2]));
                var max = Math.Max(image.Bgra[i], Math.Max(image.Bgra[i + 1], image.Bgra[i + 2]));
                if (image.Bgra[i + 3] >= 128 && min >= minBrightness && max - min <= 45) result[y * width + x] = 255;
            }
        return result;
    }
}
