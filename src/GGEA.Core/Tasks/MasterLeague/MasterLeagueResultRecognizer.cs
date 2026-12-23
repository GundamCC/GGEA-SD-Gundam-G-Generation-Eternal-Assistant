using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>固定区域读取结算标题，避免胜败背景影响模板；OCR 会话归调用方所有。</summary>
public sealed class MasterLeagueResultRecognizer(OnnxTextRecognizer ocr)
{
    public static readonly Roi TitleRegion = new(720, 275, 480, 80);

    /// <summary>提前验证离线模型，不在页面操作期间下载资源。</summary>
    public void Validate() => ocr.Validate();

    /// <summary>只提取中央标题的白色笔画；战斗左上角同名标签不在此区域内。</summary>
    public bool IsResult(ScreenImage screen, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (screen.Width != 1920 || screen.Height != 1080) return false;
        var pixels = OnnxTextRecognizer.CreateWhiteMask(screen, TitleRegion, ct);
        var bounds = new Roi(0, 0, TitleRegion.Width, TitleRegion.Height);
        if (IsAccepted(ocr.Recognize(pixels, TitleRegion.Width, bounds, ct))) return true;

        // 特殊赛季的月光透过两个单词之间的空隙，容易被读成撇号。只保留原帧的亮白字芯，
        // 重新读取整个标题，不能直接从 OCR 结果中删标点或用右下按钮单独认定结算。
        var ink = 0;
        for (var y = 0; y < TitleRegion.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var p = ((TitleRegion.Y + y) * screen.Width + TitleRegion.X) * 4;
            for (var x = 0; x < TitleRegion.Width; x++, p += 4)
            {
                var i = y * TitleRegion.Width + x;
                if (pixels[i] == 0) continue;
                if (screen.Bgra[p] < 235 || screen.Bgra[p + 1] < 235 || screen.Bgra[p + 2] < 235)
                    pixels[i] = 0;
                else ink++;
            }
        }
        // 11 个大写字母的实心笔画占据标题区相当一部分，跳过只有零星亮点的战斗帧。
        return ink >= pixels.Length / 8 && IsAccepted(ocr.Recognize(pixels, TitleRegion.Width, bounds, ct));
    }

    /// <summary>仅忽略空白与大小写；不补字、不模糊匹配 SCORE，低置信度不授权返回。</summary>
    public static bool IsAccepted(OcrTextRecognition text)
        => text.Confidence is >= .95 and <= 1
        && (text.MinimumContentConfidence ?? text.MinimumConfidence) is >= .90 and <= 1
        && string.Concat(text.Text.Where(c => !char.IsWhiteSpace(c)))
            .Equals("BATTLESCORE", StringComparison.OrdinalIgnoreCase);
}
