using System.Globalization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>仅识别数字及分隔符。按数字行的实际对比度拉伸，让置灰库存也可读取。</summary>
internal static class UpgradeNumbers
{
    internal static string? Read(OnnxTextRecognizer ocr, ScreenImage screen, Roi roi, bool darkInk,
        CancellationToken ct, out int contrast, Action<string>? trace = null, bool trimLeft = false)
    {
        var line = PrepareLine(screen, roi, darkInk, out contrast);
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
        out int selected, out int stock, out int contrast)
    {
        var text = Read(ocr, frame, line, false, ct, out contrast);
        if (TryReadPair(text, out selected, out stock)) return true;
        var upper = Read(ocr, frame, line with { Y = line.Y - 2 }, false, ct, out _);
        var lower = Read(ocr, frame, line with { Y = line.Y + 2 }, false, ct, out _);
        if (upper == lower) return TryReadPair(upper, out selected, out stock);

        // 仅补足一个低置信度读数。两次高置信度结果冲突时拒绝，不以第三次投票覆盖。
        if (text is not null || (upper is not null && lower is not null)) return false;
        var trimmed = Read(ocr, frame, line, false, ct, out _, trimLeft: true);
        return trimmed == (upper ?? lower) && TryReadPair(trimmed, out selected, out stock);
    }

    internal sealed record LevelReading(int Contrast, int GlyphCount, bool WholeGlyphs, OcrTextRecognition? Ocr)
    {
        public int? Value => WholeGlyphs && Ocr is { MinimumConfidence: >= .80 } &&
            Ocr.Text.Length == GlyphCount && Ocr.Text.All(char.IsAsciiDigit) &&
            int.TryParse(Ocr.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var level) && level > 0
            ? level : null;
    }

    // 等级是分开排印的正整数。独立统计可见字形，避免高分的漏字或多字通过数值校验。
    internal static LevelReading ReadLevel(OnnxTextRecognizer ocr, ScreenImage frame, Roi roi, CancellationToken ct)
    {
        var line = PrepareLine(frame, roi, false, out var contrast);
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
        var result = ocr.RecognizeNumberLine(line, roi.Width, new(left, 0, roi.Width - left, roi.Height), ct);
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

    private static byte[]? PrepareLine(ScreenImage screen, Roi roi, bool darkInk, out int contrast)
    {
        var line = new byte[roi.Width * roi.Height];
        for (var y = 0; y < roi.Height; y++)
        for (var x = 0; x < roi.Width; x++)
        {
            var j = ((roi.Y + y) * screen.Width + roi.X + x) * 4;
            var gray = (screen.Bgra[j] * 114 + screen.Bgra[j+1] * 587 + screen.Bgra[j+2] * 299) / 1000;
            line[y * roi.Width + x] = (byte)(darkInk ? 255 - gray : gray);
        }
        var sorted = line.ToArray();
        Array.Sort(sorted);
        var background = sorted[sorted.Length / 2];
        contrast = sorted[sorted.Length * 99 / 100] - background;
        if (contrast < 20) return null;
        for (var i = 0; i < line.Length; i++)
            line[i] = (byte)Math.Clamp((line[i] - background - 3) * 255 / (contrast - 3), 0, 255);
        return line;
    }

    internal static bool TryReadPair(string? text, out int left, out int right)
    {
        left = right = 0;
        var parts = text?.Split('/', StringSplitOptions.TrimEntries);
        return parts is { Length: 2 } && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out left)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out right) && left <= right;
    }
}
