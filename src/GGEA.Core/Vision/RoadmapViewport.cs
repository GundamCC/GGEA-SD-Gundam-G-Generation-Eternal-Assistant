using OpenCvSharp;

namespace GGEA.App.Vision;

/// <summary>标准游戏画面的可操作画布。固定 UI 不随相机移动，露在边缘的机体只可作移动参照。</summary>
internal static class RoadmapViewport
{
    internal static readonly Roi Bounds = new(360, 100, 1560, 980);
    internal static readonly Roi ArtworkBounds = new(150, 100, 1770, 980);
    internal static readonly Roi Rewards = new(1150, 100, 770, 148);
    internal static readonly Roi Expand = new(1750, 935, 170, 145);
    internal static readonly Roi[] UnobstructedAreas = [
        new(Bounds.X, Bounds.Y, Rewards.X - Bounds.X, 1080 - Bounds.Y),
        new(Bounds.X, Rewards.Y + Rewards.Height, Expand.X - Bounds.X, 1080 - Rewards.Y - Rewards.Height),
        new(Bounds.X, Rewards.Y + Rewards.Height, Bounds.Width, Expand.Y - Rewards.Y - Rewards.Height)];
    internal static bool CanSelect(int x, int y) => Bounds.Contains(x, y) &&
        !Rewards.Contains(x, y) && !Expand.Contains(x, y);

    // 分数矩阵中的坐标是模板左上角；在挑选峰值之前遮住 UI，避免假峰挤走真正的机体。
    internal static void MaskControls(Mat scores, int originX, int originY, int width, int height, int scale)
    {
        Mask(new(0, 0, Bounds.X, 1080));
        Mask(Rewards);
        Mask(Expand);
        void Mask(Roi rect)
        {
            int Column(int x) => Math.Clamp((int)Math.Ceiling((x - originX - width / 2) / (double)scale), 0, scores.Cols);
            int Row(int y) => Math.Clamp((int)Math.Ceiling((y - originY - height / 2) / (double)scale), 0, scores.Rows);
            int x = Column(rect.X), y = Row(rect.Y);
            int w = Column(rect.X + rect.Width) - x, h = Row(rect.Y + rect.Height) - y;
            if (w == 0 || h == 0) return;
            using var excluded = scores[new Rect(x, y, w, h)];
            excluded.SetTo(-1);
        }
    }

    // 只处理蓝绿色背景占主导且可辨轮廓都在边缘的视野。连线、网点和 UI 不可单独触发手势。
    internal static (int X, int Y)? InwardDrag(ScreenImage screen)
    {
        if (screen.Width != 1920 || screen.Height != 1080) return null;
        const int step = 8;
        int w = screen.Width / step, h = screen.Height / step;
        var pixels = new byte[w * h];
        int samples = 0, colored = 0;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int px = x * step + step / 2, py = y * step + step / 2;
            if (!CanSelect(px, py)) continue;
            samples++;
            int i = (py * screen.Width + px) * 4;
            int red = screen.Bgra[i + 2];
            if (screen.Bgra[i] > red + 16 && screen.Bgra[i + 1] > red + 12) continue;
            pixels[y * w + x] = 255;
            colored++;
        }
        if (colored < 24 || colored > samples / 4) return null;
        using var mask = Mat.FromPixelData(h, w, MatType.CV_8UC1, pixels);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        using var solid = mask.MorphologyEx(MorphTypes.Open, kernel);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        int count = Cv2.ConnectedComponentsWithStats(solid, labels, stats, centers);
        int largest = 0;
        (int X, int Y)? drag = null;
        for (int i = 1; i < count; i++)
        {
            int area = stats.At<int>(i, 4);
            if (area < 28) continue;
            int left = stats.At<int>(i, 0) * step, top = stats.At<int>(i, 1) * step;
            int right = left + stats.At<int>(i, 2) * step, bottom = top + stats.At<int>(i, 3) * step;
            bool edge = left <= Bounds.X + 32 || top <= Bounds.Y + 32 || right >= 1920 - 32 || bottom >= 1080 - 32 ||
                (right >= Rewards.X - 24 && top <= Rewards.Y + Rewards.Height + 24) ||
                (right >= Expand.X - 24 && bottom >= Expand.Y - 24);
            if (!edge) return null;
            if (area <= largest) continue;
            largest = area;
            drag = (Math.Clamp(1120 - (left + right) / 2, -300, 300),
                Math.Clamp(585 - (top + bottom) / 2, -220, 220));
        }
        return drag;
    }
}
