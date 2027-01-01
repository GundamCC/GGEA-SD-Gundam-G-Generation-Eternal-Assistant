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
        // 七位库存若仍用原字号，居中的首尾可能同时超出 140 像素。先检查字行中部，
        // 避开底部斜边。触边时不能使用可能截短的读数，只在本卡内取完整字行。
        if (line is { Width: 140, Height: 29 } && TouchesSides(pixels, line.Width))
        {
            var wide = line with { X = line.X - 6, Width = line.Width + 12 };
            var full = NumericOcr.PrepareLine(frame, wide, false, out contrast);
            if (full is null || TouchesSides(full, wide.Width, either: true)) return false;
            var reading = ocr.RecognizeNumberLine(full, wide.Width, new(0, 0, wide.Width, wide.Height), ct);
            trace?.Invoke($"材料宽行 {wide}，{reading.Diagnostic}");
            if (reading.MinimumConfidence < .80 || !NumericOcr.HasShape(reading.Text, NumericFormat.Pair)) return false;
            var check = Read(ocr, frame, wide with { Y = wide.Y - 2 }, false, ct, out _, trace);
            return check == reading.Text && TryReadPair(check, out selected, out stock) && stock is >= 1000000 and <= 9999999;
        }
        var bounds = new Roi(0, 0, line.Width, line.Height);
        var first = ocr.RecognizeNumberLine(pixels, line.Width, bounds, ct);
        if (first.MinimumConfidence >= .80 && TryReadPair(first.Text, out selected, out stock)) return true;
        trace?.Invoke($"材料区域 {line} 对比度 {contrast}，{first.Diagnostic}");
        // 材料卡右下斜边偶尔被高分读作句点。只为这一种画面开放同帧复读，不直接删标点取库存。
        bool trailingDot = first.Text.EndsWith('.');
        bool longStock = false;
        if (trailingDot)
        {
            int digits = first.Text.Length - first.Text.IndexOf('/') - 2;
            longStock = digits is 6 or 7 && NumericOcr.HasShape(first.Text.AsSpan(0, first.Text.Length - 1), NumericFormat.Pair);
            if (!HasMaterialCorner(pixels, line.Width, line.Height, longStock)) return false;
        }
        else if (first.MinimumConfidence >= .80) return false;

        // 优先复用上下偏移的完整读数。不同库存、份数或高分非法字符一律不能靠投票覆盖。
        var upper = Read(ocr, frame, line with { Y = line.Y - 2 }, false, ct, out _, trace);
        var lower = Read(ocr, frame, line with { Y = line.Y + 2 }, false, ct, out _, trace);
        if (trailingDot)
        {
            // 长库存上移后斜边仍可能被读成低置信句点。只在缺一次有效读数时遮掉已核实的斜边，
            // 用原位置整行重新识别。上下读数有冲突时不引入第三票，也不使用执行计划补数字。
            if (longStock && (upper is null) != (lower is null))
            {
                RemoveMaterialCorner(pixels, line.Width, line.Height);
                var clean = ocr.RecognizeNumberLine(pixels, line.Width, bounds, ct);
                trace?.Invoke($"材料斜边复核，{clean.Diagnostic}");
                if (clean.MinimumConfidence < .80) return false;
                return ConfirmMaterialPairAtCorner(first.Text, upper ?? lower, clean.Text, out selected, out stock);
            }
            return ConfirmMaterialPairAtCorner(first.Text, upper, lower, out selected, out stock);
        }
        if (upper is not null && lower is not null)
            return upper == lower && TryReadPair(upper, out selected, out stock);
        if ((upper ?? lower) is { } one)
        {
            var trimmed = Read(ocr, frame, line, false, ct, out _, trace, trimLeft: true);
            if (trimmed is not null) return trimmed == one && TryReadPair(one, out selected, out stock);
            if (one != first.Text) return false;
        }
        else if (NumericOcr.HasShape(first.Text, NumericFormat.Pair) && HasMaterialCorner(pixels, line.Width, line.Height))
        {
            // 卡片斜边触边时，公共复核无法圈定短数量（如特殊材料 0/20）。只去左侧空白，复读完整字行。
            var trimmed = Read(ocr, frame, line, false, ct, out _, trace, trimLeft: true);
            if (trimmed is not null)
            {
                if (trimmed != first.Text) return false;
                var shifted = Read(ocr, frame, line with { Y = line.Y + 2 }, false, ct, out _, trace, trimLeft: true);
                if (shifted is not null) return shifted == trimmed && TryReadPair(trimmed, out selected, out stock);
            }
        }
        var result = NumericOcr.Recheck(ocr, pixels, line.Width, bounds, first, NumericFormat.Pair, ct, trace: trace);
        return result.MinimumConfidence >= .80 && TryReadPair(result.Text, out selected, out stock);
    }

    private const int CornerSize = 6;
    private const int CornerInk = 80;

    private static bool TouchesSides(byte[] pixels, int width, bool either = false)
    {
        int left = 0, right = 0;
        for (int y = 6; y < 20; y++)
        {
            if (pixels[y * width] >= CornerInk) left++;
            if (pixels[(y + 1) * width - 1] >= CornerInk) right++;
        }
        return either ? left + right > 0 : left >= 2 && right >= 2;
    }

    // 短库存仍保留整个角区的空白。六、七位库存的末位横画可能伸到斜边上方，
    // 逐行量取实际斜边，数字与该行斜边之间仍须至少有三列空白，且不得触及右侧边界。
    internal static bool HasMaterialCorner(byte[] pixels, int width, int height, bool longStock = false)
    {
        const int gap = 3;
        if (width <= CornerSize + gap || height <= CornerSize) return false;
        int previous = 0;
        for (int y = 0; y < height; y++)
        {
            var row = pixels.AsSpan(y * width, width);
            var run = CornerRun(row);
            if (run > 0 && y < height - CornerSize || run < previous || run > previous + 2) return false;
            int left = width - (longStock ? run : CornerSize) - gap;
            for (int x = left; x < width - run; x++)
                if (row[x] >= CornerInk) return false;
            previous = run;
        }
        return previous >= 3 && pixels[(height - 3) * width + width - 1] >= CornerInk;
    }

    private static int CornerRun(ReadOnlySpan<byte> row)
    {
        int run = 0;
        while (run < CornerSize && row[row.Length - 1 - run] >= CornerInk) run++;
        return run;
    }

    // 只修改 PrepareLine 返回的局部灰度副本，不裁切整列，也不改动设备原帧。
    private static void RemoveMaterialCorner(byte[] pixels, int width, int height)
    {
        for (int y = height - CornerSize; y < height; y++)
        {
            var row = pixels.AsSpan(y * width, width);
            row[(width - CornerRun(row))..].Clear();
        }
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
