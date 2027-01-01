using System.IO;
using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.App.Automation;

/// <summary>同帧确认页面身份与返回按钮后沿已知路径退出。每次回主页单独记录，禁止旧页补点或绕圈。</summary>
internal sealed class HomeRecoveryPath(OnnxTextRecognizer? sharedOcr) : IDisposable
{
    internal enum Page { Unit, Upgrade, Develop, Requests, Boss, Hard, Mission, Supply, Story, Events, Stages, ChallengePreparation, ApPreparation, Profile, Generic }
    internal sealed record Exit(Page Page, TemplateMatchResult Button);
    private static readonly Roi Header = new(175, 0, 650, 108);
    private const string Limited = "stage/event/limited_time_event/";
    private static readonly (Page Page, string Key)[] Titles =
    [
        (Page.Unit, UnitInfoTitle.Key), (Page.Upgrade, "upgrade/title_upgrade"),
        (Page.Develop, "develop/title_develop"), (Page.Requests, "base/character_requests/title_character_requests"),
        (Page.Boss, Limited + "boss"), (Page.Hard, Limited + "stage_title"),
        (Page.Mission, Limited + "event_mission_title"), (Page.Supply, Limited + "medal_supply_title"),
        (Page.Story, Limited + "story"), (Page.Events, "stage/event/title_event"), (Page.Stages, "stage/title_stage")
    ];
    private readonly Dictionary<string, TemplateImages?> _templates = new();
    private readonly TemplateMatcher _matcher = new();
    private readonly ProgressTemplateMatcher _headers = new();
    private readonly ChallengePreparationPage _preparation = new();
    private Page? _previous;
    private OnnxTextRecognizer? _ownedOcr;

    public void Dispose()
    {
        _headers.Dispose();
        _ownedOcr?.Dispose();
    }

    internal bool IsApPreparation(ScreenImage screen, CancellationToken ct) => _preparation.IsApPreparation(screen, ct);

    private bool IsProfile(ScreenImage screen, CancellationToken ct) =>
        PlayerProfileRecognizer.IsVisible(screen, sharedOcr ?? (_ownedOcr ??= new()), ct);

    private bool CanLeave(Page current) => (_previous, current) switch
    {
        (null, _) => true,
        (Page.Unit, Page.Upgrade or Page.Develop) => true,
        (Page.Upgrade or Page.Develop, Page.Requests) => true,
        (Page.Boss or Page.Hard or Page.Mission or Page.Supply, Page.Story) => true,
        (Page.Story, Page.Events or Page.Stages) => true,
        (Page.Events, Page.Stages) => true,
        _ => false
    };

    // 只在设备确认已发送后记录路径。撤销过期坐标不会吃掉该页下一次有效的返回机会。
    internal void Sent(Exit exit) => _previous = exit.Page;

    private bool IsUpgradeStage(ScreenImage screen, CancellationToken ct) =>
        Image("stage/upgrade_stage") is { } images && _headers.MatchImages(screen, images, Header, .90, ct) is not null;

    // 首次判断、主页残影排除和输入前复核使用同一规则，导航仍保留 90% 门槛。
    private TemplateMatchResult? MatchTitle(ScreenImage screen, Page page, string key, CancellationToken ct)
    {
        if (Image(key) is not { } images) return null;
        return _headers.MatchImages(screen, images, Header, .90, ct)
            ?? (page == Page.Unit ? UnitInfoTitle.Review(images, screen, .90, ct) : null);
    }

    private bool TitleMatches(ScreenImage screen, Page page, string key, CancellationToken ct) =>
        MatchTitle(screen, page, key, ct) is { } hit &&
        (page is not (Page.Upgrade or Page.Stages) || HomeRecoveryTitles.IsStandalone(screen, hit, ct));

    // 原授权有效时只复查页面身份，返回箭头可以只出现一次。禁止在预检图上改点另一个控件。
    internal bool StillOnPage(Exit exit, ScreenImage screen, CancellationToken ct)
    {
        if (exit.Page == Page.Profile) return IsProfile(screen, ct);
        if (IsUpgradeStage(screen, ct)) return false;
        if (exit.Page == Page.ChallengePreparation) return _preparation.Read(screen, ct) is not null;
        if (exit.Page == Page.ApPreparation) return _preparation.IsApPreparation(screen, ct);
        if (exit.Page == Page.Generic) return true;
        return TitleMatches(screen, exit.Page, Titles.First(entry => entry.Page == exit.Page).Key, ct);
    }

    // 仅当旧授权已过期且确认没有发出输入时使用。新截图上的箭头必须独立覆盖待发落点。
    internal bool HasFreshBackAt(Exit exit, ScreenImage screen, MainScreenDetector detector, CancellationToken ct)
    {
        var arrow = FindArrow(detector.FindBackButton(screen, ct), screen, ct);
        return arrow is not null && arrow.Region.Contains(exit.Button.CenterX, exit.Button.CenterY);
    }

    private TemplateMatchResult? FindArrow(TemplateMatchResult? back, ScreenImage screen, CancellationToken ct)
        => back ?? Image("stage/history_back")?.Match(_matcher, screen, .90, new(0, 0, 225, 112), ct);

    internal Exit? Next(MainScreenButtonDetection observation, bool strict, ScreenImage? homeOrigin, CancellationToken ct)
    {
        if (observation.State != MainScreenButtonState.NotFound || _previous == Page.Profile) return null;
        var back = observation.BackMatch;
        if (observation.Frame?.Screen is { Width: 1920, Height: 1080 } screen)
        {
            var arrow = FindArrow(back, screen, ct);
            if (arrow is null) return null;
            // 强化培育关卡离场时底栏先消失，完整标题的首尾仍能分别命中「强化」与「关卡」。
            if (IsUpgradeStage(screen, ct)) return null;
            // 左上返回落到主页时可能进入玩家资料，允许从这一层单独退出一次。
            if (IsProfile(screen, ct)) return new(Page.Profile, arrow);
            // 从准备页退出后由导航器识别选关页底栏的主画面入口。不再点击残留箭头或猜测下一层。
            if (_previous is Page.Generic or Page.ChallengePreparation or Page.ApPreparation) return null;
            if (_previous is null && homeOrigin is null)
            {
                if (_preparation.Read(screen, ct) is not null) return new(Page.ChallengePreparation, arrow);
                if (_preparation.IsApPreparation(screen, ct)) return new(Page.ApPreparation, arrow);
            }
            foreach (var (page, key) in Titles)
            {
                ct.ThrowIfCancellationRequested();
                if (MatchTitle(screen, page, key, ct) is not { } hit) continue;
                if ((page is Page.Upgrade or Page.Stages) && !HomeRecoveryTitles.IsStandalone(screen, hit, ct)) return null;
                // 点击主画面后看到原页残影只等待。真正新出现的已知子页仍可在首帧退出。
                if (!CanLeave(page) || (homeOrigin is not null && TitleMatches(homeOrigin, page, key, ct))) return null;
                return new(page, arrow);
            }
        }
        // 正常导航仍兼容旧的单次通用返回。异常恢复绝不对未知页面使用它。
        if (strict || _previous.HasValue || back is null) return null;
        return new(Page.Generic, back);
    }

    private TemplateImages? Image(string key)
    {
        if (_templates.TryGetValue(key, out var image)) return image;
        var path = "resources/templates/" + key + ".png";
        return _templates[key] = ConfigService.Resources.TemplateCandidates(path).All(File.Exists)
            ? new TemplateImages(path, includeLowResolution: true) : null;
    }
}
