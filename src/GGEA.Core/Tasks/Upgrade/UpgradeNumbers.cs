using System.Globalization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>仅识别数字及分隔符。按数字行的实际对比度拉伸，让置灰库存也可读取。</summary>
internal static class UpgradeNumbers
{
    // 材料上下偏移和交付卡定位需要原始观察，避免每个候选区域各自递归复核。
    internal static string? Read(OnnxTextRecognizer ocr, ScreenImage screen, Roi roi, bool darkInk,
        CancellationToken ct, out int contrast, Action<string>? trace = null, bool trimLeft = false)
    {
        ct.ThrowIfCancellationRequested();
        var line = NumericOcr.PrepareLine(screen, roi, darkInk, out contrast);
        if (line is null)
        {
            trace?.Invoke($"对比度 {contrast}，未进入 OCR");
            return null;
        }
        int left = 0;
        if (trimLeft)
        {
            // 在原灰度行上找最左笔画，保留三像素边距和完整的右侧库存，不按预期位数截断。
            int first = roi.Width;
            for (int i = 0; i < line.Length; i++)
                if (line[i] >= 80) first = Math.Min(first, i % roi.Width);
            if (first == roi.Width || first <= 3) return null;
            left = first - 3;
        }
        var result = ocr.RecognizeNumberLine(line, roi.Width, new(left, 0, roi.Width - left, roi.Height), ct);
        trace?.Invoke(result.Diagnostic);
        return result.MinimumConfidence >= .80 ? result.Text : null;
    }

    // 短的“已选数/库存”居中时左侧留白较多。复核只读同一帧，不能用计划份数猜数字。
    internal static bool TryReadMaterialPair(OnnxTextRecognizer ocr, ScreenImage frame, Roi line, CancellationToken ct,
        out int selected, out int stock, out int contrast, Action<string>? trace = null)
    {
        ct.ThrowIfCancellationRequested();
        selected = stock = 0;
        var pixels = NumericOcr.PrepareLine(frame, line, false, out contrast);
        if (pixels is null)
        {
            trace?.Invoke($"材料区域 {line} 对比度 {contrast}，未进入 OCR");
            return false;
        }
        var bounds = new Roi(0, 0, line.Width, line.Height);
        var first = ocr.RecognizeNumberLine(pixels, line.Width, bounds, ct);
        if (first.MinimumConfidence >= .80 && TryReadPair(first.Text, out selected, out stock)) return true;
        trace?.Invoke($"材料区域 {line} 对比度 {contrast}，{first.Diagnostic}");
        // 材料卡右下斜边偶尔被高分读作句点。只为这一种画面开放同帧复读，不直接删标点取库存。
        bool trailingDot = first.Text.EndsWith('.');
        if (trailingDot)
        {
            if (!HasMaterialCorner(pixels, line.Width, line.Height)) return false;
        }
        else if (first.MinimumConfidence >= .80) return false;

        // 优先复用上下偏移的完整读数。不同库存、份数或高分非法字符一律不能靠投票覆盖。
        var upper = Read(ocr, frame, line with { Y = line.Y - 2 }, false, ct, out _, trace);
        var lower = Read(ocr, frame, line with { Y = line.Y + 2 }, false, ct, out _, trace);
        if (trailingDot)
            return ConfirmMaterialPairAtCorner(first.Text, upper, lower, out selected, out stock);
        if (upper is not null && lower is not null)
            return upper == lower && TryReadPair(upper, out selected, out stock);
        if ((upper ?? lower) is { } one)
        {
            var trimmed = Read(ocr, frame, line, false, ct, out _, trace, trimLeft: true);
            if (trimmed is not null) return trimmed == one && TryReadPair(one, out selected, out stock);
            if (one != first.Text) return false;
        }
        var result = NumericOcr.Recheck(ocr, pixels, line.Width, bounds, first, NumericFormat.Pair, ct, trace: trace);
        return result.MinimumConfidence >= .80 && TryReadPair(result.Text, out selected, out stock);
    }

