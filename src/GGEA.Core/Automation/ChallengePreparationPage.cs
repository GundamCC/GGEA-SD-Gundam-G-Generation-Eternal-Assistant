using System.IO;
using GGEA.App.Config;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.App.Automation;

/// <summary>只观察挑战出击准备页。能否补点还须由出击流程独立核实本关 AP 和操作历史。</summary>
internal sealed class ChallengePreparationPage
{
    private readonly TemplateMatcher _matcher = new();
    private readonly Lazy<TemplateImages?> _sortie = Button("button_sortie");
    private readonly Lazy<TemplateImages?> _paid = Button("sortie");
    private readonly Lazy<TemplateImages?> _formation = Button("button_auto-form");

    // 普通回主页也会经过此处。按需加载并缓存缺失结果，不要求非挑战任务拥有专用素材。
    private static Lazy<TemplateImages?> Button(string name) => new(() =>
    {
        var path = $"resources/templates/stage/sortie/{name}.png";
        return ConfigService.Resources.TemplateCandidates(path).All(File.Exists) ? new TemplateImages(path) : null;
    });

    private static readonly Roi SortieArea = new(1476, 908, 398, 164);

    // 明确出现消耗 AP 的两行字形时撤销本轮补点。仅有按压光效不会被当作消耗提示。
    internal bool ShowsCost(ScreenImage frame, CancellationToken ct)
        => Match(frame, _paid.Value, SortieArea, ct) is not null;

    internal TemplateMatchResult? Read(ScreenImage frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frame is not { Width: 1920, Height: 1080 }) return null;
        var sortie = Match(frame, _sortie.Value, SortieArea, ct);
        if (sortie is null || !HasEmptyCostArea(frame, sortie)) return null;
        var formation = Match(frame, _formation.Value, new(1132, 954, 288, 113), ct);
        return formation is not null && StageEntryButtonRecognizer.HasEnabledBlueFill(frame, formation) ? sortie : null;
    }

    private TemplateMatchResult? Match(ScreenImage frame, TemplateImages? images, Roi area, CancellationToken ct)
        => images?.Match(template =>
        {
            if (template.Width < 80 || template.Height < 40) return null;
            var hit = _matcher.Match(frame.Bgra, frame.Width, frame.Height, template.Bgra,
                template.Width, template.Height, .90, area, ct: ct);
            return hit is not null && HasBrightLabel(frame, hit, template) ? hit : null;
        }, ct);

    private static bool HasBrightLabel(ScreenImage frame, TemplateMatchResult hit, ScreenImage template)
    {
        // 按钮外框与底色高度相似，必须在原位置读到居中的文字。相关性不随变暗降低，独立排除遮罩。
        var white = 0;
        for (var y = hit.CenterY - 20; y < hit.CenterY + 20; y++)
        for (var x = hit.CenterX - 40; x < hit.CenterX + 40; x++)
        {
            var i = (y * frame.Width + x) * 4;
            if (frame.Bgra[i] >= 220 && frame.Bgra[i + 1] >= 220 && frame.Bgra[i + 2] >= 220) white++;
        }
        if (white < 150) return false;
        using var source = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Bgra);
        using var reference = Mat.FromPixelData(template.Height, template.Width, MatType.CV_8UC4, template.Bgra);
        using var actual = source[new Rect(hit.CenterX - 40, hit.CenterY - 20, 80, 40)];
        using var label = reference[new Rect(template.Width / 2 - 40, template.Height / 2 - 20, 80, 40)];
        using var gray = actual.CvtColor(ColorConversionCodes.BGRA2GRAY);
        using var expected = label.CvtColor(ColorConversionCodes.BGRA2GRAY);
        return TemplateMatcher.MatchesFixedTexture(gray, expected, .90);
    }

    internal static bool HasEmptyCostArea(ScreenImage frame, TemplateMatchResult hit)
    {
        // 普通出击在文字下方有 AP 图标。挑战的对应区域只有明亮橙色底纹，点击光效也要等其消失。
        var orange = 0;
        for (var y = hit.CenterY + 4; y < hit.CenterY + 45; y++)
        for (var x = hit.CenterX - 85; x < hit.CenterX - 40; x++)
        {
            var i = (y * frame.Width + x) * 4;
            if (frame.Bgra[i] < 128 && frame.Bgra[i + 1] >= 70 && frame.Bgra[i + 2] >= 205) orange++;
        }
        return orange >= 41 * 45 * .95;
    }
}
