using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.App.Tasks;

/// <summary>把当前机体到目标节点的格距换成手势。每次新定位覆盖累计估计；空白区只能消耗已经算出的距离。</summary>
internal sealed class DevelopmentRoutePlan(DevelopmentNode target)
{
    internal readonly record struct Drag(int X, int Y)
    {
        internal bool Horizontal => X != 0;
        internal int Distance => Horizontal ? X : Y;
        internal (int X, int Y) Start => Horizontal ? (1130 - X / 2, 630) : (1050, 585 - Y / 2);
    }

    private const int MaxX = 1060, MaxY = 740;
    private Point2d _goal;
    private double _gainX = 1, _gainY = 1;
    private bool _blockedX, _blockedY;
    private double _bestDistance = double.PositiveInfinity;
    private int _withoutProgress;
    internal int ColumnDelta { get; private set; }
    internal int RowDelta { get; private set; }

    internal void Locate(DevelopmentLandmarks.Hit anchor)
    {
        _goal = anchor.Project(target);
        ColumnDelta = target.Column - anchor.Node.Column;
        RowDelta = target.Row - anchor.Node.Row;
    }

    // 各轴单独走，可从相邻帧量出净位移。中心避开侧栏、奖励条和展开按钮。
    private double X => (1090 - _goal.X) / _gainX;
    private double Y => (550 - _goal.Y) / _gainY;
    private static int Steps(double residual, int stride) =>
        Math.Abs(residual) <= 65 ? 0 : (int)Math.Ceiling((Math.Abs(residual) - 65) / stride);
    internal int EstimatedDrags => Steps(X, MaxX) + Steps(Y, MaxY);

    // 单帧有多个相似节点时，移动到能让最多额外节点进入无遮挡区的相邻视野，供下一帧交叉定位。
    internal static Drag? RevealNeighbor(DevelopmentLandmarks.View view, DevelopmentDiagram diagram)
    {
        if (view.Candidates.Length == 0) return null;
        Drag[] probes = [new(0, -435), new(0, 435), new(-660, 0), new(660, 0)];
        static bool Clear(Point2d p) => p.X is >= 470 and <= 1750 && p.Y is >= 260 and <= 890;
        int Score(Drag drag) => view.Candidates.Sum(hit => diagram.Nodes!.Count(n =>
        {
            if (n == hit.Node) return false;
            var p = hit.Project(n);
            return !Clear(p) && Clear(new(p.X + drag.X, p.Y + drag.Y));
        }));
        return probes.Where(p => Score(p) > 0).OrderByDescending(Score).Cast<Drag?>().FirstOrDefault();
    }
    internal Drag? Next()
    {
        var x = _blockedX ? 0 : X;
        var y = _blockedY ? 0 : Y;
        if (_withoutProgress >= 3 || Steps(x, MaxX) + Steps(y, MaxY) == 0) return null;
        return Math.Abs(x) / MaxX >= Math.Abs(y) / MaxY
            ? new(Math.Clamp((int)Math.Round(x), -MaxX, MaxX), 0)
            : new(0, Math.Clamp((int)Math.Round(y), -MaxY, MaxY));
    }

    internal void Advance(Drag drag, int measured, bool stationary, DevelopmentLandmarks.Hit? observation)
    {
        var old = _goal;
        if (observation is not null)
            Locate(observation);
        else
        {
            // 没有新参照时，优先采用实测位移。没有可追踪像素的空白区只按本次命令估算，不从估计位置授权点击。
            double change = measured != 0 || stationary ? measured : drag.Distance * (drag.Horizontal ? _gainX : _gainY);
            _goal = drag.Horizontal ? new(old.X + change, old.Y) : new(old.X, old.Y + change);
        }
        double net = drag.Horizontal ? _goal.X - old.X : _goal.Y - old.Y;
        double gain = (measured != 0 ? measured : net) / drag.Distance;
        if (gain is >= .35 and <= 2.8 && (observation is not null || measured != 0))
        {
            if (drag.Horizontal) _gainX = gain; else _gainY = gain;
        }
        bool blocked = stationary && Math.Abs(net) < 32;
        if (drag.Horizontal) { _blockedX = blocked; if (!blocked) _blockedY = false; }
        else { _blockedY = blocked; if (!blocked) _blockedX = false; }
        double distance = Math.Abs(1090 - _goal.X) / MaxX + Math.Abs(550 - _goal.Y) / MaxY;
        if (distance + .08 < _bestDistance) { _bestDistance = distance; _withoutProgress = 0; }
        else _withoutProgress++;
    }
}
