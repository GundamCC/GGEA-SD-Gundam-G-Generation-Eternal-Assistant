using System.IO;
using GGEA.App.Config;

namespace GGEA.App.Vision;

/// <summary>角色通讯覆盖在可见的基地底栏上。每次承接、结算或恢复独立持有，旧台词不能授权第二次略过。</summary>
internal sealed class CharacterRequestDialogue
{
    private const string Root = "resources/templates/base/character_requests/dialog_";
    private readonly TemplateMatcher _matcher = new();
    private readonly Lazy<TemplateImages?> _camera = Load("com_frame");
    private readonly Lazy<TemplateImages?> _corner = Load("panel_corner");
    private readonly Lazy<TemplateImages?> _skip = Load("skip");
    private bool _identified;
    internal bool SkipIssued { get; private set; }

    private static Lazy<TemplateImages?> Load(string name) => new(() =>
    {
        var path = Root + name + ".png";
        return File.Exists(ConfigService.ResolvePath(path)) ? new TemplateImages(path, includeLowResolution: true) : null;
    });

    // null 表示不在通讯页。已确认遮罩但按钮未出现或已点击时，只等待新画面。
    internal sealed record Observation(Roi? Skip);

    internal Observation? Observe(ScreenImage screen, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (screen.Width != 1920 || screen.Height != 1080 || _camera.Value is not { } camera) return null;
        const double threshold = RecognitionRegions.MaximumButtonThreshold;
        var header = camera.Match(_matcher, screen, threshold, new(240, 120, 186, 103), ct);
        if (!_identified && header is null) return null;
        // 大通讯框左下角与详情页的小立绘框不重合。已认出通讯后允许 CAM 暂时消失。
        var corner = _corner.Value?.Match(_matcher, screen, threshold, new(230, 868, 74, 88), ct);
        if (corner is null && (!_identified || header is null)) return null;
        _identified = true;
        if (SkipIssued) return new(Skip: null);
        var skip = _skip.Value?.Match(_matcher, screen, threshold, new(1620, 12, 300, 110), ct);
        SkipIssued = skip is not null;
        return new(skip?.Region);
    }
}
