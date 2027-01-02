using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.App.Automation;

/// <summary>仅属于一次登录或任务入口。普通公告看标题，活动宣传页看左右按钮，二者都只点当帧的关闭。</summary>
internal sealed class AnnouncementSequence(AutomationService automation, TemplateImages title,
    TemplateImages close, int waitMs)
{
    private const string MovePath = "resources/templates/base/character_requests/source_move.png";
    private const double TitleThreshold = .85;
    private const double ButtonThreshold = RecognitionRegions.BottomButtonThreshold;
    private readonly TemplateMatcher _matcher = new();
    private readonly Lazy<TemplateImages?> _move = new(() => File.Exists(ConfigService.ResolvePath(MovePath))
        ? new TemplateImages(MovePath) : null);
    private readonly List<(bool Promotion, byte[] Content)> _sent = [];
    private long _titleUntil;
    private long _observeUntil;

    // 关闭后可能先露出主页，网络加载结束才弹出下一张。观察期内照常识别，不占用额外导航预算。
    internal bool WaitingForNext => automation.ActiveTickCount < _observeUntil;

    internal void BeginLogin() => _observeUntil = automation.ActiveTickCount + Math.Max(0, waitMs);

    /// <summary>只使用调用方刚取得的画面。旧弹窗残帧阻止底层导航，但不重复点同一个关闭。</summary>
    internal async Task<GlobalScreenResult> HandleAsync(string serial, ScreenImage screen, bool login, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (screen.Width != 1920 || screen.Height != 1080) return GlobalScreenResult.None;
        var (button, promotion, blocked) = await Task.Run(() => Locate(screen, login, ct), ct);
        if (button is null) return blocked ? GlobalScreenResult.Blocked : GlobalScreenResult.None;
        var content = SampleContent(screen);
        if (_sent.Any(previous => previous.Promotion == promotion && SameContent(previous.Content, content)))
            return GlobalScreenResult.Blocked;

        ct.ThrowIfCancellationRequested();
        // 设备核对显示屏时广告可能已自行切走。只用正文撤销旧页点击，不要求按钮在预检帧再次可见。
        if (promotion)
        {
            if (!await automation.TryTapNavigationAsync(serial, button.CenterX, button.CenterY, long.MaxValue,
                current => current.Width == 1920 && current.Height == 1080 && SameContent(content, SampleContent(current)), ct))
                return GlobalScreenResult.Blocked;
        }
        else await automation.TapAsync(serial, button.CenterX, button.CenterY, ct);
        _sent.Add((promotion, content));
        _titleUntil = 0;
        _observeUntil = automation.ActiveTickCount + Math.Max(0, waitMs);
        automation.Log.Info(promotion
            ? L.Format($"已点击活动宣传页左侧「关闭」（{button.CenterX},{button.CenterY}），继续检查后续公告。")
            : L.Format($"检测到公告关闭按钮，已点击（{button.CenterX},{button.CenterY}）"));
        return GlobalScreenResult.ActionSent;
    }

    private (TemplateMatchResult? Button, bool Promotion, bool Blocked) Locate(ScreenImage frame, bool login, CancellationToken ct)
    {
        // 宣传图可能碰巧命中普通公告标题。左侧的关闭永远不能仅由标题授权，右侧也永远不作为点击候选。
        var left = close.Match(image =>
        {
            var match = _matcher.Match(frame.Bgra, frame.Width, frame.Height, image.Bgra, image.Width, image.Height,
                ButtonThreshold, SeriesCompleteOffer.CloseArea, ct: ct);
            if (match is null || Math.Abs(match.CenterX - 772) > 35 || Math.Abs(match.CenterY - 994) > 30) return null;
            // 避免同款灰色「取消」的边框抬高整图分，必须在同一候选上认出「关闭」字形。
            return image.Width == 363 && image.Height == 122 &&
                MatchesLabel(frame, match.CenterX, match.CenterY, image, new(145, 42, 72, 38)) ? match : null;
        }, ct);
        if (left is not null)
        {
            _titleUntil = 0;
            return (MatchesMove(frame, left, ct) ? left : null, true, true);
        }

        // 浅色横幅的灰度可能与公告底色相近，必须在同一位置看到标题笔画才允许等待中央按钮。
        var header = title.Match(image =>
        {
            var match = _matcher.Match(frame.Bgra, frame.Width, frame.Height, image.Bgra, image.Width, image.Height,
                TitleThreshold, new(860, 0, 200, 128), ct: ct);
            return match is null ? null : new AlphaMaskedTemplateMatcher(image).Match(frame, match.Region, TitleThreshold, ct);
        }, ct);
        var now = automation.ActiveTickCount;
        if (header is null && (!login || now >= _titleUntil)) return (null, false, false);
        // 登录时标题和中央按钮可能分步淡入。此许可只在本次登录阶段有效，不能用于活动广告。
        if (login && header is not null && _titleUntil == 0) _titleUntil = now + Math.Max(0, waitMs);
        var middle = close.Match(_matcher, frame, ButtonThreshold, new(700, 880, 520, 200), ct);
        return (middle, false, true);
    }

    /// <summary>复用获取途径的「移动」原字形。两处按钮的外框和亮度不同，只比较文字结构，并核对蓝色底。</summary>
    private bool MatchesMove(ScreenImage frame, TemplateMatchResult left, CancellationToken ct)
    {
        if (_move.Value is not { } move) return false;
        var x = left.CenterX + 376;
        var y = left.CenterY;
        if (!StageEntryButtonRecognizer.HasEnabledBlueFill(frame, new(new(x - 130, y - 35, 260, 70), 1))) return false;
        foreach (var image in move.Candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (image.Width != 264 || image.Height != 82) continue;
            if (MatchesLabel(frame, x, y, image, new(94, 20, 72, 38))) return true;
        }
        return false;
    }

    private static bool MatchesLabel(ScreenImage frame, int x, int y, ScreenImage image, Rect text)
    {
        using var pixels = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Bgra);
        using var area = pixels[new Rect(x - 54, y - 30, 108, 60)];
        using var actual = area.CvtColor(ColorConversionCodes.BGRA2GRAY);
        using var source = Mat.FromPixelData(image.Height, image.Width, MatType.CV_8UC4, image.Bgra);
        using var label = source[text];
        using var expected = label.CvtColor(ColorConversionCodes.BGRA2GRAY);
        using var scores = actual.MatchTemplate(expected, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double peak);
        return double.IsFinite(peak) && peak >= ButtonThreshold;
    }

    // 只记录正文的小样，不保留整帧。忽略按钮扫光和少量粒子，允许另一张宣传图在同一坐标立即关闭。
    private static byte[] SampleContent(ScreenImage frame)
    {
        var result = new byte[32 * 16 * 3];
        int i = 0;
        for (int y = 120; y < 888; y += 48)
        for (int x = 192; x < 1728; x += 48)
        {
            int start = (y * frame.Width + x) * 4;
            for (int c = 0; c < 3; c++) result[i++] = frame.Bgra[start + c];
        }
        return result;
    }

    private static bool SameContent(byte[] previous, byte[] current)
    {
        int changed = 0;
        for (int i = 0; i < current.Length; i++)
            if (Math.Abs(previous[i] - current[i]) > 40 && ++changed > current.Length / 10) return false;
        return true;
    }
}
