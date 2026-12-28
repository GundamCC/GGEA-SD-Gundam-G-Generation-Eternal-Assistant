namespace GGEA.App.Vision;

public sealed partial class StageNodeRecognizer
{
    /// <summary>
    /// 历史关卡的 COMPLETE 会遮住内环中部，缩放后两侧可能都短于连通域的最小宽度。
    /// 在归一化轨道的两排台座上直接核对原图内环，不用编号或上一次点击推算位置。
    /// </summary>
    private static void AddHistoryInnerHalos(ScreenImage screen, Roi roi, List<Roi> rings)
    {
        if (screen.Width != 1920 || screen.Height != 1080) return;
        foreach (var y in new[] { 565, 625 })
        {
            for (var x = roi.X + 108; x < roi.X + roi.Width - 108; x++)
            {
                int upper = 0, middle = 0, lower = 0, strongPairs = 0;
                for (var dy = -14; dy <= 14; dy++)
                {
                    // 同一水平线上必须同时命中半轴 102×24 的两侧，且上、下端均向内收拢。
                    var radius = (int)Math.Round(102 * Math.Sqrt(1 - dy * dy / 576.0));
                    bool left = ThinEdge(x - radius, y + dy), right = ThinEdge(x + radius, y + dy);
                    // ANOTHER 的亮背景会让一侧红通道饱和。另一侧仍须有原亮边，不能凭单弧猜选中。
                    if (left && right || left && BrightBackgroundEdge(x + radius, y + dy) ||
                        right && BrightBackgroundEdge(x - radius, y + dy))
                    {
                        if (left && right) strongPairs++;
                        if (dy <= -8) upper++;
                        else if (dy >= 8) lower++;
                        else middle++;
                    }
                    if (dy == -8 && upper < 4 || dy == 7 && middle < 8) break;
                }
                if (upper >= 4 && middle >= 8 && lower >= 4 && (strongPairs >= 18 || upper + middle + lower >= 22))
                    rings.Add(new Roi(x - 102, y - 24, 204, 48));
            }
        }

        bool ThinEdge(int x, int y)
        {
            var data = screen.Bgra;
            var center = (y * screen.Width + x) * 4;
            // 允许两像素插值偏差，亮边须同时高于内外六像素处的背景，排除色块和光柱。
            var background = Math.Max(data[center - 24 + 2], data[center + 24 + 2]);
            for (var i = center - 8; i <= center + 8; i += 4)
            {
                var red = data[i + 2];
                if (red >= 220 && data[i + 1] >= 205 && data[i] <= 190 && red - data[i] >= 50 &&
                    red - background >= 18) return true;
            }
            return false;
        }

        bool BrightBackgroundEdge(int x, int y)
        {
            var data = screen.Bgra;
            var center = (y * screen.Width + x) * 4;
            // 黄弧叠在浅色背景上仍有局部绿通道峰值。扣除红、蓝分量，排除白色高光和均匀黄底。
            int Contrast(int i) => 2 * data[i + 1] - data[i + 2] - data[i];
            var background = Math.Max(Contrast(center - 24), Contrast(center + 24));
            for (var i = center - 8; i <= center + 8; i += 4)
                if (data[i + 2] >= 245 && data[i + 1] >= 230 && data[i + 1] - data[i] >= 30 &&
                    Contrast(i) - background >= 6) return true;
            return false;
        }
    }
}
