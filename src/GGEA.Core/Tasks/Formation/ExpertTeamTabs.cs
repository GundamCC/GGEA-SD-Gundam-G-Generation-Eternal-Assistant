using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.App.Tasks;

/// <summary>
/// 只在已确认主线 EXPERT 准备页后读取。第二行必须和第一行有相同的系列部队字形，
/// 才能切换并按系列部队权限检查。槽位下方的红叹号既不授权切队也不授权编制。
/// </summary>
internal readonly record struct ExpertTeamTabs(FormationTeam Selected, bool Dual)
{
    internal static ExpertTeamTabs? Read(ScreenImage screen)
    {
        if (screen is not { Width: 1920, Height: 1080 }) return null;
        var upper = Row(425);
        var lower = Row(648);
        // 二队文字正被过渡动画遮住时，仍可见的状态格只用于否决「单队」推断。
        if (!lower.Label && !lower.Blue)
            return HasLowerSlots(screen) ? null : new(FormationTeam.Series, false);
        if (!upper.Label || !lower.Label || upper.Blue == lower.Blue) return null;

        // 选中条会把标签向右移约 11 像素。只比对名称，排除右侧不同的编号和底部五个状态格。
        // 在同一帧内作小范围对齐，避免把普通关的「自由部队」当成第二支系列部队。
        using var pixels = Mat.FromPixelData(screen.Height, screen.Width, MatType.CV_8UC4, screen.Bgra);
        using var first = pixels[new Rect(upper.Blue ? 53 : 42, 425, 123, 36)];
        using var second = pixels[new Rect(lower.Blue ? 50 : 39, 646, 129, 40)];
        using var label = first.CvtColor(ColorConversionCodes.BGRA2GRAY);
        using var candidate = second.CvtColor(ColorConversionCodes.BGRA2GRAY);
        // OpenCV 对常量模板也会给出满分，亮色遮罩不能作为同名字形证据。
        Cv2.MeanStdDev(label, out _, out Scalar contrast);
        if (contrast.Val0 < 15) return null;
        using var score = new Mat();
        Cv2.MatchTemplate(candidate, label, score, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(score, out _, out var best, out _, out _);
        if (best is not (>= .90 and <= 1.001)) return null;
        return new(upper.Blue ? FormationTeam.Series : FormationTeam.SecondSeries, true);

        (bool Label, bool Blue) Row(int y)
        {
            var ink = 0;
            var blue = 0;
            for (var row = y - 16; row < y + 48; row++)
            for (var x = 30; x < 210; x++)
            {
                var offset = (row * screen.Width + x) * 4;
                var b = screen.Bgra[offset];
                var g = screen.Bgra[offset + 1];
                var r = screen.Bgra[offset + 2];
                if (row >= y && row < y + 36 && r >= 175 && g >= 175 && b >= 175) ink++;
                if (b >= 165 && b - r >= 90 && r < 125) blue++;
            }
            return (ink >= 350, blue > 180 * 64 / 2);
        }
    }

    private static bool HasLowerSlots(ScreenImage screen)
    {
        var colored = 0;
        for (var y = 691; y < 724; y++)
        for (var x = 50; x < 194; x++)
        {
            var i = (y * screen.Width + x) * 4;
            var b = screen.Bgra[i];
            var g = screen.Bgra[i + 1];
            var r = screen.Bgra[i + 2];
            if ((r >= 115 && r - g > 65 && r - b > 65) || (b > 185 && g > 158 && b - r > 65))
                colored++;
        }
        return colored >= 300;
    }
}
