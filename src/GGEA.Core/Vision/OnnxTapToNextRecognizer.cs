using GGEA.App.Logging;
using GGEA.App.Localization;
using OpenCvSharp;

namespace GGEA.App.Vision;

/// <summary>全局继续提示识别：先读完整提示或单词，再在机体名称栏查找属性图标。调用方决定是否点击。</summary>
public sealed class OnnxTapToNextRecognizer(OnnxTextRecognizer ocr, IGgeaLog log)
{
    private static readonly (string Word, Roi Bounds)[] RewardWords =
    [
        ("TAP", new(838, 1005, 76, 45)),
        ("TO", new(921, 1005, 51, 45)),
        ("NEXT", new(975, 1005, 108, 45))
    ];

    public const double AverageThreshold = .90;
    public const double LetterThreshold = .85;

    /// <summary>消费流程开始前检查模型；模型由拥有者在任务退出后释放。</summary>
    public void Validate() => ocr.Validate();

    /// <summary>默认搜索底部 200 像素；推图可指定 300 像素区域，OCR 门槛由共用识别器维护。</summary>
    public Task<TemplateMatchResult?> RecognizeAsync(byte[] png, CancellationToken ct = default,
        RecognitionRegion region = RecognitionRegion.BottomButtons, bool sortieOpening = false, bool allowRewardIcon = true)
        => Task.Run(() => Recognize(ImageCodec.DecodePng(png), ct, region, sortieOpening, allowRewardIcon), ct);

    /// <summary>在同一帧返回提示的可点击位置，避免额外截图改变判断依据。</summary>
    public TemplateMatchResult? Recognize(ScreenImage screen, CancellationToken ct = default,
        RecognitionRegion region = RecognitionRegion.BottomButtons, bool sortieOpening = false, bool allowRewardIcon = true)
        => RecognizeCore(screen, ct, region, sortieOpening, allowRewardIcon, allowWord: true);

    /// <summary>选关和主动恢复中，地图 NEXT、单个提示词和奖励属性图标都不能授权点击。</summary>
    internal TemplateMatchResult? RecognizeFullText(ScreenImage screen, CancellationToken ct,
        RecognitionRegion region = RecognitionRegion.BottomButtons)
        => RecognizeCore(screen, ct, region, sortieOpening: false, allowRewardIcon: false, allowWord: false);

    private TemplateMatchResult? RecognizeCore(ScreenImage screen, CancellationToken ct, RecognitionRegion region,
        bool sortieOpening, bool allowRewardIcon, bool allowWord)
    {
        ct.ThrowIfCancellationRequested();
        var roi = RecognitionRegions.Resolve(region, screen.Width, screen.Height);
        var mask = OnnxTextRecognizer.CreateWhiteMask(screen, roi, ct);
        var matches = new List<TemplateMatchResult>();
        byte[]? contrast = null;
        foreach (var bounds in LocateLines(mask, roi, ct))
        {
            var text = ocr.Recognize(mask, roi.Width, bounds, ct);
            if (!IsAccepted(text))
            {
                // 奖励机体的白色模型可能与文字粘连，二值化会丢失笔画层次；保留灰度后仍须完整文字及原置信度通过。
                contrast ??= CreateContrastMask(screen, roi, ct);
                // 二值候选外一像素保留抗锯齿；Bounds 已拒绝贴边候选，因此不会越出搜索区域。
                var expanded = new Roi(bounds.X - 1, bounds.Y - 1, bounds.Width + 2, bounds.Height + 2);
                text = ocr.Recognize(contrast, roi.Width, expanded, ct);
                if (!IsAccepted(text)) continue;
            }
            matches.Add(new(new Roi(roi.X + bounds.X, roi.Y + bounds.Y, bounds.Width, bounds.Height), text.Confidence));
        }
        if (sortieOpening && matches.Count == 0)
            FindDimOpening(screen, roi, matches, ct);
        ct.ThrowIfCancellationRequested();
        if (allowWord && matches.Count == 0 && screen.Width == 1920 && screen.Height == 1080 &&
            region is RecognitionRegion.BottomButtons or RecognitionRegion.ProgressTapToNext)
        {
            // 避免遮挡字母把整行粘成一个连通块。只在三个词各自的提示位置读取完整词。
            foreach (var (word, bounds) in RewardWords)
            {
                var local = bounds with { Y = bounds.Y - roi.Y };
                if (!HasLetterInk(mask, roi.Width, local)) continue;
                var text = ocr.Recognize(mask, roi.Width, local, ct);
                if (!AcceptsWord(text, word))
                {
                    contrast ??= CreateContrastMask(screen, roi, ct);
                    text = ocr.Recognize(contrast, roi.Width, local, ct);
                    if (!AcceptsWord(text, word)) continue;
                }
                log.Info(L.Format($"OCR 识别继续提示单词 {word}，置信度 {text.Confidence:P1}。"));
                return new(bounds, text.Confidence);
            }
            // 属性图标只在文字识别失败后参与。名称长度改变横向位置，搜索整条名称栏。
            if (allowRewardIcon && UnitRewardTypeIcons.Find(screen, ct) is { } icon)
            {
                log.Info(L.Format($"识别到机体奖励名称栏属性图标：{icon}，点击底部继续。"));
                return new(new Roi(838, 1005, 245, 45), icon.Confidence);
            }
        }
        if (matches.Count != 1) return null;
        var match = matches[0];
        log.Info($"OCR 识别 TAP TO NEXT，置信度 {match.Confidence:P1}，区域 {match.Region}，中心 ({match.CenterX},{match.CenterY})");
        return match;
    }

