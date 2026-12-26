namespace GGEA.App.Vision;

public sealed partial class StageNodeRecognizer
{
    /// <summary>
    /// 挑战模式的未通关台座本身就是红色，不能仅凭红色面积判断当前选择。
    /// 1080p 轨道交错两行，选中时两侧多出半径约 102×24 的亮红内环。
    /// 只读边弧，避开中央的 NEW、CLEAR 和 COMPLETE，也避开向上移动的外环。
    /// </summary>
    private static List<Roi> FindChallengeHalos(ScreenImage screen, Roi roi)
    {
        var rings = new List<Roi>();
        if (screen.Width != 1920 || screen.Height != 1080) return rings;
        foreach (var y in new[] { 835, 895 })
        {
            for (var x = roi.X + 110; x < roi.X + roi.Width - 110; x++)
            {
                int pairs = 0;
                for (var dy = -10; dy <= 10; dy++)
                {
                    var radius = (int)Math.Round(102 * Math.Sqrt(1 - dy * dy / 576.0));
                    if (BrightEdge(x - radius, y + dy, -1) && BrightEdge(x + radius, y + dy, 1))
                        pairs++;
                    if (pairs + 10 - dy < 13) break;
                }
                // 同一行两侧都必须成立。保留全部候选，由共用的唯一性判定拒绝两个不同台座。
                if (pairs >= 13) rings.Add(new Roi(x - 102, y - 24, 204, 48));
            }
        }
        return rings;

        bool BrightEdge(int x, int y, int direction)
        {
            var data = screen.Bgra;
            var center = 4 * (y * screen.Width + x);
            var outside = data[center + direction * 24 + 2];
            for (var i = center - 8; i <= center + 8; i += 4)
            {
                var red = data[i + 2];
                if (red >= 215 && red - data[i + 1] >= 110 && red - data[i] >= 85 &&
                    red - outside >= 24) return true;
            }
            return false;
        }
    }
}
