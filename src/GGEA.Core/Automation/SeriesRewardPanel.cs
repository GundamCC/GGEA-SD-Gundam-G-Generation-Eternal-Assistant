using GGEA.App.Vision;

namespace GGEA.App.Automation;

/// <summary>主动回主页时只允许关闭获得系列初始部队的奖励横幅，普通演出提示不能授权点击。</summary>
internal static class SeriesRewardPanel
{
    // 只在两侧都有蓝色竖框时才读取等级，不让每次主页观察都运行文字模型。
    internal static bool HasEdges(ScreenImage screen)
    {
        if (screen.Width != 1920 || screen.Height != 1080) return false;
        for (var y = 420; y <= 660; y += 40)
            if (!Blue(90, y) || !Blue(1830, y)) return false;
        return true;

        bool Blue(int x, int y)
        {
            var i = (y * screen.Width + x) * 4;
            return screen.Bgra[i] is >= 145 and <= 205 && screen.Bgra[i + 1] is >= 65 and <= 115 &&
                screen.Bgra[i + 2] < 75;
        }
    }

    internal static (bool Visible, TemplateMatchResult? Prompt) Read(ScreenImage screen, GlobalScreenHandler screens,
        bool alreadySent, CancellationToken ct)
    {
        // 奖励标题下为居中排列的机体和驾驶员卡片。核对相邻两张卡的完整等级，不绑定作品、角色和具体等级。
        var title = OnnxTextRecognizer.CreateWhiteMask(screen, new(690, 350, 540, 62), ct);
        if (title.Count(value => value != 0) < 4000) return default;
        var row = OnnxTextRecognizer.CreateWhiteMask(screen, new(0, 578, 1920, 31), ct);
        bool Level(int left)
        {
            var label = screens.TextOcr.Recognize(row, 1920, new(left, 0, 69, 31), ct);
            return label.Confidence >= .90 && label.MinimumConfidence >= .85 &&
                NumericOcr.HasShape(label.Text, NumericFormat.Level);
        }
        // 奇数张时，中央两张的起点向左移半个卡位。
        if (!(Level(829) && Level(1021)) && !(Level(733) && Level(925))) return default;
        if (alreadySent) return (true, null);
        var prompt = screens.TapToNext.RecognizeFullText(screen, ct);
        // 奖励仍在但提示未亮时只等待，禁止点击模糊背景里的主画面入口或返回箭头。
        return (true, prompt is { CenterX: >= 935 and <= 985, CenterY: >= 940 and <= 975 } ? prompt : null);
    }
}
