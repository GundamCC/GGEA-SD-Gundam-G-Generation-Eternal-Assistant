using System.IO;
using GGEA.App.Config;

namespace GGEA.App.Vision;

/// <summary>一次礼物领取或主动恢复内的结果弹窗。只授权关闭当前结果和其后的礼物列表，不授权领取。</summary>
internal sealed class GiftResultDialogRecognizer
{
    private const string TitlePath = "resources/templates/base/character_requests/title_claim_result.png";
    private readonly Lazy<TemplateImages?> _title = new(() => File.Exists(ConfigService.ResolvePath(TitlePath))
        ? new TemplateImages(TitlePath, includeLowResolution: true) : null);
    private readonly StageEntryButtonRecognizer _buttons = new();
    private readonly TemplateMatcher _matcher = new();
    private bool _identified;
    private bool _okSent;
    private bool _closeSent;

    internal sealed record Observation(TemplateMatchResult? Button, bool IsList = false);

    /// <summary>标题与角色要求共用。还须看到居中说明和首行礼物明细，避免按通用 OK 关闭其他弹窗。</summary>
    internal Observation? Observe(ScreenImage screen, string okPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!HasGiftRows(screen))
        {
            _identified = false;
            return null;
        }
        // 按钮可能晚于标题出现；仅在说明和明细布局仍在时允许沿用本次身份，按钮必须重新定位。
        if (!_identified && _title.Value?.MatchesTitle(screen, new(823, 29, 275, 122), .90, ct) != true)
            return null;
        _identified = true;
        if (_okSent || !File.Exists(okPath)) return new(null);
        var area = new Roi(740, 900, 440, 180);
        // 领取结果使用略小的通用按钮。与故事奖励一样，在同一位置核对文字和外框。
        var ok = _buttons.Match(screen, okPath, area, RecognitionRegions.BottomButtonThreshold, ct, templateScale: .98)
            ?? _buttons.Match(screen, okPath, area, RecognitionRegions.BottomButtonThreshold, ct);
        if (ok is null || !StageEntryButtonRecognizer.HasEnabledBlueFill(screen, ok)) return new(null);
        _okSent = true;
        return new(ok);
    }

    /// <summary>主动恢复关闭结果后，只有礼物页实际出现「关闭」和「全部领取」的成对底栏才允许退出。</summary>
    internal Observation? ObserveRecovery(ScreenImage screen, CancellationToken ct)
    {
        var result = Observe(screen, ConfigService.ResolvePath("resources/templates/dialog/button_ok.png"), ct);
        if (result is not null || !_okSent || screen.Width != 1920 || screen.Height != 1080) return result;
        var close = Match("common/close", new(550, 900, 420, 180));
        if (close is null) return null;
        var collectArea = new Roi(940, 900, 420, 180);
        if (Match("gift/button_collect_all_disabled", collectArea) is null &&
            Match("gift/button_collect_all", collectArea) is null) return null;
        if (_closeSent) return new(null, IsList: true);
        _closeSent = true;
        return new(close, IsList: true);

        TemplateMatchResult? Match(string name, Roi area)
        {
            var path = ConfigService.ResolvePath($"resources/templates/{name}.png");
            return File.Exists(path) ? new TemplateImages(path).Match(_matcher, screen,
                RecognitionRegions.BottomButtonThreshold, area, ct) : null;
        }
    }

    // 「已领取以下礼物」的深色字、首行左侧物品图和浅色明细栏。只看布局，不绑定图标、名称或具体数量。
    private static bool HasGiftRows(ScreenImage screen)
    {
        if (screen.Width != 1920 || screen.Height != 1080) return false;
        return Count(840, 151, 240, 60, dark: true) >= 150 &&
            Count(515, 275, 125, 118, dark: true) >= 100 && Count(650, 270, 690, 120, dark: false) >= 3000;

        int Count(int left, int top, int width, int height, bool dark)
        {
            var count = 0;
            for (var y = top; y < top + height; y += 4)
            for (var x = left; x < left + width; x += 2)
            {
                var i = (y * screen.Width + x) * 4;
                var green = screen.Bgra[i + 1];
                if (dark ? green < 135 : green > 216) count++;
            }
            return count;
        }
    }
}
