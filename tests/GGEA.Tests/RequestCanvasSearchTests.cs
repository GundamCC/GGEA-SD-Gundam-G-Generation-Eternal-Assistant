using GGEA.App.Tasks;
using static GGEA.App.Tasks.RequestCanvasSearch;

namespace GGEA.Tests;

public sealed class RequestCanvasSearchTests
{
    // 测试画布独立维护真实坐标并截断越界手势。搜索器只收到截图能提供的证据，
    // 包括一整块区域连边缘也不可辨的情况。
    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 7)]
    [InlineData(7, 0)]
    [InlineData(2, 2)]
    [InlineData(6, 3)]
    [InlineData(3, 7)]
    [InlineData(18, 2)]
    [InlineData(2, 18)]
    public async Task ReachesEveryViewportFromEveryStart(int width, int height)
    {
        foreach (var reference in new[] { "none", "partial", "all" })
        foreach (var first in new[] { new Step(0, -1), new Step(-1, 0) })
        for (int startX = 0; startX <= width; startX++)
        for (int startY = 0; startY <= height; startY++)
        {
            int x = startX, y = startY;
            var visited = new HashSet<(int X, int Y)> { (x, y) };
            int commands = 0;
            var search = new RequestCanvasSearch(width + 2, height + 2, 1, 1);
            var outcome = await search.RunAsync(first, first.X == 0 ? new(-1, 0) : new(0, 1), Pan, default);
            Assert.False(outcome.Found);
            Assert.Equal(commands + 1, outcome.Samples);
            Assert.True(visited.Count == (width + 1) * (height + 1),
                $"{width}×{height} from {startX},{startY} with {reference}/{first}: saw {visited.Count} views");

            Task<Reading> Pan(Step dir, int distance)
            {
                Assert.InRange(++commands, 1, 12 * (width + 3) * (height + 3));
                var previous = (x, y);
                x = Math.Clamp(x + dir.X * distance, 0, width);
                y = Math.Clamp(y + dir.Y * distance, 0, height);
                visited.Add((x, y));
                bool visible = reference == "all" || reference == "partial" && (x + y * 3) % 5 == 0;
                if (!visible) return Task.FromResult(new Reading(RoadmapPan.Blank, null, distance));
                return Task.FromResult(previous == (x, y) ? new Reading(RoadmapPan.Edge, null, distance)
                    : new Reading(RoadmapPan.Sparse, 1, distance));
            }
        }
    }

    [Fact]
    public async Task ShortMeasuredMovesAndPartialLastColumnCoverTheCameraRange()
    {
        const int width = 37, height = 63, pitch = 10;
        int x = 23, y = 6, commands = 0;
        var visited = new List<(int X, int Y)> { (x, y) };
        var search = new RequestCanvasSearch(5, 7, pitch, pitch);
        var outcome = await search.RunAsync(new(0, -1), new(-1, 0), (dir, distance) =>
        {
            var previous = (x, y);
            int shortMove = Math.Max(1, distance / (dir.X == 0 ? 3 : 2));
            x = Math.Clamp(x + dir.X * shortMove, 0, width);
            y = Math.Clamp(y + dir.Y * shortMove, 0, height);
            visited.Add((x, y));
            Assert.InRange(++commands, 1, 1000);
            int net = Math.Abs(x - previous.x) + Math.Abs(y - previous.y);
            return Task.FromResult(new Reading(net == 0 ? RoadmapPan.Edge : RoadmapPan.Sparse, net, distance));
        }, default);
        Assert.False(outcome.Found);
        for (int tx = 0; tx <= width; tx++)
        for (int ty = 0; ty <= height; ty++)
            Assert.Contains(visited, p => Math.Abs(p.X - tx) <= pitch / 2 && Math.Abs(p.Y - ty) <= pitch / 2);
    }

    [Fact]
    public async Task TriesNearbyInteriorBeforeBlindAlignmentOnLargeCanvas()
    {
        var search = new RequestCanvasSearch(80, 90, 1, 1);
        int x = 0, y = 0, commands = 0;
        var outcome = await search.RunAsync(new(-1, 0), new(0, -1), (dir, distance) =>
        {
            Assert.InRange(++commands, 1, 36);
            x = Math.Clamp(x + dir.X * distance, 0, 70);
            y = Math.Clamp(y + dir.Y * distance, 0, 80);
            var state = (x, y) == (2, 2) ? RoadmapPan.Found : RoadmapPan.Blank;
            return Task.FromResult(new Reading(state, null, distance));
        }, default);
        Assert.True(outcome.Found);
    }

    [Fact]
    public async Task CancellationStopsBeforeAnotherGesture()
    {
        using var stop = new CancellationTokenSource();
        int attempts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new RequestCanvasSearch(3, 4, 10, 10)
            .RunAsync(new(-1, 0), new(0, -1), (_, distance) =>
            {
                attempts++;
                stop.Cancel();
                return Task.FromResult(new Reading(RoadmapPan.Unlocated, null, distance));
            }, stop.Token));
        Assert.Equal(1, attempts);
    }
}
