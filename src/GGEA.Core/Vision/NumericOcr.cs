namespace GGEA.App.Vision;

/// <summary>只约束整行字形。余量、价格、等级上限和任务目标仍由各页面独立核对。</summary>
internal enum NumericFormat { Integer, Pair, ApBalance, GroupedInteger, Level, Percent, HardTitle, EventHardTitle }

/// <summary>复用窗口的离线会话。同一帧只在首读存疑时复核，不修改文字模型的解码或点击时机。</summary>
internal static class NumericOcr
{
    // 数字、成对计数和 AP 的语法不同。业务方继续判定是否在范围内，绝不传入目标值引导 OCR。
    internal static string? Read(OnnxTextRecognizer ocr, ScreenImage screen, Roi roi, bool darkInk,
        NumericFormat format, CancellationToken ct, Action<string>? trace = null)
    {
        ct.ThrowIfCancellationRequested();
        var line = PrepareLine(screen, roi, darkInk, out var contrast);
        if (line is null)
        {
            trace?.Invoke($"对比度 {contrast}，未进入 OCR");
            return null;
        }
        var result = ocr.RecognizeField(line, roi.Width, new(0, 0, roi.Width, roi.Height), format, ct, trace: trace);
        return result.MinimumConfidence >= .80 && HasShape(result.Text, format) ? result.Text : null;
    }

    internal static byte[]? PrepareLine(ScreenImage screen, Roi roi, bool darkInk, out int contrast)
    {
        contrast = 0;
        if (roi.X < 0 || roi.Y < 0 || roi.Width <= 0 || roi.Height <= 0 ||
            roi.X > screen.Width - roi.Width || roi.Y > screen.Height - roi.Height) return null;
        // 8 位亮度只有 256 个取值。直接查累计直方图，保持原中位数和第 99 百分位所用的下标。
        Span<int> histogram = stackalloc int[256];
        histogram.Clear();
        var line = new byte[roi.Width * roi.Height];
        for (var y = 0; y < roi.Height; y++)
        for (var x = 0; x < roi.Width; x++)
        {
            var j = ((roi.Y + y) * screen.Width + roi.X + x) * 4;
            var gray = (screen.Bgra[j] * 114 + screen.Bgra[j+1] * 587 + screen.Bgra[j+2] * 299) / 1000;
            var value = (byte)(darkInk ? 255 - gray : gray);
            histogram[value]++;
            line[y * roi.Width + x] = value;
        }
        int background = 0, peak = 0, cumulative = 0;
        for (int i = 0; i < histogram.Length; i++)
        {
            cumulative += histogram[i];
            if (cumulative <= line.Length / 2) background = i + 1;
            if (cumulative > line.Length * 99 / 100) { peak = i; break; }
        }
        contrast = peak - background;
        if (contrast < 20) return null;
        for (var i = 0; i < line.Length; i++)
            line[i] = (byte)Math.Clamp((line[i] - background - 3) * 255 / (contrast - 3), 0, 255);
        return line;
    }

    internal static OcrTextRecognition RecognizeField(this OnnxTextRecognizer ocr, byte[] pixels, int stride,
        Roi bounds, NumericFormat format, CancellationToken ct, double minimum = .80, double average = 0,
        Action<string>? trace = null)
    {
        var first = ocr.RecognizeNumberLine(pixels, stride, bounds, ct);
        trace?.Invoke(first.Diagnostic);
        return Recheck(ocr, pixels, stride, bounds, first, format, ct, minimum, average, trace);
    }

