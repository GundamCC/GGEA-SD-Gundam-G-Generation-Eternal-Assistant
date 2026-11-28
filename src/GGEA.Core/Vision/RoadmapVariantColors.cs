using OpenCvSharp;

namespace GGEA.App.Vision;

/// <summary>从两个原生型号的上色差异提取判别像素，仅对路线图的候选节点比较，排除轮廓相同的改型。</summary>
internal sealed class RoadmapVariantColors
{
    private readonly Size _size;
    private readonly List<(int X, int Y, Vec3i Target, Vec3i Rival)> _samples = new();

    internal RoadmapVariantColors(byte[] targetPng, byte[] rivalPng)
    {
        using var target = Cv2.ImDecode(targetPng, ImreadModes.Unchanged);
        using var original = Cv2.ImDecode(rivalPng, ImreadModes.Unchanged);
        _size = target.Size();
        using var rival = original.Resize(_size);
        using var mask = new Mat(_size, MatType.CV_8UC1, Scalar.All(0));
        for (var y = 0; y < _size.Height; y++)
        for (var x = 0; x < _size.Width; x++)
        {
            var a = target.At<Vec4b>(y, x);
            var b = rival.At<Vec4b>(y, x);
            if (a.Item3 > 245 && b.Item3 > 245 && Distance(Chroma(a), Chroma(b)) > 300)
                mask.Set(y, x, (byte)255);
        }
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new(3, 3));
        Cv2.Erode(mask, mask, kernel);
        for (var y = 0; y < _size.Height; y++)
        for (var x = 0; x < _size.Width; x++)
            if (mask.At<byte>(y, x) != 0)
                _samples.Add((x, y, Chroma(target.At<Vec4b>(y, x)), Chroma(rival.At<Vec4b>(y, x))));
    }

    // 去掉亮度，只比较色度；胸口和盾牌的涂装差异在节点变亮或变暗时仍能保留。
    private static Vec3i Chroma(Vec4b c) => Chroma(c.Item0, c.Item1, c.Item2);
    private static Vec3i Chroma(int b, int g, int r)
    {
        int sum = b + g + r;
        return new(3 * b - sum, 3 * g - sum, 3 * r - sum);
    }

    private static int Distance(Vec3i a, Vec3i b) =>
        Math.Abs(a.Item0 - b.Item0) + Math.Abs(a.Item1 - b.Item1) + Math.Abs(a.Item2 - b.Item2);

    internal bool Accepts(Mat canvas, Rect bounds)
    {
        using var crop = canvas[bounds];
        using var scaled = crop.Resize(_size);
        long targetError = 0, rivalError = 0;
        foreach (var (x, y, target, rival) in _samples)
        {
            var pixel = scaled.At<Vec3b>(y, x);
            var color = Chroma(pixel.Item0, pixel.Item1, pixel.Item2);
            targetError += Distance(color, target);
            rivalError += Distance(color, rival);
        }
        // 相近或无差异时不授权点击，让扫描继续寻找普通型。
        return targetError < .75 * rivalError;
    }
}
