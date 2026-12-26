using System.IO;
using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>每次挑战出击独立持有。隐藏战倒计时结束会自动参战，可能导致已全灭常规敌军的队伍败退。</summary>
internal sealed class ChallengeHiddenBattle
{
    private readonly TemplateImages _prompt;
    private readonly TemplateImages _decline;
    private bool _sent;

    internal ChallengeHiddenBattle(string prompt, string decline)
    {
        _prompt = new(prompt);
        _decline = new(decline);
    }

    // 勾选时由游戏在倒计时结束后参战。仅在主线挑战取消勾选且有对应语言素材时才尝试拒绝。
    internal static ChallengeHiddenBattle? CreateForSkip(bool challenge, bool participate)
    {
        if (!challenge || participate) return null;
        var prompt = ConfigService.ResolvePath("resources/templates/stage/sortie/hidden_prompt.png");
        var decline = ConfigService.ResolvePath("resources/templates/stage/sortie/hidden_decline.png");
        return File.Exists(prompt) && File.Exists(decline) ? new(prompt, decline) : null;
    }

    internal TemplateMatchResult? TakeDecline(TemplateMatcher matcher, ScreenImage frame, CancellationToken ct)
    {
        if (_sent || frame.Width != 1920 || frame.Height != 1080 ||
            !_prompt.MatchesTitle(frame, new Roi(845, 733, 435, 86), .90, ct)) return null;
        var button = _decline.Match(image => WorkLogoVision.MatchControlTemplate(matcher, frame, image,
            new Roi(643, 917, 246, 140), .90, false, ct), ct);
        if (button is not null) _sent = true;
        return button;
    }
}
