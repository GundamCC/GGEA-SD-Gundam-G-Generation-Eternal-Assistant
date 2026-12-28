namespace GGEA.App.Vision;

/// <summary>玩家资料页右上角徽章的两行固定英文。只判定页面身份，不读取昵称、等级数值或玩家编号。</summary>
internal static class PlayerProfileRecognizer
{
    private static readonly Roi Rank = new(1218, 114, 91, 36);
    private static readonly Roi Caption = new(1198, 205, 135, 13);

    internal static bool IsVisible(ScreenImage frame, OnnxTextRecognizer ocr, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frame.Width != GameResolution.BaseWidth || frame.Height != GameResolution.BaseHeight) return false;
        // 其它页面也有 RANK，只有同一帧中完整的资料说明行才能区分它们。
        return Matches(Rank, "RANK") && Matches(Caption, "PLAYERPROFILEDATABASE");

        bool Matches(Roi area, string expected)
        {
            var line = new byte[area.Width * area.Height];
            var bright = 0;
            for (var y = 0; y < area.Height; y++)
            {
                ct.ThrowIfCancellationRequested();
                for (var x = 0; x < area.Width; x++)
                {
                    var i = ((area.Y + y) * frame.Width + area.X + x) * 4;
                    var white = Math.Min(frame.Bgra[i], Math.Min(frame.Bgra[i + 1], frame.Bgra[i + 2]));
                    if (white >= 220) bright++;
                    // 小字在 720p 只有约七像素高，保留灰度笔画的边缘，避免二值化打断字母。
                    line[y * area.Width + x] = (byte)Math.Clamp((white - 135) * 4, 0, 255);
                }
            }
            // 先按原帧亮笔画占比排除遮罩，不能靠拉伸对比度让暗态页面重新获得授权。
            if (area == Rank && bright < line.Length / 4) return false;
            var result = ocr.Recognize(line, area.Width, new(0, 0, area.Width, area.Height), ct);
            return result.Confidence >= .90 && (result.MinimumContentConfidence ?? result.MinimumConfidence) >= .85 &&
                result.Text.Replace(" ", "") == expected;
        }
    }
}