    // 已有专用定位和复读的页面可以直接传入首读。失败保留原始观察，供原解码器拒绝和诊断。
    internal static OcrTextRecognition Recheck(OnnxTextRecognizer ocr, byte[] pixels, int stride, Roi bounds,
        OcrTextRecognition first, NumericFormat format, CancellationToken ct, double minimum = .80,
        double average = 0, Action<string>? trace = null)
    {
        ct.ThrowIfCancellationRequested();
        bool Confident(OcrTextRecognition r) => r.MinimumConfidence >= minimum && r.Confidence >= average;
        // 右对齐 AP 的宽空白偶尔会读出前导逗号。仅允许重新读取整行，绝不直接把去标点的文本当余额。
        var leadingComma = format == NumericFormat.ApBalance && first.Text.StartsWith(',');
        if (!leadingComma && Confident(first)) return first;
        var expected = leadingComma ? first.Text[1..] : first.Text;
        if (!HasShape(expected, format)) return first;
        if (Locate(pixels, stride, bounds, ct) is not { } ink ||
            leadingComma && ink.X - bounds.X < bounds.Width / 5) return first;

        // 字形周围留三像素，绝不扩大到相邻控件。原本已定位到字形的掩码只改变外侧白边。
        int left = Math.Max(bounds.X, ink.X - 3), top = Math.Max(bounds.Y, ink.Y - 3);
        var crop = new Roi(left, top, Math.Min(bounds.X + bounds.Width, ink.X + ink.Width + 3) - left,
            Math.Min(bounds.Y + bounds.Height, ink.Y + ink.Height + 3) - top);
        if (crop == bounds) crop = ink;
        var gray = crop == bounds ? Padded(3) : ocr.RecognizeNumberLine(pixels, stride, crop, ct);
        trace?.Invoke($"裁边 {crop}，{gray.Diagnostic}");
        if (!Confident(gray) || gray.Text != expected) return first;

        // 纯二值掩码再次二值化会得到相同输入，改用不同边距。两次均须达标且逐字相同。
        var mask = Binarize();
        var other = mask is null
            ? Padded(bounds.Width == ink.Width + 10 ? 6 : 5)
            : ocr.RecognizeNumberLine(mask, crop.Width, new(0, 0, crop.Width, crop.Height), ct);
        trace?.Invoke($"{(mask is null ? "留边" : "二值")}，{other.Diagnostic}");
        return Confident(other) && other.Text == expected ? gray : first;

        OcrTextRecognition Padded(int margin)
        {
            int width = ink.Width + margin * 2, height = ink.Height + margin * 2;
            var copy = new byte[width * height];
            for (int y = 0; y < ink.Height; y++)
                Buffer.BlockCopy(pixels, (y + ink.Y) * stride + ink.X, copy, (y + margin) * width + margin, ink.Width);
            return ocr.RecognizeNumberLine(copy, width, new(0, 0, width, height), ct);
        }

        byte[]? Binarize()
        {
            var mask = new byte[crop.Width * crop.Height];
            var changed = false;
            for (int y = 0; y < crop.Height; y++)
            for (int x = 0; x < crop.Width; x++)
            {
                var value = pixels[(y + crop.Y) * stride + x + crop.X];
                if (value is > 0 and < 255) changed = true;
                if (value >= 128) mask[y * crop.Width + x] = 255;
            }
            return changed ? mask : null;
        }
    }

    // 不丢弃独立的小笔画，尤其是负号、斜杠和百分号。触及原始图像边缘时无法确认数字完整。
    private static Roi? Locate(byte[] pixels, int stride, Roi bounds, CancellationToken ct)
    {
        int left = stride, right = -1, top = pixels.Length / stride, bottom = -1;
        for (int y = bounds.Y; y < bounds.Y + bounds.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            for (int x = bounds.X; x < bounds.X + bounds.Width; x++)
            {
                var value = pixels[y * stride + x];
                if (value < 80) continue;
                left = Math.Min(left, x); right = Math.Max(right, x);
                top = Math.Min(top, y); bottom = Math.Max(bottom, y);
            }
        }
        if (left == 0 || top == 0 || right == stride - 1 || bottom == pixels.Length / stride - 1 ||
            right - left < 2 || bottom - top < Math.Max(8, bounds.Height / 3)) return null;
        return new(left, top, right - left + 1, bottom - top + 1);
    }

    internal static bool HasShape(ReadOnlySpan<char> text, NumericFormat format)
    {
        static bool Digits(ReadOnlySpan<char> s) => !s.IsEmpty && !s.ContainsAnyExceptInRange('0', '9');
        switch (format)
        {
            case NumericFormat.Integer: return Digits(text);
            case NumericFormat.Level: return text.StartsWith("LV") && Digits(text[2..]);
            case NumericFormat.Percent: return text.EndsWith("%") && Digits(text[..^1]);
            case NumericFormat.HardTitle: return text.StartsWith("HARDSTAGE") && Digits(text[9..]);
            case NumericFormat.EventHardTitle: return text.StartsWith("HARD-") && Digits(text[5..]);
            case NumericFormat.Pair:
            case NumericFormat.ApBalance:
                int slash = text.IndexOf('/');
                return slash > 0 && Digits(text[(slash + 1)..]) &&
                    (Digits(text[..slash]) || format == NumericFormat.ApBalance && text[..slash].SequenceEqual("999+"));
            case NumericFormat.GroupedInteger:
                int index = text.IndexOf(',');
                if (index < 0) return Digits(text);
                if (index is < 1 or > 3 || !Digits(text[..index])) return false;
                while (index < text.Length)
                {
                    if (text[index] != ',' || text.Length - index < 4 || !Digits(text.Slice(index + 1, 3))) return false;
                    index += 4;
                }
                return true;
            default: return false;
        }
    }
}
