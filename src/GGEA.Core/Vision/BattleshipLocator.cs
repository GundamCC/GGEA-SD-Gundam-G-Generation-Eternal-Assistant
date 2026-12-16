using GGEA.App.Automation;
using System.IO;
using GGEA.App.Config;
using GGEA.App.Device;
using GGEA.App.Logging;

namespace GGEA.App.Vision;

/// <summary>
/// 在可拖动的个人基地地图上定位战舰巡航与角色要求入口。
/// </summary>
public sealed class BattleshipLocator
{
    private readonly IAdbService _adb;
    private readonly TemplateMatcher _matcher;
    private readonly IGgeaLog _log;

    public BattleshipLocator(IAdbService adb, TemplateMatcher matcher, IGgeaLog log)
    {
        _adb = adb;
        _matcher = matcher;
        _log = log;
    }

    /// <summary>对当前截图执行一次战舰区域匹配。</summary>
    public async Task<TemplateMatchResult?> FindAsync(
        string serial,
        string templatePath,
        string? maskPath,
        double threshold,
        CancellationToken ct)
    {
        var png = await _adb.ScreenshotAsync(serial, ct);
        var screen = ImageCodec.DecodePng(png);
        return TemplateFallback.Match(templatePath, path =>
        {
            var template = ImageCodec.DecodePng(File.ReadAllBytes(path));
            var mask = string.IsNullOrWhiteSpace(maskPath) ? null :
                ToMask(ImageCodec.DecodePng(File.ReadAllBytes(ConfigService.Resources.ResolveTemplateCompanion(path, maskPath))));
            return _matcher.Match(screen.Bgra, screen.Width, screen.Height, template.Bgra,
                template.Width, template.Height, threshold, mask: mask, ct: ct);
        }, ct);
    }

    /// <summary>
    /// 查找战舰区域；未找到时逐圈扩大个人基地搜索范围，最多 maxDrags 次。
    /// </summary>
    public Task<TemplateMatchResult?> FindWithPanAsync(
        string serial,
        string templatePath,
        string? maskPath,
        int maxDrags = 16,
        int dragDurationMs = 700,
        double threshold = 0.85,
        CancellationToken ct = default, bool preferWest = false, ScreenImage? initial = null)
        => FindButtonWithPanAsync(serial, "战舰区域", templatePath, maskPath, maxDrags, dragDurationMs, threshold, ct,
            preferWest ? 1000 : 0, initial);

    /// <summary>从个人基地当前视野查找角色要求文字按钮；未适配的游戏语言直接返回。</summary>
    public Task<TemplateMatchResult?> FindCharacterRequestsWithPanAsync(
        string serial, int maxDrags = 16, int dragDurationMs = 700,
        double threshold = 0.85, CancellationToken ct = default, bool fromHarvest = false, ScreenImage? initial = null)
    {
        ct.ThrowIfCancellationRequested();
        const string template = "resources/templates/base/character_requests/character_requests.png";
        if (!File.Exists(ConfigService.ResolvePath(template)))
        {
            _log.Warn("当前游戏语言缺少角色要求按钮素材");
            return Task.FromResult<TemplateMatchResult?>(null);
        }
        return FindButtonWithPanAsync(serial, "角色要求", template, null,
            maxDrags, dragDurationMs, threshold, ct, fromHarvest ? -1000 : 0, initial);
    }

    private async Task<TemplateMatchResult?> FindButtonWithPanAsync(
        string serial, string buttonName, string templatePath, string? maskPath,
        int maxDrags, int dragDurationMs, double threshold, CancellationToken ct, int firstDragX, ScreenImage? initial)
    {
        using var matcher = new ProgressTemplateMatcher();
        ScreenImage? lastFrame = null;
        int observations = 0;
        async Task<TemplateMatchResult?> Observe()
        {
            // 地图标题确认帧可能也是入口唯一可见的一帧。拖动或再次观察都必须取新图。
            var frame = initial ?? ImageCodec.DecodePng(await _adb.ScreenshotAsync(serial, ct));
            initial = null;
            observations++;
            lastFrame = frame;
            return matcher.Match(frame, templatePath, new(0, 0, frame.Width, frame.Height), threshold, ct, maskPath);
        }
        // 每两次转向扩大一格，避免相反的手势来回抵消、反复检查原视野。
        (int X, int Y)[] directions = [(-700, 0), (0, -500), (700, 0), (0, 500)];
        int direction = 0, legLength = 1, legProgress = 0;

        for (var attempt = 0; attempt <= maxDrags; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            // 每个视野先原地等遮挡移开。最后一个视野留足动画时间。
            int timeout = attempt == maxDrags ? GameTiming.RecognitionTimeoutMs : GameTiming.RecognitionIntervalMs;
            var match = await StableObservation.FirstAsync(Observe, timeout, ct);
            if (match is not null)
            {
                _log.Info($"找到{buttonName}: ({match.CenterX},{match.CenterY})");
                return match;
            }

            if (attempt == maxDrags)
            {
                break;
            }

            // 角色在舰坞右侧。角色回舰坞时手指右拖，后续扩大搜索也要镜像水平方向。
            var (dx, dy) = directions[direction % directions.Length];
            if (firstDragX > 0) dx = -dx;
            if (attempt == 0 && firstDragX != 0) dx = firstDragX;
            if (++legProgress == legLength)
            {
                legProgress = 0;
                if (++direction % 2 == 0) legLength++;
            }
            var sx = 960 - dx / 2;
            var sy = 540 - dy / 2;
            var ex = 960 + dx / 2;
            var ey = 540 + dy / 2;
            _log.Info($"未找到{buttonName}，拖动画面 ({attempt + 1}/{maxDrags})…");
            await _adb.DragAsync(serial, sx, sy, ex, ey, dragDurationMs, ct);
            await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
        }

        _log.Warn($"基地定位超时：{buttonName}，已拖动 {maxDrags} 次，观察 {observations} 帧；素材 {Path.GetFileName(templatePath)}，阈值 {threshold:F2}");
        if (lastFrame is not null)
        {
            var evidence = new RecognitionEvidence(Path.Combine(ConfigService.UserDirectory, "logs", "recognition"), _log);
            await evidence.SaveContextAsync("base-locator", serial, lastFrame,
                new { buttonName, template = Path.GetFileName(templatePath), threshold, maxDrags, observations });
        }
        return null;
    }

    /// <summary>将遮罩图像转为参与标记数组：白色（R&gt;128）有效，黑色屏蔽。</summary>
    private static byte[] ToMask(ScreenImage image)
    {
        var mask = new byte[image.Width * image.Height];
        for (var i = 0; i < mask.Length; i++)
        {
            mask[i] = image.Bgra[i * 4 + 2] > 128 ? (byte)255 : (byte)0;
        }

        return mask;
    }
}
