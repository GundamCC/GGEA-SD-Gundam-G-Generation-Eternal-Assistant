using System.Globalization;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>本轮交付使用的保护选项快照，两个开关均默认开启。</summary>
public sealed record DeliveryProtection(bool ProtectLimitBreak = true, bool ProtectHighLevel = true);

/// <summary>只读取确认交付弹窗。游戏已按机体筛选库存，只按卡框、等级、突破与锁定状态选卡。</summary>
internal sealed class DeliveryPage(OnnxTextRecognizer ocr, DeliveryProtection protection, int minimumLevel)
{
    private const string Root = "resources/templates/base/character_requests/";
    private readonly TemplateMatcher _matcher = new();
    private readonly TemplateImages _title = new(Root + "title_confirm_delivery.png");
    private readonly TemplateImages _submit = new(Root + "button_submit_delivery.png");
    private readonly TemplateImages _cancel = new(Root + "button_cancel_delivery.png");

    private readonly TemplateImages? _methods = System.IO.File.Exists(GGEA.App.Config.ConfigService.ResolvePath(Root + "button_obtain_methods.png"))
        ? new(Root + "button_obtain_methods.png") : null;
    private readonly TemplateImages _lock = new(Root + "delivery_card_lock.png", includeLowResolution: true);
    internal sealed record Card(int X, int Top, int Level, int? LimitBreaks)
    {
        public int CenterY => Top + 78;
    }
    internal sealed record View(int Count, int ThumbTop, int ThumbEnd, Card? Candidate, Roi? Submit, Roi Cancel, string? Issue = null, Roi? Methods = null)
    {
        // 滚动或取消后画面已经改变，只给无可选卡的识别异常保留对应原帧。
        internal ScreenImage? IssueFrame { get; init; }
        public bool UncertainCards => Issue is not null;
        public bool AtBottom => ThumbEnd == -1 || ThumbEnd >= 846;
        public bool AtTop => ThumbTop == -1 || ThumbTop <= 503;
    }

    // 撤销选择只需确认交付弹窗身份和取消按钮，不依赖可能正读不出的数量。
    internal Roi? FindCancel(ScreenImage frame, CancellationToken ct) =>
        frame.Width == 1920 && frame.Height == 1080 &&
        _title.Match(_matcher, frame, .90, new(866, 62, 191, 66), ct) is not null
            ? _cancel.Match(_matcher, frame, RecognitionRegions.MaximumButtonThreshold, new(721, 958, 108, 70), ct)?.Region : null;

    internal View? Read(ScreenImage frame, CancellationToken ct) => Read(frame, ct, out _);

    internal View? Read(ScreenImage frame, CancellationToken ct, out string observation)
    {
        observation = $"画面尺寸 {frame.Width}×{frame.Height}";
        if (frame.Width != 1920 || frame.Height != 1080) return null;
        observation = "未命中确认交付标题";
        if (_title.Match(_matcher, frame, .90, new(866, 62, 191, 66), ct) is null) return null;
        // 每次交付一台，只读取随选卡变化的选中数。
        var cancel = _cancel.Match(_matcher, frame, RecognitionRegions.MaximumButtonThreshold, new(721, 958, 108, 70), ct);
        var pair = NumericOcr.Read(ocr, frame, new(1337, 799, 69, 44), true, NumericFormat.Pair, ct);
        observation = $"取消按钮{(cancel is null ? "未命中" : "已命中")}，选择数量 {pair ?? "未读出"}";
        if (cancel is null || pair is not ("0/1" or "1/1")) return null;
        var first = -1;
        var last = -1;

        for (int y = 501; y <= 848; y++)
        {
            int i = (y * frame.Width + 1440) * 4;
            var pixels = frame.Bgra;
            if (pixels[i] > 226 && pixels[i + 1] > 223 && pixels[i + 2] > 199)
            {
                if (first == -1) first = y;
                last = y;
            }

        }
        // 没有滚动条的短列表或空列表也有 0/1 计数。依据当帧卡位和锁定标记决定是否打开获得方法。
        if (pair == "0/1")
        {
            var candidate = FindCard(frame, first >= 0, ct, out var uncertain);
            var methods = candidate is null && uncertain is null
                ? _methods?.Match(_matcher, frame, RecognitionRegions.MaximumButtonThreshold, new(1120, 310, 330, 140), ct)?.Region : null;
            return new(0, first, last, candidate, null, cancel.Region, uncertain, methods)
            {
                IssueFrame = candidate is null && uncertain is not null ? frame : null
            };
        }
        var submit = _submit.Match(_matcher, frame, RecognitionRegions.MaximumButtonThreshold, new(1096, 960, 111, 69), ct);
        return new(1, first, last, null, submit?.Region, cancel.Region);
    }

