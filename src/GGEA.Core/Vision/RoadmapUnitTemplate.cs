using OpenCvSharp;

namespace GGEA.App.Vision;

/// <summary>路线图模板的会话缓存；固定档位立绘直接从原图生成，缓存托管 PNG，避免跨线程共享或泄漏 Mat。</summary>
public sealed class RoadmapUnitTemplate
{
    internal RoadmapVariantColors? VariantColors { get; private init; }
    private (byte[] Image, byte[] Mask)? MesserHead { get; init; }
    private static readonly Rect MesserHeadArea = new(75, 0, 50, 50);
    private const string DaughtressSprite = "ogk_g2300u01200";
    private bool IsDaughtress { get; init; }

    // 两个改型与普通多托列斯共用头盾。复核黄眼、橙色胸甲，并排除红色管线。
    internal bool AcceptsAppearance(Mat canvas, Rect bounds)
    {
        if (VariantColors?.Accepts(canvas, bounds) == false) return false;
        if (MesserHead is { } head)
        {
            // F 型裸装和 F01 的盾、躯干相似。单独核对 F01 头部突出的装甲，仅比较立绘不透明部分。
            using var node = canvas[bounds];
            using var native = node.Resize(new Size(233, 167));
            using var area = native[MesserHeadArea];
            using var target = Cv2.ImDecode(head.Image, ImreadModes.Color);
            using var headMask = Cv2.ImDecode(head.Mask, ImreadModes.Grayscale);
            using var headScore = area.MatchTemplate(target, TemplateMatchModes.CCoeffNormed, headMask);
            return headScore.At<float>(0, 0) is >= .60f and <= 1.001f;
        }
        if (!IsDaughtress) return true;
        using var crop = canvas[bounds];
        using var pixels = crop.Resize(new Size(195, 162));
        if (!HasDaughtressColors(pixels)) return false;
        // 部分机身也可能在小图档位命中相近颜色。核对不透明部分的明暗结构，排除局部放大误配。
        using var original = Cv2.ImDecode(OriginalPng, ImreadModes.Unchanged);
        using var colorTemplate = original.CvtColor(ColorConversionCodes.BGRA2BGR);
        using var alpha = original.ExtractChannel(3);
        using var mask = alpha.Threshold(254, 255, ThresholdTypes.Binary);
        using var score = pixels.MatchTemplate(colorTemplate, TemplateMatchModes.CCoeffNormed, mask);
        return score.At<float>(0, 0) >= 0.50;
    }

    // 特征点可能只对齐到改型共用的头盾。分图参照和数框定位也必须核对当前画面中的型号配色。
    internal static bool AcceptsLandmark(string sprite, Mat canvas, Rect bounds)
    {
        if (sprite != DaughtressSprite) return true;
        if (bounds.X < 0 || bounds.Y < 0 || bounds.Right > canvas.Width || bounds.Bottom > canvas.Height) return false;
        using var crop = canvas[bounds];
        using var pixels = crop.Resize(new Size(195, 162));
        return HasDaughtressColors(pixels);
    }

    private static bool HasDaughtressColors(Mat pixels)
    {
        int eyes = 0, chest = 0, chestRows = 0, pipe = 0;
        for (var y = 35; y < 116; y += 2)
        {
            int orange = 0;
            for (var x = 50; x < 130; x += 2)
            {
                var color = pixels.At<Vec3b>(y, x);
                int b = color.Item0, g = color.Item1, r = color.Item2;
                if (x >= 75 && y < 84 && Math.Min(r, g) > b + 55 && Math.Abs(r - g) < 52) eyes++;
                if (x is >= 81 and < 128 && y >= 78 && r > g + 32 && g > b + 15) orange++;
                if (x < 83 && y >= 88 && r > g + 43 && r > b + 35) pipe++;
            }
            chest += orange;
            // 飞行型的橙色细条放大后也可能达到 16 个采样点，但只占 1～3 排，普通型胸甲覆盖更多排。
            if (orange >= 3) chestRows++;
        }
        return eyes >= 25 && chest >= 16 && chestRows >= 4 && pipe <= 8;
    }

