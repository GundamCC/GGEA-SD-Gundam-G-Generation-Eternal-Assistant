using System.IO;
using System.Text.Json;
using GGEA.App.Config;
using GGEA.App.IO;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.App.Tasks;

/// <summary>同一机体可在不同分图出现，同款立绘也可能属于多个机体。行列只描述本分图。</summary>
internal sealed record DevelopmentNode(string UnitId, string Sprite, int Column, int Row);
internal sealed record DevelopmentDiagram(string Id, int Tab, bool Ultimate, string Banner, int Columns = 0, int Rows = 0,
    DevelopmentNode[]? Nodes = null)
{
    internal DevelopmentNode? FindNode(string? sprite, string? unitId)
    {
        if (Nodes is null || sprite is null) return null;
        var candidates = Nodes.Where(n => FileSystemPaths.Comparer.Equals(n.Sprite, sprite) &&
            (unitId is null || n.UnitId == unitId)).Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    internal (RequestCanvasSearch.Step First, RequestCanvasSearch.Step Second) SearchDirections(int? column, int? row,
        bool baseline = false)
    {
        // 首排和末排先沿纵轴找，内部节点先探较近的一侧。行列只能决定搜索顺序。
        int top = 0, bottom = Rows - 1, left = 0, right = Columns - 1;
        if (Nodes is { Length: > 0 })
        {
            top = Nodes.Min(n => n.Row);
            bottom = Nodes.Max(n => n.Row);
            left = Nodes.Min(n => n.Column);
            right = Nodes.Max(n => n.Column);
        }
        var horizontal = new RequestCanvasSearch.Step(right > left && column is int x && x - left > right - x ? 1 : -1, 0);
        // 基准机位于首列附近，可能在很高的图上紧邻顶排。其他节点保留从当前入口向内扫描的顺序。
        bool down = row is int y && y > top && (!baseline || y - top >= bottom - y);
        var vertical = new RequestCanvasSearch.Step(0, down ? 1 : -1);
        return row is not null && (row == top || row == bottom) ? (vertical, horizontal) : (horizontal, vertical);
    }
}
internal sealed record DevelopmentMap(string Logo, DevelopmentDiagram[] Diagrams, int? Column, int? Row,
    int ListOrder = 0, int? StoryEventId = null);
internal static class DevelopmentMaps
{
    private static readonly Lazy<Dictionary<string, DevelopmentMap>> Maps = new(() =>
        JsonSerializer.Deserialize<Dictionary<string, DevelopmentMap>>(File.ReadAllBytes(
            ConfigService.ResolvePath("resources/data/series_development_bases.json"))) ?? throw new InvalidDataException());
    internal static DevelopmentMap Get(string series) => Maps.Value[series];
    internal static IReadOnlyDictionary<string, DevelopmentMap> All => Maps.Value;

    // 只有配置真正指向随包棋子才关联主数据。外部同名截图仍服从用户配置的开发入口。
    internal static string? NativeSprite(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var resolved = ConfigService.ResolvePath(path);
        var file = Path.GetFileName(resolved);
        if (!file.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return null;
        var native = ConfigService.ResolvePath($"resources/templates/develop/dev_unit/{file}");
        return FileSystemPaths.Comparer.Equals(resolved, native) ? Path.GetFileNameWithoutExtension(file) : null;
    }

    internal static IEnumerable<(string SeriesId, string DiagramId)> OrdinaryRoutes(string sprite) =>
        from map in Maps.Value
        from diagram in map.Value.Diagrams
        where !diagram.Ultimate && diagram.Nodes?.Any(n => FileSystemPaths.Comparer.Equals(n.Sprite, sprite)) == true
        select (map.Key, diagram.Id);
}

/// <summary>每个开发卡片使用原生小 Logo 和固定画布缩放，限定五列并保留同族副标题判别。</summary>
internal sealed class DevelopmentSeriesLogo(string series)
{
    // 开发列表的第一张作品卡固定为初代高达，位于单位图鉴右侧。
    internal bool FollowsUnitCatalog => series == "10";
    internal const int ColumnSpacing = 333;
    private sealed record Shape(byte[] Gray, byte[] Mask, int Width, int Height);
    private sealed record Hit(double Score, Roi Bounds);
    private readonly Shape[] _target = Prepare(series);
    private readonly Lazy<Shape[][]> _competitors = new(() =>
        DevelopmentMaps.All.Keys.Where(id => id != series).Select(Prepare).ToArray());

    private static Shape[] Prepare(string seriesId)
    {
        using var sprite = Cv2.ImDecode(File.ReadAllBytes(ConfigService.ResolvePath(DevelopmentMaps.Get(seriesId).Logo)), ImreadModes.Unchanged);
        if (sprite.Empty() || sprite.Channels() != 4) throw new InvalidDataException(seriesId);
        using var alpha = new Mat();
        using var original = new Mat();
        Cv2.ExtractChannel(sprite, alpha, 3);
        Cv2.CvtColor(sprite, original, ColorConversionCodes.BGRA2GRAY);
        original.GetArray(out byte[] pixels);
        alpha.GetArray(out byte[] opacityValues);
        for (var i = 0; i < pixels.Length; i++)
        {
            int a = opacityValues[i];
            pixels[i] = (byte)((pixels[i] * a + 42 * (255 - a) + 127) / 255);
        }
        using var src = Mat.FromPixelData(sprite.Height, sprite.Width, MatType.CV_8UC1, pixels);
        // 初代高达的 G 字有半透明白色外沿。雷电实机在 0.651 倍保留这圈轮廓时更易与卡片背景区分。
        (double Scale, int AlphaCutoff, bool Sample720)[] variants = [(.640, 95, false), (.643, 95, false),
            (.646, 95, false), (.651, 140, true)];
        if (seriesId == "10")
            variants = [.. variants, (.651, 8, false)];
        // 哈萨维在亮色机体背景上有一圈半透明细字。按 720p 像素栅格采样并取实心笔画，保留原置信度门槛。
        if (seriesId == "1500")
            variants = [.. variants, (.643, 180, true)];
        return variants.Select(variant =>
        {
            using var gray = new Mat();
            using var mask = new Mat();
            Cv2.Resize(src, gray, default, variant.Scale, variant.Scale, InterpolationFlags.Area);
            Cv2.Resize(alpha, mask, gray.Size(), interpolation: InterpolationFlags.Area);
            if (variant.Sample720)
            {
                // 低分辨率的细笔画先在设备栅格采样，再随截图归一化。直接缩放原图会漏掉 EW 的浅色 Logo。
                var device = new Size(Math.Round(gray.Width * 2d / 3), Math.Round(gray.Height * 2d / 3));
                using var small = src.Resize(device, interpolation: InterpolationFlags.Area);
                using var smallAlpha = alpha.Resize(device, interpolation: InterpolationFlags.Area);
                Cv2.Resize(small, gray, gray.Size(), interpolation: InterpolationFlags.Linear);
                Cv2.Resize(smallAlpha, mask, gray.Size(), interpolation: InterpolationFlags.Linear);
            }
            Cv2.Threshold(mask, mask, variant.AlphaCutoff, 255, ThresholdTypes.Binary);
            gray.GetArray(out byte[] data);
            mask.GetArray(out byte[] opacity);
            return new Shape(data, opacity, gray.Width, gray.Height);
        }).ToArray();
    }

    internal Roi? Find(ScreenImage frame, CancellationToken ct)
    {
        if (frame.Width != 1920 || frame.Height != 1080) return null;
        using var raw = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Bgra);
        using var gray = new Mat();
        Cv2.CvtColor(raw, gray, ColorConversionCodes.BGRA2GRAY);
        Hit? best = null;
        for (int column = 0; column < 5; column++)
        {
            int x = 234 + column * ColumnSpacing;
            var regions = new Stack<(int Top, int End)>();
            regions.Push((250, 903));
            while (regions.TryPop(out var region))
            {
                var hit = Search(gray, _target, x, region.Top, region.End, ct);
                if (hit is not { Score: >= .80 } || best is not null && best.Score >= hit.Score) continue;
                int y = hit.Bounds.CenterY;
                // 即便目标 Logo 得分很高，也要在同一卡位胜过其他作品，避免相同字样或背景抢占目标。
                bool contested = _competitors.Value.Any(shapes =>
                    Search(gray, shapes, x, Math.Max(250, y - 67), Math.Min(903, y + 67), ct) is { } other &&
                    other.Score + .010 >= hit.Score);
                if (!contested) { best = hit; continue; }
                if (y - 67 > region.Top) regions.Push((region.Top, y - 67));
                if (y + 67 < region.End) regions.Push((y + 67, region.End));
            }
        }
        return best?.Bounds;
    }

    private static Hit? Search(Mat gray, Shape[] shapes, int x, int top, int end, CancellationToken ct)
    {
        Hit? best = null;
        foreach (var s in shapes)
        {
            ct.ThrowIfCancellationRequested();
            if (end - top < s.Height) continue;
            var left = x - s.Width / 2 - 9;
            using var region = gray[new Rect(left, top, s.Width + 18, end - top)];
            using var templ = Mat.FromPixelData(s.Height, s.Width, MatType.CV_8UC1, s.Gray);
            using var mask = Mat.FromPixelData(s.Height, s.Width, MatType.CV_8UC1, s.Mask);
            using var scores = new Mat();
            Cv2.MatchTemplate(region, templ, scores, TemplateMatchModes.CCoeffNormed, mask);
            Cv2.PatchNaNs(scores, -1);
            Cv2.Threshold(scores, scores, 1.001, 0, ThresholdTypes.TozeroInv);
            Cv2.MinMaxLoc(scores, out _, out var peak, out _, out var point);
            if (best is null || peak > best.Score) best = new(peak, new(left + point.X, top + point.Y, s.Width, s.Height));
        }
        return best;
    }
}
