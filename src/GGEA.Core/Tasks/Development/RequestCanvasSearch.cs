namespace GGEA.App.Tasks;

internal enum RoadmapPan { Found, Advanced, Sparse, Edge, Blank, Unlocated, DirectionLimit }

/// <summary>在已选分图内查找机体。先探查当前位置，随后用相互重叠的视野分列往返扫描。</summary>
internal sealed class RequestCanvasSearch(int horizontalReach, int verticalReach, int pitchX, int pitchY)
{
    // 方向表示窗口在地图上的移动，设备手势方向相反。
    internal readonly record struct Step(int X, int Y)
    {
        internal Step Reverse => new(-X, -Y);
    }

    internal readonly record struct Outcome(bool Found, int Samples, bool Uncertain);
    internal readonly record struct Reading(RoadmapPan State, int? MeasuredPixels, int CommandPixels)
    {
        // 手势距离只用于安排下一次采样和限制盲探，不能证明到达边缘。
        internal int Travel => MeasuredPixels ?? CommandPixels;
        internal bool NeedsTurn => State is RoadmapPan.Blank or RoadmapPan.Sparse or RoadmapPan.Unlocated or RoadmapPan.DirectionLimit;
    }

    internal async Task<Outcome> RunAsync(Step firstAxis, Step secondAxis,
        Func<Step, int, Task<Reading>> pan, CancellationToken ct)
    {
        int Pitch(Step dir) => dir.X != 0 ? pitchX : pitchY;
        int Reach(Step dir) => dir.X != 0 ? horizontalReach : verticalReach;
        var axes = new[] { firstAxis, secondAxis };
        var across = (firstAxis.X != 0 ? firstAxis : secondAxis).Reverse;
        var vertical = (firstAxis.Y != 0 ? firstAxis : secondAxis).Reverse;
        var samples = 1;
        bool found = false, stalled = false, uncertain = false, measured = false, guardEnabled = false;
        var noReferenceSince = Environment.TickCount64;
        var directionsTried = new HashSet<Step>();

        async Task<Reading> MoveAsync(Step dir, int distance)
        {
            ct.ThrowIfCancellationRequested();
            var reading = await pan(dir, distance);
            if (reading.State == RoadmapPan.DirectionLimit) { uncertain = true; return reading; }
            found = reading.State == RoadmapPan.Found;
            samples++;
            directionsTried.Add(dir);
            if (reading.MeasuredPixels is > 0)
            {
                measured = true;
                noReferenceSince = Environment.TickCount64;
                directionsTried.Clear();
            }
            // 没有实测位移时，手势长度仅规划下一次探查；不能因此把这一段算作已核实的覆盖。
            else if (reading.State is not (RoadmapPan.Found or RoadmapPan.Edge)) uncertain = true;
            // 先给相邻区域完整的探查机会。持续无法测距且四个方向都已尝试才按失去定位收束。
            stalled = guardEnabled && directionsTried.Count == 4 && Environment.TickCount64 - noReferenceSince >= 60_000;
            return reading;
        }

        async Task<bool> ApproachAsync(Step dir)
        {
            long extent = (long)Reach(dir) * Pitch(dir);
            for (long travel = 0; travel < extent;)
            {
                var reading = await MoveAsync(dir, Pitch(dir));
                if (reading.State == RoadmapPan.Edge) return true;
                if (reading.State != RoadmapPan.Advanced) break;
                travel += reading.Travel;
            }
            return false;
        }

        // 当另一轴已到边时，在相邻一列探查后回来。即使只有网格的画面能测出位移，也要换向。
        async Task CheckNeighborAsync(Step dir)
        {
            var outward = await MoveAsync(dir, Pitch(dir));
            if (outward.State is RoadmapPan.Edge or RoadmapPan.DirectionLimit) return;
            // 返回的是已对齐的一侧。首次回程使用同样的手势长度，再按回程实测增益补足距离。
            int remaining = outward.Travel, command = outward.CommandPixels, budget = 3 * Pitch(dir);
            while (remaining > 0 && budget > 0 && !found && !stalled)
            {
                var back = await MoveAsync(dir.Reverse, command);
                if (back.State == RoadmapPan.Edge) return;
                if (back.State == RoadmapPan.DirectionLimit) break;
                remaining -= back.Travel;
                budget -= back.CommandPixels;
                command = Math.Clamp((int)Math.Ceiling(remaining * (double)back.CommandPixels / back.Travel), 1, Pitch(dir));
            }
            if (remaining > 0 && !found) uncertain = true;
        }

        async Task<bool> AlignAsync(bool[] aligned, bool nearby)
        {
            long Budget(Step dir) => (nearby ? 1L : Reach(dir)) * Pitch(dir);
            long[] remaining = [Budget(firstAxis), Budget(secondAxis)];
            bool confirmed = true;
            while (!found && !stalled && (!aligned[0] || !aligned[1]))
            {
                for (var axis = 0; axis < axes.Length && !found && !stalled; axis++)
                {
                    if (aligned[axis]) continue;
                    var dir = axes[axis];
                    var reading = await MoveAsync(dir, Pitch(dir));
                    remaining[axis] -= reading.Travel;
                    aligned[axis] = reading.State == RoadmapPan.Edge;
                    if (!aligned[axis] && (remaining[axis] <= 0 || reading.State == RoadmapPan.DirectionLimit))
                    {
                        aligned[axis] = true;
                        confirmed = false;
                    }
                    else if (!aligned[axis] && reading.NeedsTurn && aligned[1 - axis] && !stalled)
                        await CheckNeighborAsync(axes[1 - axis].Reverse);
                }
            }
            return confirmed;
        }

        // 在相邻两列之间移动。按实测净位移补足短移；以设备手势总行程限制没能收敛的横向修正。
        async Task<(int Offset, bool Edge)> CrossAsync(int offset, int goal)
        {
            int tolerance = pitchX / 10;
            int budget = Math.Abs(goal - offset) + 2 * pitchX;
            while (Math.Abs(goal - offset) > tolerance && budget > 0 && !found && !stalled)
            {
                int delta = goal - offset;
                int sign = Math.Sign(delta);
                var reading = await MoveAsync(sign > 0 ? across : across.Reverse, Math.Min(pitchX, Math.Abs(delta)));
                if (reading.State == RoadmapPan.Edge) return (offset, true);
                if (reading.State == RoadmapPan.DirectionLimit) break;
                offset += sign * reading.Travel;
                budget -= reading.CommandPixels;
            }
            if (Math.Abs(goal - offset) > tolerance && !found) uncertain = true;
            return (offset, false);
        }

        async Task<bool> SweepAsync(bool[] aligned, bool nearby)
        {
            var allEdges = await AlignAsync(aligned, nearby);
            // 盲区优先探查与当前窗口重叠的相邻视野，避免把整段时间消耗在估算的起始边上。
            long width = (long)(nearby ? Math.Min(3, horizontalReach) : horizontalReach) * pitchX;
            long height = (long)(nearby ? Math.Min(3, verticalReach) : verticalReach) * pitchY;
            var downColumn = vertical;
            for (long pairOrigin = 0; pairOrigin <= width && !found && !stalled;)
            {
                int offset = 0, far = pitchX;
                bool goAcross = true, atFarEdge = false;
                for (long travel = 0; !found && !stalled;)
                {
                    var cross = await CrossAsync(offset, goAcross ? far : 0);
                    offset = cross.Offset;
                    if (goAcross && cross.Edge) { atFarEdge = true; far = offset; }
                    if (travel >= height) { allEdges = false; break; }
                    if (found || stalled) break;
                    var advance = await MoveAsync(downColumn, pitchY);
                    if (advance.State == RoadmapPan.Edge) break;
                    if (advance.State == RoadmapPan.DirectionLimit) { allEdges = false; break; }
                    travel += advance.Travel;
                    goAcross = !goAcross;
                    if (atFarEdge && far == 0 && advance.NeedsTurn && !stalled)
                        await CheckNeighborAsync(across.Reverse);
                }
                if (atFarEdge || found || stalled) return allEdges;
                if (pairOrigin + far >= width) return false;
                var next = await CrossAsync(offset, 2 * pitchX);
                if (next.Edge && next.Offset <= far) return allEdges;
                if (next.Offset <= 0) return false;
                pairOrigin += next.Offset;
                downColumn = downColumn.Reverse;
            }
            return false;
        }

        bool[] atEdge = new bool[2];
        for (var axis = 0; axis < axes.Length && !found; axis++) atEdge[axis] = await ApproachAsync(axes[axis]);
        if (!found && (!atEdge[0] || !atEdge[1]))
        {
            for (var axis = 0; axis < axes.Length && !found; axis++)
                if (!atEdge[axis]) await MoveAsync(axes[axis].Reverse, Pitch(axes[axis]));
            if (!found && await SweepAsync(atEdge, nearby: true))
                return new(found, samples, uncertain || !measured);
            // 局部扫描结束时已经离开出发点。重新找两轴边缘，不沿用未知起点的扫描记录。
            atEdge = [false, false];
        }
        guardEnabled = true;
        bool complete = !found && await SweepAsync(atEdge, nearby: false);
        return new(found, samples, uncertain || !measured || stalled || (!found && !complete));
    }
}
