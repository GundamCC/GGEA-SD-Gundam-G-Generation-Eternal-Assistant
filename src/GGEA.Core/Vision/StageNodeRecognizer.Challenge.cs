using GGEA.App.Localization;
using GGEA.App.Tasks;
using OpenCvSharp;

namespace GGEA.App.Vision;

public sealed partial class StageNodeRecognizer
{
    internal static string DescribeChallengeIssue(StageNodeRecognition? node)
    {
        if (node is null) return L.Text("未找到唯一的红色选中光圈");
        if (node.Number is null) return L.Text("已找到红色选中光圈，未识别出关卡编号");
        var label = GetKindText(node.Kind);
        if (node.Position is null) return L.Format($"关卡编号 {label} {node.Number} 与作品配置不符");
        if (node.State == WorkStageNodeState.Unknown)
            return L.Format($"已选中 {label} {node.Number}，未确认通关状态");
        return L.Format($"选中关卡或状态仍在变化，最后读到 {label} {node.Number}");
    }

    // COMPLETE 原图上方包含青色台座，挑战选中后这里会变红。只取两种原图中对勾和文字所在的横条，
    // 遮罩随图片一起取，保留原有灰度和青色判据。其他尺寸的自定义模板仍按原图识别。
    private static NodeTemplate ChallengeBadge(string name, ScreenImage image, byte[] mask)
    {
        var top = (name, image.Width, image.Height) switch
        {
            ("complete_badge", 168, 54) => 20,
            ("clear_badge", 120, 37) => 2,
            _ => -1
        };
        if (top < 0) return new(image.Bgra, image.Width, image.Height, mask);
        const int height = 32;
        int start = top * image.Width, end = start + height * image.Width;
        return new(image.Bgra[(start * 4)..(end * 4)], image.Width, height, mask[start..end], VerifyGlyphs: true);
    }

    // 两种标记的青色边框相近。同一个候选内分别核验左侧对勾和右侧完整单词，不能从相邻台座补字。
    private static bool HasChallengeGlyphs(ScreenImage screen, Roi region, NodeTemplate template)
    {
        using var source = Mat.FromPixelData(screen.Height, screen.Width, MatType.CV_8UC4, screen.Bgra);
        using var hit = source[new Rect(region.X, region.Y, region.Width, region.Height)];
        using var reference = Mat.FromPixelData(template.Height, template.Width, MatType.CV_8UC4, template.Bgra);
        using var observed = hit.CvtColor(ColorConversionCodes.BGRA2GRAY);
        using var expected = reference.CvtColor(ColorConversionCodes.BGRA2GRAY);
        return Matches(new Rect(6, 4, 34, 24)) && Matches(new Rect(46, 4, template.Width - 52, 24));

        bool Matches(Rect area)
        {
            using var actual = observed[area];
            using var glyph = expected[area];
            return TemplateMatcher.MatchesFixedTexture(actual, glyph, .90);
        }
    }

    /// <summary>
    /// 挑战模式的未通关台座本身就是红色，不能仅凭红色面积判断当前选择。
    /// 1080p 轨道交错两行，选中时两侧多出半径约 102×24 的亮红内环。
    /// 只读边弧，避开中央的 NEW、CLEAR 和 COMPLETE，也避开向上移动的外环。
    /// </summary>
    private static List<Roi> FindChallengeHalos(ScreenImage screen, Roi roi)
    {
        var rings = new List<Roi>();
        if (screen.Width != 1920 || screen.Height != 1080) return rings;
        // 呼吸光效经设备缩放后，内环的亮边可能落到下一行。每个圆心独立核对 13 对边弧，
        // 不拼接不同行的证据；两排的全部候选仍交给唯一性判断，优先沿用原圆心。
        foreach (var y in new[] { 835, 895, 836, 896 })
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
