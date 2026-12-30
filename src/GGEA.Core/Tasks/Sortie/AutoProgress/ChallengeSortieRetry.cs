using GGEA.App.Automation;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>挑战准备页不显示关卡编号。仅在首次出击后编队和关卡条件始终未变时，允许一次零 AP 补点。</summary>
internal sealed class ChallengeSortieRetry
{
    private readonly ScreenImage _original;
    private readonly ChallengePreparationPage _page;

    private ChallengeSortieRetry(ScreenImage original, ChallengePreparationPage page)
        => (_original, _page) = (original, page);

    internal static ChallengeSortieRetry? Create(ScreenImage? original, CancellationToken ct)
    {
        if (original is null) return null;
        var page = new ChallengePreparationPage();
        return page.Read(original, ct) is null ? null : new(original, page);
    }

    // 忽略滚动作品名、卡片边缘的流光和按钮按压特效。分开检查战力，避免局部数字变化被整页稀释。
    internal bool CanContinue(ScreenImage current, CancellationToken ct)
        => SamePreparation(current) && !_page.ShowsCost(current, ct);

    private bool SamePreparation(ScreenImage current)
    {
        if (current.Width != _original.Width || current.Height != _original.Height ||
            !Unchanged(new(0, 340, 250, 407)) || !Unchanged(new(1570, 125, 290, 45)) ||
            !Unchanged(new(1596, 760, 248, 65), true) || !Unchanged(new(1699, 835, 150, 52), true))
            return false;
        for (var slot = 0; slot < 5; slot++)
            if (!Unchanged(new(350 + slot * 315, 257, 257, 438))) return false;
        return true;

        bool Unchanged(Roi area, bool requireNumbers = false)
        {
            // 数字区加密采样，避免低分辨率下只变动一位数字时被当作缩放噪声。
            var step = requireNumbers ? 2 : 4;
            var limit = area.Width * area.Height / (16 * 100);
            var bright = 0;
            var a = _original.Bgra;
            var b = current.Bgra;
            for (var y = area.Y; y < area.Y + area.Height; y += step)
            for (var x = area.X; x < area.X + area.Width; x += step)
            {
                var i = (y * current.Width + x) * 4;
                if ((Math.Abs(a[i] - b[i]) > 24 || Math.Abs(a[i + 1] - b[i + 1]) > 24 ||
                    Math.Abs(a[i + 2] - b[i + 2]) > 24) && --limit < 0) return false;
                if (requireNumbers && b[i] > 192 && b[i + 1] > 192 && b[i + 2] > 192) bright++;
            }
            return !requireNumbers || bright >= 20;
        }
    }

    // 完全冻结的截图不足以证明游戏已响应。点击坐标只能来自当前帧，不复用最初的位置。
    internal TemplateMatchResult? Locate(ScreenImage current, CancellationToken ct)
        => current.Bgra.AsSpan().SequenceEqual(_original.Bgra) ? null : _page.Read(current, ct);

    // 预检借用设备即将输入前的画面，只能否决旧落点。即使编队未变，AP 区变为扣费或被遮住也须撤销。
    // 这里不要求按钮文字再次出现，不改变上一帧识别出的点击位置。
    internal Task<bool> TryTapAsync(AutomationService automation, string serial, TemplateMatchResult hit,
        long expiresAt, CancellationToken ct)
        => automation.TryTapNavigationAsync(serial, hit.CenterX, hit.CenterY, expiresAt,
            frame => SamePreparation(frame) && ChallengePreparationPage.HasEmptyCostArea(frame, hit), ct);
}
