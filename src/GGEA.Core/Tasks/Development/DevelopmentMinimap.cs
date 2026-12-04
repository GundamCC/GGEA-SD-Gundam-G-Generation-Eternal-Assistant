using GGEA.App.Vision;
using GGEA.App.Automation;
using GGEA.App.Localization;
using OpenCvSharp;

namespace GGEA.App.Tasks;

/// <summary>左下角缩略图固定显示整张分图。节点布局可独立核对作品，不受画布拖动影响。</summary>
internal static class DevelopmentMinimap
{
    internal static async Task<byte[]> ConfirmAsync(AutomationService automation, string serial, string series,
        string diagram, int timeoutMs, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        (string Series, string Diagram)? last = null;
        ScreenImage frame;
        do
        {
            var png = await automation.ScreenshotAsync(serial, ct);
            frame = ImageCodec.DecodePng(png);
            var observed = Identify(frame, ct);
            if (observed == (series, diagram)) return png;
            if (observed.HasValue) last = observed;
        } while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct));
        await automation.RecognitionEvidence.SaveContextAsync("development-request-diagram", serial, frame,
            new { targetSeries = series, targetDiagram = diagram, seenSeries = last?.Series, seenDiagram = last?.Diagram });
        throw new InvalidOperationException(last is { } actual
            ? L.Format($"当前作品 {actual.Series}、分图 {actual.Diagram} 与目标 {series}、{diagram} 不符。")
            : L.Text("未能从路线图缩略图确认当前作品与分图，已停止选点。"));
    }

    private static readonly Lazy<(string Series, string Diagram, Point2d[] Points)[]> Layouts = new(() =>
        (from work in DevelopmentMaps.All
         from d in work.Value.Diagrams
         where d.Columns > 0 && d.Rows > 0 && d.Nodes is { Length: >= 4 }
         select (work.Key, d.Id, d.Nodes!.Select(n => new Point2d(84d + n.Column * 250d / d.Columns,
             714d + n.Row * 315d / (d.Rows + 1))).Distinct().ToArray())).ToArray());

    internal static (string Series, string Diagram)? Identify(ScreenImage frame, CancellationToken ct)
    {
        if (frame.Width != 1920 || frame.Height != 1080) return null;
        ct.ThrowIfCancellationRequested();
        using var source = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Bgra);
        var area = new Rect(54, 640, 279, 435);
        using var crop = source[area];
        using var gray = crop.CvtColor(ColorConversionCodes.BGRA2GRAY);
        var dots = Cv2.HoughCircles(gray, HoughModes.Gradient, 1, 12, 80, 14, 4, 11)
            .Select(c => new Point2d(c.Center.X + area.X, c.Center.Y + area.Y)).ToArray();
        if (dots.Length < 4) return null;

        var found = Compare(dots, ct);
        if (found is not null) return found;
        // 侧栏半透明，雷电的战车失败帧里背景也产生了圆形边缘。再用节点发亮的蓝绿核心去掉透出的背景。
        var lit = dots.Where(p =>
        {
            var core = source.At<Vec4b>((int)p.Y, (int)p.X);
            int light = Math.Max(core.Item0, core.Item1);
            return light >= 180 && light - core.Item2 >= 15;
        }).ToArray();
        return lit.Length >= 4 && lit.Length < dots.Length ? Compare(lit, ct) : null;
    }

    private static (string Series, string Diagram)? Compare(Point2d[] dots, CancellationToken ct)
    {
        double best = 0, second = 0;
        (string, string)? result = null;
        foreach (var layout in Layouts.Value)
        {
            ct.ThrowIfCancellationRequested();
            // 双向覆盖：少量重合的点或一张图恰好是另一张的子集，均不足以确认身份。
            static bool Near(Point2d a, Point2d b) => (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) <= 36;
            double recall = (double)layout.Points.Count(p => dots.Any(d => Near(p, d))) / layout.Points.Length;
            double precision = (double)dots.Count(d => layout.Points.Any(p => Near(p, d))) / dots.Length;
            double score = recall + precision == 0 ? 0 : 2 * recall * precision / (recall + precision);
            if (score > best) { second = best; best = score; result = (layout.Series, layout.Diagram); }
            else second = Math.Max(score, second);
        }
        return best >= .83 && best - second >= .12 ? result : null;
    }
}