    private Card? FindCard(ScreenImage frame, bool scrollable, CancellationToken ct, out string? uncertain)
    {
        uncertain = null;
        var cards = new List<Card>();
        for (var x = 580; x <= 1340; x += 190)
        {
            // 右侧数量浮层会盖住部分库存，拖动前后的重叠行可用于重新检查。
            var end = x >= 900 ? 780 : 848;
            var top = -1;
            var last = -1;
            for (var y = 501; y <= end + 1; y++)
            {
                ct.ThrowIfCancellationRequested();
                if (y <= end && IsCardRow(frame, x, y))
                {
                    if (top < 0) top = y;
                    last = y;
                    continue;
                }
                if (top < 0 || (y <= end && y - last < 6)) continue;
                var height = last - top + 1;
                if (height is >= 156 and <= 180 && top >= 505 && top + 170 <= end)
                {
                    var card = ReadCard(frame, x, top, ct, out var unreadable);
                    uncertain ??= unreadable;
                    if (card is not null) cards.Add(card);
                }
                else if (height >= 26 && !(scrollable && (top <= 503 || last >= end - 6)))
                    uncertain ??= L.Format($"卡位 ({x},{top}) 的卡框不完整");
                top = -1;
            }
        }
        return cards.OrderByDescending(c => c.Top / 5).ThenBy(c => c.X).FirstOrDefault();
    }

    // 槽位左侧间隙随列表背景变化。沿卡宽横向采样以定位整张卡的上下边缘，不使用机体图案。
    private static bool IsCardRow(ScreenImage frame, int x, int y)
    {
        var p = frame.Bgra;
        var gap = (y * frame.Width + x - 86) * 4;
        var distinct = 0;
        for (var dx = -55; dx <= 55; dx += 5)
        {
            var i = (y * frame.Width + x + dx) * 4;
            if ((Math.Abs(p[i] - p[gap]) > 34 || Math.Abs(p[i + 1] - p[gap + 1]) > 34 ||
                 Math.Abs(p[i + 2] - p[gap + 2]) > 34) && ++distinct >= 8) return true;
        }
        return false;
    }

    private Card? ReadCard(ScreenImage frame, int x, int top, CancellationToken ct, out string? uncertain)
    {
        uncertain = null;
        if (_lock.Match(_matcher, frame, .90, new(x + 23, top + 76, 62, 52), ct) is not null) return null;
        var levelArea = new Roi(x - 39, top + 115, 78, 37);
        int? ReadLevel(Roi area)
        {
            var label = UpgradeNumbers.Read(ocr, frame, area, false, ct, out var contrast);
            return contrast >= 90 ? ParseLevel(label) : null;
        }
        var line = LocateLevelLine(frame, levelArea);
        var detected = (line is { } band ? ReadLevel(band) : null) ?? ReadLevel(levelArea);
        if (detected is null && line is { } text)
        {
            // 雷电 720p 的 LV10 保留整行左侧留白时，最低字符置信度可能不足。
            // 只对已定位的字行裁去左侧空白，包含 LV 在内的每个字形都要完整，避免漏读高位。
            var retry = UpgradeNumbers.ReadLevel(ocr, frame, text, ct, withLabel: true);
            if (retry is { Contrast: >= 90, WholeGlyphs: true, Ocr: { MinimumConfidence: >= .80 } result } &&
                retry.GlyphCount == result.Text.Length)
                detected = ParseLevel(result.Text);
        }
        if (detected is not int level)
        {
            uncertain = L.Format($"卡位 ({x},{top}) 的等级读不清");
            return null;
        }
        if (!AcceptsLevel(level, minimumLevel, protection.ProtectHighLevel)) return null;
        if (!protection.ProtectLimitBreak) return new(x, top, level, null);
        var stars = line is { } row ? ReadLimitBreaks(frame, x, row.Y + row.Height - 3 + 18) : null;
        if (stars is null)
        {
            uncertain = L.Format($"卡位 ({x},{top}) 的突破星数读不清");
            return null;
        }
        return stars > 0 ? null : new(x, top, level, stars.Value);
    }