    // 只认与数字隔开至少三列、向右下逐行变宽且同时贴住两条边的小斜角。
    // 字行内部的标点、截断数字和孤立亮点不满足这个形状。
    internal static bool HasMaterialCorner(byte[] pixels, int width, int height)
    {
        const int edge = 6, gap = 3;
        if (width <= edge + gap || height <= edge) return false;
        int previous = 0;
        for (int y = 0; y < height; y++)
        {
            int run = 0;
            for (int x = width - 1; x >= width - edge - gap; x--)
            {
                if (pixels[y * width + x] < 80) continue;
                if (y < height - edge || run >= edge || x != width - 1 - run) return false;
                run++;
            }
            if (run < previous || run > previous + 2) return false;
            previous = run;
        }
        return previous >= 3 && pixels[(height - 3) * width + width - 1] >= 80;
    }

    // Read 已按最低字符置信度筛掉不可靠的读数。两次复读和首读的所有数字、分隔符必须逐字一致。
    internal static bool ConfirmMaterialPairAtCorner(string first, string? upper, string? lower,
        out int selected, out int stock)
    {
        selected = stock = 0;
        return upper is not null && upper == lower && first == upper + "." &&
            NumericOcr.HasShape(upper, NumericFormat.Pair) && TryReadPair(upper, out selected, out stock);
    }

    internal sealed record LevelReading(int Contrast, int GlyphCount, bool WholeGlyphs, OcrTextRecognition? Ocr)
    {
        public int? Value => WholeGlyphs && Ocr is { MinimumConfidence: >= .80 } &&
            Ocr.Text.Length == GlyphCount && Ocr.Text.All(char.IsAsciiDigit) &&
            int.TryParse(Ocr.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var level) && level > 0
            ? level : null;
    }

    // 等级是分开排印的正整数。独立统计可见字形，避免高分的漏字或多字通过数值校验。
    internal static LevelReading ReadLevel(OnnxTextRecognizer ocr, ScreenImage frame, Roi roi, CancellationToken ct,
        bool withLabel = false)
    {
        ct.ThrowIfCancellationRequested();
        var line = NumericOcr.PrepareLine(frame, roi, false, out var contrast);
        if (line is null) return new(contrast, 0, false, null);
        int start = 0;
        int count = 0, left = roi.Width, top = roi.Height, bottom = -1;
        bool whole = true;
        for (int x = 0; x <= roi.Width; x++)
        {
            bool ink = false;
            if (bottom < 0) start = x;
            if (x < roi.Width)
            {
                for (var y = 0; y < roi.Height; y++)
                {
                    if (line[y * roi.Width + x] < 80) continue;
                    ink = true;
                    top = Math.Min(top, y);
                    bottom = Math.Max(bottom, y);
                    left = Math.Min(left, x);
                }
            }
            if (ink || bottom < 0) continue;
            count += CountSeparatedCores(line, roi, start, x);
            // 短横等低矮符号也计入字形，禁止把真实负号当留白抹掉。
            whole &= bottom - top + 1 >= roi.Height / 2;
            top = roi.Height;
            bottom = -1;
        }
        left = Math.Max(0, left - 3);
        var bounds = new Roi(left, 0, roi.Width - left, roi.Height);
        var result = ocr.RecognizeNumberLine(line, roi.Width, bounds, ct);
        if (whole && count > 0 && result.Text.Length == count)
            result = NumericOcr.Recheck(ocr, line, roi.Width, bounds, result,
                withLabel ? NumericFormat.Level : NumericFormat.Integer, ct);
        return new(contrast, count, whole && count > 0, result);
    }

    // 720p 放大后的抗锯齿边缘可能把 7 和 0 粘成一段。只在段内有多个完整亮笔画时拆分，
    // 低亮度的独立字符（包括负号）仍由外层计数，OCR 始终读取完整灰度图。
    private static int CountSeparatedCores(byte[] line, Roi roi, int start, int end)
    {
        int count = 0, top = roi.Height, bottom = -1;
        for (int x = start; x <= end; x++)
        {
            bool ink = false;
            if (x < end)
                for (int y = 0; y < roi.Height; y++)
                    if (line[y * roi.Width + x] >= 130)
                    {
                        ink = true;
                        top = Math.Min(top, y);
                        bottom = Math.Max(bottom, y);
                    }
            if (ink || bottom < 0) continue;
            if (bottom - top + 1 < roi.Height / 2) return 1;
            count++;
            top = roi.Height;
            bottom = -1;
        }
        return Math.Max(1, count);
    }

    internal static bool TryReadPair(string? text, out int left, out int right)
    {
        left = right = 0;
        var parts = text?.Split('/', StringSplitOptions.TrimEntries);
        return parts is { Length: 2 } && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out left)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out right) && left <= right;
    }
}
