using System.IO;
using System.Runtime.InteropServices;
using OpenCvSharp;
using GGEA.App.Config;

namespace GGEA.App.Vision;

/// <summary>会话内一个逻辑素材的有序像素候选；主素材立即校验，通用素材在首次补试时解码。</summary>
internal sealed class TemplateImages
{
    private readonly Lazy<ScreenImage>[] _images;

    /// <summary>固定当前语言视图，缓存两份物理文件，不把后续解析重新指回语言素材。</summary>
    public TemplateImages(string path, bool includeLowResolution = false)
    {
        _images = ConfigService.Resources.TemplateCandidates(path)
            .Select(file => new Lazy<ScreenImage>(() => ImageCodec.DecodePng(File.ReadAllBytes(file)))).ToArray();
        if (includeLowResolution)
        {
            var originals = _images;
            _images = [.. originals, .. originals.Select(image => new Lazy<ScreenImage>(() => From720p(image.Value)))];
        }
        _ = Primary;
    }

    // 模拟低分辨率采样后归一化到 1080p 的笔画边缘，保留原模板尺寸、ROI 和业务阈值。
    private static ScreenImage From720p(ScreenImage original)
    {
        using var source = Mat.FromPixelData(original.Height, original.Width, MatType.CV_8UC4, original.Bgra);
        using var small = new Mat();
        using var restored = new Mat();
        Cv2.Resize(source, small, new Size(), 2.0 / 3, 2.0 / 3, InterpolationFlags.Area);
        Cv2.Resize(small, restored, source.Size(), interpolation: InterpolationFlags.Linear);
        var pixels = new byte[original.Bgra.Length];
        Marshal.Copy(restored.Data, pixels, 0, pixels.Length);
        // 透明遮罩周围混入背景的插值像素不参与匹配。
        for (var i = 3; i < pixels.Length; i += 4)
            if (pixels[i] != 255 || original.Bgra[i] != 255) pixels[i] = 0;
        return new ScreenImage { Width = original.Width, Height = original.Height, Bgra = pixels };
    }

    public ScreenImage Primary => _images[0].Value;
    public IEnumerable<ScreenImage> Candidates => _images.Select(image => image.Value);

    // 适用于四周有深色底的整块标题。去除背景亮度的影响，只比较文字和装饰的明暗结构。
    internal bool MatchesTitle(ScreenImage frame, Roi area, double threshold, CancellationToken ct)
    {
        using var source = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Bgra);
        using var crop = source[new Rect(area.X, area.Y, area.Width, area.Height)];
        using var gray = crop.CvtColor(ColorConversionCodes.BGRA2GRAY);
        foreach (var header in Candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (header.Width > area.Width || header.Height > area.Height) continue;
            using var bgra = Mat.FromPixelData(header.Height, header.Width, MatType.CV_8UC4, header.Bgra);
            using var text = bgra.CvtColor(ColorConversionCodes.BGRA2GRAY);
            using var scores = gray.MatchTemplate(text, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out double peak);
            if (double.IsFinite(peak) && peak >= threshold) return true;
        }
        return false;
    }

    /// <summary>复合校验须由同一候选完整通过；只在返回空时尝试下一份像素。</summary>
    public TemplateMatchResult? Match(Func<ScreenImage, TemplateMatchResult?> match, CancellationToken ct = default)
    {
        foreach (var image in Candidates)
        {
            ct.ThrowIfCancellationRequested();
            var result = match(image);
            ct.ThrowIfCancellationRequested();
            if (result is not null) return result;
        }
        return null;
    }

    /// <summary>在同一截图、阈值及 ROI 中逐个尝试；实际命中尺寸随结果返回。</summary>
    public TemplateMatchResult? Match(TemplateMatcher matcher, ScreenImage screen, double threshold,
        Roi? roi = null, CancellationToken ct = default)
    {
        foreach (var image in Candidates)
        {
            ct.ThrowIfCancellationRequested();
            var result = matcher.Match(screen.Bgra, screen.Width, screen.Height, image.Bgra,
                image.Width, image.Height, threshold, roi, ct: ct);
            if (result is not null) return result;
        }
        return null;
    }
}
