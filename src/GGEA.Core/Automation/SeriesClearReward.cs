using GGEA.App.Vision;

namespace GGEA.App.Automation;

/// <summary>一次选关观察或主动回主页期间的系列通关奖励。首次输入可能被入场动画吞掉，
/// 只有新帧仍显示完整标题和继续提示时，才能在全局冷却结束后补一次。</summary>
internal sealed class SeriesClearReward
{
    private static readonly Roi Title = new(652, 100, 616, 116);
    private int _sent;
    private bool _awaitingDismissal;

    internal static bool HasTitle(ScreenImage screen, OnnxTextRecognizer ocr, CancellationToken ct)
    {
        if (screen.Width != 1920 || screen.Height != 1080) return false;
        var mask = OnnxTextRecognizer.CreateWhiteMask(screen, Title, ct);
        // 大号白色标题占据约四成区域。先滤掉普通选关页，避免每次主页观察都运行模型。
        if (mask.AsSpan().Count((byte)255) < Title.Width * Title.Height / 6) return false;
        var text = ocr.Recognize(mask, Title.Width, new(0, 0, Title.Width, Title.Height), ct);
        return text.Confidence >= OnnxTapToNextRecognizer.AverageThreshold &&
            (text.MinimumContentConfidence ?? text.MinimumConfidence) >= OnnxTapToNextRecognizer.LetterThreshold &&
            string.Equals(text.Text.Replace(" ", ""), "SERIESCLEAR", StringComparison.OrdinalIgnoreCase);
    }

    // 标题仍在而提示闪烁、位置异常或额度用尽时，继续遮挡底层选关和导航入口。
    internal async Task<GlobalScreenResult> HandleAsync(string serial, ScreenImage screen,
        GlobalScreenHandler screens, CancellationToken ct,
        Func<ScreenImage, CancellationToken, Task>? checkFailure = null)
    {
        var title = await Task.Run(() => HasTitle(screen, screens.TextOcr, ct), ct);
        if (!title && !_awaitingDismissal) return GlobalScreenResult.None;
        if (title && checkFailure is not null) await checkFailure(screen, ct);
        if (title && _sent >= 2) return GlobalScreenResult.Blocked;
        var prompt = await Task.Run(() => screens.TapToNext.RecognizeFullText(screen, ct), ct);
        if (prompt is not { CenterX: >= 935 and <= 985, CenterY: >= 940 and <= 975 })
        {
            if (title) return GlobalScreenResult.Blocked;
            _awaitingDismissal = false;
            return GlobalScreenResult.None;
        }
        // 标题可能先淡出。残留的同位置提示不能退回通用入口，绕过补点限制。
        if (!title) return GlobalScreenResult.Blocked;
        var result = await screens.SendTapToNextAsync(serial, prompt, ct);
        if (result == GlobalScreenResult.ActionSent)
        {
            _sent++;
            _awaitingDismissal = true;
        }
        return result;
    }
}