    private static bool AcceptsWord(OcrTextRecognition text, string word) =>
        text.Confidence is >= AverageThreshold and <= 1 &&
        (text.MinimumContentConfidence ?? text.MinimumConfidence) is >= LetterThreshold and <= 1 &&
        string.Equals(text.Text.Trim(), word, StringComparison.OrdinalIgnoreCase);

    // 空白或整块白色背景无需送入单词 OCR。
    private static bool HasLetterInk(byte[] mask, int stride, Roi bounds)
    {
        var ink = 0;
        for (int y = bounds.Y; y < bounds.Y + bounds.Height; y++)
            for (int x = bounds.X; x < bounds.X + bounds.Width; x++)
                if (mask[y * stride + x] != 0) ink++;
        var area = bounds.Width * bounds.Height;
        return ink >= area / 18 && ink <= area * 3 / 4;
    }

    /// <summary>开场文字会变暗，光束也可能切断字形。用两侧短横定位完整文字行，仍由 OCR 逐字确认。</summary>
    private void FindDimOpening(ScreenImage screen, Roi roi, List<TemplateMatchResult> matches, CancellationToken ct)
    {
        var ink = new byte[roi.Width * roi.Height];
        for (var y = 0; y < roi.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var offset = ((roi.Y + y) * screen.Width + roi.X) * 4;
            for (var x = 0; x < roi.Width; x++, offset += 4)
            {
                var minimum = Math.Min(screen.Bgra[offset], Math.Min(screen.Bgra[offset + 1], screen.Bgra[offset + 2]));
                ink[y * roi.Width + x] = minimum >= 80 ? (byte)255 : (byte)0;
            }
        }
        using var mask = Mat.FromPixelData(roi.Height, roi.Width, MatType.CV_8UC1, ink);
        using var labels = new Mat(); using var stats = new Mat(); using var centers = new Mat();
        var count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centers);
        var dashes = new List<Roi>();
        for (var i = 1; i < count; i++)
        {
            var w = stats.At<int>(i, 2); var h = stats.At<int>(i, 3);
            if (w is >= 10 and <= 19 && h is >= 3 and <= 9 && w >= 2 * h && stats.At<int>(i, 4) >= w * h * .70)
                dashes.Add(new Roi(stats.At<int>(i, 0), stats.At<int>(i, 1), w, h));
        }
        // 在统一的 1080p 基准画面中，开场模板两端短横中心相距 262 像素。
        dashes.Sort((a, b) => a.CenterX.CompareTo(b.CenterX));
        for (var i = 0; i < dashes.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var left = dashes[i];
            for (var j = i + 1; j < dashes.Count; j++)
            {
                var right = dashes[j];
                var span = right.CenterX - left.CenterX;
                if (span > 275) break;
                if (span < 250 || Math.Abs(left.CenterY - right.CenterY) > 2) continue;
                var bounds = new Roi(left.CenterX + 18, left.CenterY - 22, span - 36, 42);
                if (bounds.Y < 0 || bounds.Y + bounds.Height > roi.Height) continue;
                var text = ocr.Recognize(ink, roi.Width, bounds, ct);
                if (!IsAccepted(text)) continue;
                matches.Add(new(new Roi(roi.X + bounds.X, roi.Y + bounds.Y, bounds.Width, bounds.Height), text.Confidence));
                if (matches.Count > 1) return;
            }
        }
    }

    /// <summary>在同一候选位置保留低饱和亮度的连续层次，避免白色模型背景吞掉半透明文字的抗锯齿。</summary>
    private static byte[] CreateContrastMask(ScreenImage screen, Roi roi, CancellationToken ct)
    {
        var pixels = new byte[roi.Width * roi.Height];
        for (var y = 0; y < roi.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            for (var x = 0; x < roi.Width; x++)
            {
                var i = ((roi.Y + y) * screen.Width + roi.X + x) * 4;
                var light = Math.Min(screen.Bgra[i], Math.Min(screen.Bgra[i + 1], screen.Bgra[i + 2]));
                // 最暗通道抑制彩色背景；80–220 映射为灰度，不改模型的文字及逐字置信度门槛。
                pixels[y * roi.Width + x] = (byte)Math.Clamp((light - 80) * 255 / 140, 0, 255);
            }
        }
        return pixels;
    }

    /// <summary>允许大小写、空白和外侧短横线；不能替换字母、补字或只凭 NEXT 关键词点击。</summary>
    public static bool IsAccepted(OcrTextRecognition text)
    {
        var letters = text.MinimumContentConfidence ?? text.MinimumConfidence;
        return double.IsFinite(text.Confidence) && double.IsFinite(letters) &&
            text.Confidence is >= AverageThreshold and <= 1 && letters is >= LetterThreshold and <= 1 &&
            string.Concat(text.Text.Trim().Trim('-').Where(c => !char.IsWhiteSpace(c)))
                .Equals("TAPTONEXT", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>按白色字形的基线及间距组合完整行；忽略短横线和背景碎点，拒绝 ROI 边缘截断。</summary>
    private static IEnumerable<Roi> LocateLines(byte[] mask, Roi roi, CancellationToken ct)
    {
        using var source = Mat.FromPixelData(roi.Height, roi.Width, MatType.CV_8UC1, mask);
        using var labels = new Mat(); using var stats = new Mat(); using var centers = new Mat();
        var count = Cv2.ConnectedComponentsWithStats(source, labels, stats, centers);
        var lines = new List<List<Roi>>();
        for (var i = 1; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var b = new Roi(stats.At<int>(i, 0), stats.At<int>(i, 1), stats.At<int>(i, 2), stats.At<int>(i, 3));
            var area = stats.At<int>(i, 4);
            var density = (double)area / (b.Width * b.Height);
            if (b.Height is < 12 or > 72 || b.Width < 2 || b.Width > b.Height * 1.6 ||
                area < 15 || density is < .08 or > .95) continue;
            var line = lines.FirstOrDefault(items => Math.Abs(items[0].CenterY - b.CenterY) <= 4 &&
                Math.Abs(items[0].Height - b.Height) <= 6);
            if (line is null) lines.Add([b]); else line.Add(b);
        }
        foreach (var line in lines)
        {
            // 最多桥接两个因背景粘连而缺失的连通块；完整文字仍交由 OCR 严格验证。
            var group = new List<Roi>();
            foreach (var b in line.OrderBy(b => b.X))
            {
                if (group.Count > 0 && b.X - group[^1].X - group[^1].Width > Math.Max(24, b.Height * 2))
                {
                    if (Bounds(group, roi) is { } bounds) yield return bounds;
                    group.Clear();
                }
                group.Add(b);
            }
            if (Bounds(group, roi) is { } last) yield return last;
        }
    }

    /// <summary>允许个别笔画粘连后仍生成整行候选；七个连通块不是通过条件，OCR 仍必须读全九个字母。</summary>
    private static Roi? Bounds(List<Roi> group, Roi roi)
    {
        if (group.Count is < 7 or > 14) return null;
        var x = group.Min(b => b.X); var y = group.Min(b => b.Y);
        var right = group.Max(b => b.X + b.Width); var bottom = group.Max(b => b.Y + b.Height);
        if (x == 0 || y == 0 || right == roi.Width || bottom == roi.Height) return null;
        return new(x, y, right - x, bottom - y);
    }
}