    private static int? ParseLevel(string? label) =>
        label?.StartsWith("LV", StringComparison.Ordinal) == true &&
        int.TryParse(label.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
        value is >= 1 and <= 100 ? value : null;

    internal static bool AcceptsLevel(int level, int minimum, bool protectHighLevel) =>
        level >= minimum && (!protectHighLevel || level < 60);

    // 星级采样带在 LV 白字底部下方 18 像素。按已识别的字行定位，避免卡面颜色或卡框偏移影响突破保护。
    private static Roi? LocateLevelLine(ScreenImage frame, Roi area)
    {
        int bottom = -1;
        for (int y = area.Y + area.Height - 1; y >= area.Y - 1; y--)
        {
            var bright = 0;
            for (int x = area.X; y >= area.Y && x < area.X + area.Width; x++)
            {
                var i = (y * frame.Width + x) * 4;
                if (Math.Min(frame.Bgra[i], Math.Min(frame.Bgra[i + 1], frame.Bgra[i + 2])) >= 180) bright++;
            }
            if (bright >= 8)
            {
                if (bottom < 0) bottom = y;
                continue;
            }
            // 完整白字笔画带上下各留两像素，OCR 与突破星使用同一行底边。
            if (bottom - y >= 16 && bottom < area.Y + area.Height - 1 && y >= area.Y)
                return new(area.X, y - 1, area.Width, bottom - y + 4);
            bottom = -1;
        }
        return null;
    }

    // 星级在卡底居中，金星和彩星共用同一间距。以两端的当行底色去掉边框阴影，
    // 只接受完整的 0–3 颗星；被遮挡或图形宽度、中心不一致时保持未知。
    internal static int? ReadLimitBreaks(ScreenImage frame, int x, int top)
    {
        var pixels = frame.Bgra;
        Span<int> ink = stackalloc int[91];
        ink.Clear();
        for (var y = top; y < top + 8; y++)
        {
            var left = (y * frame.Width + x - 45) * 4;
            var right = left + (ink.Length - 1) * 4;
            if (pixels[left] < 130 || pixels[left + 2] < 115) return null;
            for (var channel = 0; channel < 3; channel++)
                if (Math.Abs(pixels[left + channel] - pixels[right + channel]) > 14) return null;
            for (var i = 0; i < ink.Length; i++)
            {
                var index = left + i * 4;
                var delta = Math.Max(Math.Abs(pixels[index] - pixels[left]),
                    Math.Max(Math.Abs(pixels[index + 1] - pixels[left + 1]), Math.Abs(pixels[index + 2] - pixels[left + 2])));
                if (delta > 18) ink[i]++;
            }
        }
        var centers = new List<int>(3);
        for (var i = 0; i < ink.Length; i++)
        {
            if (ink[i] < 3) continue;
            var start = i;
            while (i < ink.Length && ink[i] >= 3) i++;
            if (i - start is < 12 or > 22) return null;
            centers.Add((start + i - 1) / 2);
        }
        if (centers.Count > 3) return null;
        for (var n = 0; n < centers.Count; n++)
            if (Math.Abs(centers[n] - (45 + (2 * n + 1 - centers.Count) * 13)) > 4) return null;
        return centers.Count;
    }
}