    internal static RoadmapUnitTemplate ForAsset(byte[] png, string path)
    {
        if (string.Equals(path, Config.ConfigService.ResolvePath(
                "resources/templates/develop/dev_unit/ogk_g1500u00600.png"), StringComparison.OrdinalIgnoreCase))
        {
            using var original = Cv2.ImDecode(png, ImreadModes.Unchanged);
            using var head = original[MesserHeadArea];
            using var color = head.CvtColor(ColorConversionCodes.BGRA2BGR);
            using var alpha = head.ExtractChannel(3);
            using var mask = alpha.Threshold(250, 255, ThresholdTypes.Binary);
            return new(png) { MesserHead = (color.ToBytes(".png"), mask.ToBytes(".png")) };
        }
        // F91 普通分图的钢坦克 R44 在 MuMu 1080P 远景中仅约 113px 宽。
        if (path.Replace('\\', '/').EndsWith("/resources/common/templates/develop/dev_unit/ogk_g1620u01900.png", StringComparison.OrdinalIgnoreCase))
            return new(png, 113.0 / 183);
        if (path.Replace('\\', '/').EndsWith($"/resources/common/templates/develop/dev_unit/{DaughtressSprite}.png", StringComparison.OrdinalIgnoreCase))
            return new(png) { IsDaughtress = true };
        // 普通 0 高达另有可直接比对的易混型号。
        if (!string.Equals(path, Config.ConfigService.ResolvePath(
                "resources/templates/develop/dev_unit/ogk_g3700u01300.png"), StringComparison.OrdinalIgnoreCase))
            return new(png);
        var rival = Config.ConfigService.ResolvePath("resources/templates/develop/dev_unit/ogk_g3700u09600.png");
        return new(png) { VariantColors = new(png, System.IO.File.ReadAllBytes(rival)) };
    }

    internal byte[] OriginalPng { get; }
    internal IReadOnlyDictionary<int, (byte[] Image, byte[] Mask)> Preferred { get; }

    /// <summary>原生素材的大、小显示比例；小图是大图的 64%，不经过大图二次缩放。</summary>
    public const double LargeScale = 1.3;
    public const double SmallScale = 0.832;

    /// <summary>MuMu 首次进入路线图的小单位，204px 原生素材对应 149px 显示宽度。</summary>
    public const double InitialSmallScale = 149.0 / 204;

    /// <summary>缓存固定档位默认比例的 RGB 和内部透明遮罩，供固定比例路径直接使用。</summary>
    public RoadmapUnitTemplate(byte[] png) : this(png, null) { }

    private RoadmapUnitTemplate(byte[] png, double? extraScale)
    {
        OriginalPng = (byte[])png.Clone();
        var preferred = new Dictionary<int, (byte[] Image, byte[] Mask)>();
        Preferred = preferred;
        using var original = Cv2.ImDecode(OriginalPng, ImreadModes.Unchanged);
        if (original.Empty()) throw new InvalidOperationException("机体模板不是有效图片");
        if (original.Channels() != 4) return;
        using var color = new Mat();
        using var alpha = new Mat();
        Cv2.CvtColor(original, color, ColorConversionCodes.BGRA2BGR);
        Cv2.ExtractChannel(original, alpha, 3);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        // MuMu 首次进入的小单位实测对应 149px；保留旧小图档位以兼容已有画面。
        var scales = new[] { InitialSmallScale, SmallScale, LargeScale };
        foreach (var scale in extraScale.HasValue ? scales.Append(extraScale.Value) : scales)
        {
            var width = Math.Max(1, (int)Math.Round(original.Width * scale));
            var height = Math.Max(1, (int)Math.Round(original.Height * (double)width / original.Width));
            using var image = new Mat();
            using var mask = new Mat();
            Cv2.Resize(color, image, new Size(width, height), 0, 0, InterpolationFlags.Linear);
            Cv2.Resize(alpha, mask, image.Size(), 0, 0, InterpolationFlags.Linear);
            Cv2.Threshold(mask, mask, 254, 255, ThresholdTypes.Binary);
            Cv2.Erode(mask, mask, kernel);
            preferred[width] = (image.ToBytes(".png"), mask.ToBytes(".png"));
        }
    }
}
