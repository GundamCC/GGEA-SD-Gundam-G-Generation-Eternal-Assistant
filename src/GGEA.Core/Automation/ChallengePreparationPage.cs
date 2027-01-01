using System.IO;
using GGEA.App.Config;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.App.Automation;

/// <summary>区分零 AP 挑战准备页和带 AP 的出击准备页。只有挑战流程可取得零 AP 的出击坐标。</summary>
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

    // 异常退出与出击是不同权限。确认带 AP 的页面只返回身份，绝不借此重发出击。
    internal bool IsApPreparation(ScreenImage frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return frame is { Width: 1920, Height: 1080 } &&
            Match(frame, _paid.Value, SortieArea, ct, requireAp: true) is not null && HasFormation(frame, ct);
    }

    internal TemplateMatchResult? Read(ScreenImage frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frame is not { Width: 1920, Height: 1080 }) return null;
        var sortie = Match(frame, _sortie.Value, SortieArea, ct);
        if (sortie is null || !HasEmptyCostArea(frame, sortie)) return null;
        return HasFormation(frame, ct) ? sortie : null;
    }

    private bool HasFormation(ScreenImage frame, CancellationToken ct)
        => Match(frame, _formation.Value, new(1132, 954, 288, 113), ct) is { } formation &&
            StageEntryButtonRecognizer.HasEnabledBlueFill(frame, formation);

    private TemplateMatchResult? Match(ScreenImage frame, TemplateImages? images, Roi area, CancellationToken ct,
        bool requireAp = false)
        => images?.Match(template => MatchButton(_matcher, frame, template, area, requireAp, ct), ct);

    // 编制预检已确认准备页。实际发送只认配置的按钮和本关消耗类型，无需再次等待标题或自动编制按钮。
    internal static TemplateMatchResult? LocateForSend(TemplateMatcher matcher, ScreenImage frame,
        ScreenImage template, bool challenge, CancellationToken ct)
    {
        var hit = MatchButton(matcher, frame, template, SortieArea, !challenge, ct);
        return hit is not null && CanSendAt(frame, hit, challenge) ? hit : null;
    }

    private static TemplateMatchResult? MatchButton(TemplateMatcher matcher, ScreenImage frame,
        ScreenImage template, Roi area, bool requireAp, CancellationToken ct)
    {
        if (template.Width < 80 || template.Height < 40) return null;
        var hit = matcher.Match(frame.Bgra, frame.Width, frame.Height, template.Bgra,
            template.Width, template.Height, .90, area, ct: ct);
        if (hit is null) return null;
        // 两行按钮的出击文字在中心上方，左下角复核 AP 图标，避开右侧会随活动变化的消耗数。
        if (requireAp && (template.Width < 166 || template.Height < 88 ||
            !MatchesPatch(frame, hit, template, new Rect(template.Width / 2 - 83, template.Height / 2 - 6, 44, 50))))
            return null;
        return HasBrightLabel(frame, hit, template, requireAp ? -20 : 0) ? hit : null;
    }

    // 设备预检帧只否决变暗、按压蓝光或消耗栏变化。取文字下方的橙底，不复读流光中的出击字形。
    internal static bool CanSendAt(ScreenImage frame, TemplateMatchResult hit, bool challenge)
    {
        if (frame is not { Width: 1920, Height: 1080 } ||
            hit.CenterX < 85 || hit.CenterX + 35 > frame.Width ||
            hit.CenterY < 0 || hit.CenterY + 45 > frame.Height) return false;
        if (challenge) return HasEmptyCostArea(frame, hit);

        var orange = 0;
        var cyan = 0;
        for (var y = hit.CenterY + 7; y < hit.CenterY + 33; y++)
        for (var x = hit.CenterX - 74; x < hit.CenterX + 35; x++)
        {
            var i = (y * frame.Width + x) * 4;
            var b = frame.Bgra[i];
            var g = frame.Bgra[i + 1];
            var r = frame.Bgra[i + 2];
            if (x < hit.CenterX - 51 && b > 135 && g > 135 && b > r + 45) cyan++;
            if (x >= hit.CenterX - 35 && r > 195 && g > 68 && r > b + 90) orange++;
        }
        return orange >= 70 * 26 * .8 && cyan >= 23 * 26 * .2;
    }

    private static bool HasBrightLabel(ScreenImage frame, TemplateMatchResult hit, ScreenImage template, int offsetY)
    {
        // 按钮外框与底色高度相似，必须在原位置读到居中的文字。相关性不随变暗降低，独立排除遮罩。
        var white = 0;
        for (var y = hit.CenterY + offsetY - 20; y < hit.CenterY + offsetY + 20; y++)
        for (var x = hit.CenterX - 40; x < hit.CenterX + 40; x++)
        {
            var i = (y * frame.Width + x) * 4;
            if (frame.Bgra[i] >= 220 && frame.Bgra[i + 1] >= 220 && frame.Bgra[i + 2] >= 220) white++;
        }
        return white >= 150 && MatchesPatch(frame, hit, template,
            new Rect(template.Width / 2 - 40, template.Height / 2 + offsetY - 20, 80, 40));
    }

    private static bool MatchesPatch(ScreenImage frame, TemplateMatchResult hit, ScreenImage template, Rect patch)
    {
        using var source = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Bgra);
        using var reference = Mat.FromPixelData(template.Height, template.Width, MatType.CV_8UC4, template.Bgra);
        using var actual = source[new Rect(hit.X + patch.X, hit.Y + patch.Y, patch.Width, patch.Height)];
        using var label = reference[patch];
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
