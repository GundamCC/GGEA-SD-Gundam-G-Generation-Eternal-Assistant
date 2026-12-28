using GGEA.App.Vision;

namespace GGEA.App.Automation;

/// <summary>回主页时，短标题需要独立成行，不能用长标题的一部分授权返回。</summary>
internal static class HomeRecoveryTitles
{
    internal static bool IsStandalone(ScreenImage frame, TemplateMatchResult match, CancellationToken ct = default)
    {
        // 有返回箭头的页面在 x≈218 起排。「强化培育关卡」末尾的「关卡」从 x≈483 开始。
        if (match.X > 260) return false;

        // 首部「强化」也能单独高分命中。只看紧邻的半个字宽，避开上下装饰和右侧信息按钮。
        // 要求白色笔画跨越足够多行，零散亮点和短横线不算续字。
        var next = new Roi(match.X + match.Width + 2, match.Y + 8, 40, match.Height - 16);
        var ink = OnnxTextRecognizer.CreateWhiteMask(frame, next, ct);
        var rows = 0;
        for (var y = 0; y < next.Height; y++)
            if (ink.AsSpan(y * next.Width, next.Width).Count((byte)255) >= 4) rows++;
        return rows < next.Height / 2;
    }
}
