using System.IO;
using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.App.Automation;

/// <summary>只在页面标题与返回按钮同时可见时沿已知父页退出。每次回主页单独记录，禁止旧页补点或绕圈。</summary>
internal sealed class HomeRecoveryPath
{
    private enum Page { Unit, Upgrade, Develop, Requests, Boss, Hard, Mission, Supply, Story, Events, Stages }
    private const string Limited = "stage/event/limited_time_event/";
    private static readonly (Page Page, string Key)[] Titles =
    [
        (Page.Unit, "upgrade/title_unit_info"), (Page.Upgrade, "upgrade/title_upgrade"),
        (Page.Develop, "develop/title_develop"), (Page.Requests, "base/character_requests/title_character_requests"),
        (Page.Boss, Limited + "boss"), (Page.Hard, Limited + "stage_title"),
        (Page.Mission, Limited + "event_mission_title"), (Page.Supply, Limited + "medal_supply_title"),
        (Page.Story, Limited + "story"), (Page.Events, "stage/event/title_event"), (Page.Stages, "stage/title_stage")
    ];
    private readonly Dictionary<string, TemplateImages?> _templates = new();
    private readonly TemplateMatcher _matcher = new();
    private Page? _previous;
    private bool _genericUsed;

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

    internal TemplateMatchResult? Next(MainScreenButtonDetection observation, bool strict, CancellationToken ct)
    {
        if (_genericUsed || observation.State != MainScreenButtonState.NotFound) return null;
        var back = observation.BackMatch;
        if (observation.Frame?.Screen is { Width: 1920, Height: 1080 } screen)
        {
            var arrow = back ?? Image("stage/history_back")?.Match(_matcher, screen, .90, new(0, 0, 225, 112), ct);
            if (arrow is null) return null;
            foreach (var (page, key) in Titles)
            {
                ct.ThrowIfCancellationRequested();
                if (Image(key)?.Match(_matcher, screen, .90, new(175, 0, 650, 108), ct) is null) continue;
                if (!CanLeave(page)) return null;
                _previous = page;
                return arrow;
            }
        }
        // 正常导航仍兼容旧的单次通用返回。异常恢复绝不对未知页面使用它。
        if (strict || _previous.HasValue || back is null) return null;
        _genericUsed = true;
        return back;
    }

    private TemplateImages? Image(string key)
    {
        if (_templates.TryGetValue(key, out var image)) return image;
        var path = "resources/templates/" + key + ".png";
        return _templates[key] = ConfigService.Resources.TemplateCandidates(path).All(File.Exists)
            ? new TemplateImages(path, includeLowResolution: true) : null;
    }
}
