using System.IO;
using System.Runtime.InteropServices;
using GGEA.App.Config;
using OpenCvSharp;

namespace GGEA.App.Vision;

/// <summary>机体奖励名称栏中的攻击、防御、支援图标。与游戏的 1080p 显示一致，忽略素材透明边缘。</summary>
internal static class UnitRewardTypeIcons
{
    private const int Size = 48;
    private const int RowTop = 916;
    private static readonly Lazy<(byte[] Color, byte[] Mask)[]> Icons = new(() =>
        new[] { "Attack", "Defense", "Support" }.Select(Load).ToArray());

    private static (byte[], byte[]) Load(string role)
    {
        var path = ConfigService.ResolvePath($"resources/templates/common/unit_reward/UI_Common_TypeIcon_{role}_S.png");
        using var original = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Unchanged);
        using var scaled = original.Resize(new Size(Size, Size));
        using var bgr = new Mat();
        using var alpha = new Mat();
        Cv2.CvtColor(scaled, bgr, ColorConversionCodes.BGRA2BGR);
        Cv2.ExtractChannel(scaled, alpha, 3);
        Cv2.Threshold(alpha, alpha, 180, 255, ThresholdTypes.Binary);
        var color = new byte[Size * Size * 3];
        var mask = new byte[Size * Size];
        Marshal.Copy(bgr.Data, color, 0, color.Length);
        Marshal.Copy(alpha.Data, mask, 0, mask.Length);
        return (color, mask);
    }

    internal static TemplateMatchResult? Find(ScreenImage screen, CancellationToken ct)
    {
        using var frame = Mat.FromPixelData(screen.Height, screen.Width, MatType.CV_8UC4, screen.Bgra);
        using var row = frame[new Rect(0, RowTop, screen.Width, 62)];
        using var color = new Mat();
        Cv2.CvtColor(row, color, ColorConversionCodes.BGRA2BGR);
        foreach (var icon in Icons.Value)
        {
            ct.ThrowIfCancellationRequested();
            using var template = Mat.FromPixelData(Size, Size, MatType.CV_8UC3, icon.Color);
            using var mask = Mat.FromPixelData(Size, Size, MatType.CV_8UC1, icon.Mask);
            using var scores = new Mat();
            Cv2.MatchTemplate(color, template, scores, TemplateMatchModes.SqDiffNormed, mask);
            Cv2.MinMaxLoc(scores, out var error, out _, out var point, out _);
            // 完全相同的图像可能因浮点舍入得到接近零的负误差。
            if (error is >= -1e-5 and <= .05)
                return new(new Roi(point.X, RowTop + point.Y, Size, Size), 1 - Math.Max(0, error));
        }
        return null;
    }
}
