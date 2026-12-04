using System.IO;
using GGEA.App.Automation;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>回归单次手势未生效、稀疏节点被当作边界以及等亮度彩色节点位移。</summary>
public sealed class RoadmapDragBoundaryTests
{
    [Fact]
    [Trait("Category", "Smoke")]
    public async Task ElasticEdge_SettlesBeforeAdvancingToNextColumn()
    {
        var temp = Directory.CreateTempSubdirectory("ggea-roadmap-rebound-");
        try
        {
            var template = Path.Combine(temp.FullName, "unit.png");
            File.WriteAllBytes(template, ImageCodec.EncodePng(TestImageFactory.CreateBgra(40, 30, 240), 40, 30));
            byte[] Frame(int x, bool target = false)
            {
                var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
                PaintBlue(pixels, x);
                if (target) TestImageFactory.PasteBlock(pixels, 1920, 40, 30, 810, 510, 240);
                return ImageCodec.EncodePng(pixels, 1920, 1080);
            }
            var origin = Frame(600);
            var stretched = Frame(900);
            var nextColumn = Frame(450, true);
            var adb = new FakeAdbService(origin);
            int seenGestures = 0;
            adb.ScreenshotProvider = () =>
            {
                if (adb.Swipes.Count == 0) return origin;
                var gesture = adb.Swipes.Last();
                if (gesture.X2 < gesture.X1) return nextColumn;
                var released = seenGestures != adb.Swipes.Count;
                seenGestures = adb.Swipes.Count;
                return released && gesture.X2 > gesture.X1 ? stretched : origin;
            };
            var log = new TestLog();
            using var automation = new AutomationService(adb, new TemplateMatcher(), log);
            var service = new DevelopService(automation, log);
            Assert.NotNull(await service.FindOnRoadmapAsync("test", template, "", maxDragsPerDirection: 4, preferLeftEdge: true));
            Assert.Equal(2, adb.Swipes.Count(s => s.X2 > s.X1));
            Assert.Single(adb.Swipes, s => s.X2 < s.X1);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    [Trait("Category", "Smoke")]
    public void CoverageDoesNotRenewOnReturnToPreviousViewOrAnEmptyLeadingStrip()
    {
        byte[] Frame(int y, bool centerOnly = false)
        {
            var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
            TestImageFactory.PasteColoredBlock(pixels, 1920, 130, 110, centerOnly ? 900 : 410, y, 230, 190, 80);
            return ImageCodec.EncodePng(pixels, 1920, 1080);
        }
        var coverage = new RoadmapMotion.RequestCoverage();
        var start = Frame(320);
        coverage.RememberStart(start);
        Assert.True(coverage.EnteredNewView(Frame(710), true, 230));
        Assert.False(coverage.EnteredNewView(start, true, 230));
        Assert.False(coverage.EnteredNewView(Frame(711), true, 230));
        Assert.False(coverage.EnteredNewView(Frame(520, centerOnly: true), true, 230));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 2)]
    [Trait("Category", "Smoke")]
    public async Task ProductiveRequestAxisReachesTargetBeyondTwelveDragsUnlessExplicitlyLimited(bool vertical, int limit)
    {
        var template = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        try
        {
            File.WriteAllBytes(template, ImageCodec.EncodePng(TestImageFactory.CreateBgra(40, 30, 240), 40, 30));
            var frames = Enumerable.Range(0, 15).Select(step =>
            {
                var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
                for (int node = 0; node <= 30; node++)
                {
                    int axis = (vertical ? 140 : 400) + (step - node + 10) * 160;
                    int cross = 430 + node * 113 % 390;
                    int x = vertical ? cross : axis;
                    int y = vertical ? axis : cross;
                    if (x < 360 || x + 98 >= 1920 || y < 100 || y + 98 >= 1080) continue;
                    TestImageFactory.PasteColoredBlock(pixels, 1920, 96, 89, x, y, 150, 180, 35);
                    TestImageFactory.PasteColoredBlock(pixels, 1920, 23 + node % 17, 31, x + 10, y + 9, 25, 20, 80);
                }
                if (step == 14) TestImageFactory.PasteBlock(pixels, 1920, 40, 30, 890, 500, 240);
                return ImageCodec.EncodePng(pixels, 1920, 1080);
            }).ToArray();
            var adb = new FakeAdbService(frames[0]);
            adb.ScreenshotProvider = () => limit > 0 && adb.Swipes.Any(s => s.X1 != s.X2)
                ? frames[14] : frames[Math.Min(adb.Swipes.Count, 14)];
            var log = new TestLog();
            using var automation = new AutomationService(adb, new TemplateMatcher(), log);
            var match = await new DevelopService(automation, log).FindOnRoadmapCoreAsync("test", template, "", limit,
                100, .86, "", .84, default, true, DevelopmentMaps.Get(vertical ? "3700" : "4300"));
            Assert.NotNull(match);
            Assert.Equal(limit > 0 ? limit + 1 : 14, adb.Swipes.Count);
            Assert.All(adb.Swipes.Take(limit > 0 ? limit : 14), s => Assert.True(vertical ? s.Y2 > s.Y1 : s.X2 > s.X1));
            if (limit > 0) Assert.True(adb.Swipes[^1].X1 != adb.Swipes[^1].X2);
        }
        finally { File.Delete(template); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Smoke")]
    public async Task RequestChangesAxisWhenSameDirectionKeepsReportingMovement(bool ironBloodedRequest)
    {
        var temp = Directory.CreateTempSubdirectory("ggea-roadmap-direction-");
        try
        {
            var template = Path.Combine(temp.FullName, "unit.png");
            File.WriteAllBytes(template, ImageCodec.EncodePng(TestImageFactory.CreateBgra(40, 30, 240), 40, 30));
            var frames = Enumerable.Range(0, 13).Select(index =>
            {
                var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
                PaintBlue(pixels, 520 + 80 * index);
                return ImageCodec.EncodePng(pixels, 1920, 1080);
            }).ToArray();
            var adb = new FakeAdbService(frames[0]);
            var targetPixels = TestImageFactory.CreateBgra(1920, 1080, 20);
            TestImageFactory.PasteBlock(targetPixels, 1920, 40, 30, 810, 510, 240);
            var nextColumn = ImageCodec.EncodePng(targetPixels, 1920, 1080);
            adb.ScreenshotProvider = () => adb.Swipes.Any(s => s.Y1 != s.Y2)
                ? nextColumn : frames[Math.Min(adb.Swipes.Count, 12)];
            var log = new TestLog();
            using var automation = new AutomationService(adb, new TemplateMatcher(), log);
            var match = await new DevelopService(automation, log).FindOnRoadmapCoreAsync("test", template, "", 0,
                700, .86, "", .84, default, true, ironBloodedRequest ? DevelopmentMaps.Get("4300") : null);
            Assert.NotNull(match);
            if (!ironBloodedRequest) Assert.Contains(log.Entries, e => e.Message.Contains("未确认左边界"));
            Assert.InRange(adb.Swipes.Count(s => s.X2 > s.X1), 1, ironBloodedRequest ? 6 : 12);
            var vertical = Assert.Single(adb.Swipes, s => s.Y1 != s.Y2);
            Assert.Equal(ironBloodedRequest, vertical.Y2 < vertical.Y1);
            Assert.Empty(adb.Taps);
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData("3700")]
    [InlineData("1750")]
    [Trait("Category", "Smoke")]
    public async Task RequestTurnsOnEmptyGridWithoutRepeatingTheFailedDirection(string series)
    {
        var temp = Directory.CreateTempSubdirectory("ggea-roadmap-grid-");
        try
        {
            var template = Path.Combine(temp.FullName, "unit.png");
            File.WriteAllBytes(template, ImageCodec.EncodePng(TestImageFactory.CreateBgra(40, 30, 240), 40, 30));
            byte[] Frame(bool hasNode, bool hasTarget, int lineX)
            {
                var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
                TestImageFactory.PasteColoredBlock(pixels, 1920, 1560, 980, 360, 100, 10, 62, 72);
                TestImageFactory.PasteColoredBlock(pixels, 1920, 4, 980, lineX, 100, 200, 220, 255);
                if (hasNode) PaintBlue(pixels, 620);
                if (hasTarget) TestImageFactory.PasteBlock(pixels, 1920, 40, 30, 810, 510, 240);
                return ImageCodec.EncodePng(pixels, 1920, 1080);
            }
            var start = Frame(true, false, 700);
            var blankA = Frame(false, false, 900);
            var blankB = Frame(false, false, 930);
            var target = Frame(true, true, 700);
            Assert.True(RoadmapMotion.IsEmptyGrid(ImageCodec.DecodePng(blankA)));
            Assert.False(RoadmapMotion.IsEmptyGrid(ImageCodec.DecodePng(start)));
            var adb = new FakeAdbService(start);
            int reads = 0;
            adb.ScreenshotProvider = () => adb.Swipes.Count == 0 ? start :
                adb.Swipes[^1].X2 > adb.Swipes[^1].X1 ? target : reads++ % 2 == 0 ? blankA : blankB;
            var log = new TestLog();
            using var automation = new AutomationService(adb, new TemplateMatcher(), log);
            var match = await new DevelopService(automation, log).FindOnRoadmapCoreAsync("test", template, "", 0,
                100, .86, "", .84, default, true, DevelopmentMaps.Get(series));
            Assert.NotNull(match);
            Assert.Equal(2, adb.Swipes.Count);
            Assert.True(adb.Swipes[0].Y2 > adb.Swipes[0].Y1);
            Assert.True(adb.Swipes[1].X2 > adb.Swipes[1].X1);
            Assert.Empty(adb.Taps);
        }
        finally { temp.Delete(true); }
    }

    /// <summary>第一次扫描手势未改变截图时，应在画布另一位置有限重试，而非立即换行。</summary>
    [Fact]
    public async Task FirstScanGestureIgnored_RetriesAtAnotherOrigin()
    {
        await SearchAsync(100, 100, 900, 450, 2);
    }

    /// <summary>新出现的小节点可能落在差异容差内，判断边界前仍必须检查目标。</summary>
    [Fact]
    public async Task SparseTargetOnStationaryFrame_IsInspectedBeforeChangingDirection()
    {
        await SearchAsync(40, 30, 758, 398, 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InitialAlignment_UsesLocalMotionOrConfirmedEdgeWithoutRestart(bool nodeMoves)
    {
        var temp = Directory.CreateTempSubdirectory("ggea-empty-roadmap-");
        try
        {
            var template = Path.Combine(temp.FullName, "unit.png");
            File.WriteAllBytes(template, ImageCodec.EncodePng(TestImageFactory.CreateBgra(40, 30, 240), 40, 30));
            // 起点没有可追踪内容。节点出现后，覆盖相邻画面能测到移动以及连续静止两种恢复路径。
            var fake = new FakeAdbService([]);
            fake.ScreenshotProvider = () =>
            {
                var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
                if (fake.Swipes.Count > 0) PaintBlue(pixels, nodeMoves && fake.Swipes.Count > 1 ? 1200 : 600);
                if (fake.Swipes.Count >= (nodeMoves ? 3 : 4)) TestImageFactory.PasteBlock(pixels, 1920, 40, 30, 810, 510, 240);
                return ImageCodec.EncodePng(pixels, 1920, 1080);
            };
            var log = new TestLog();
            using var automation = new AutomationService(fake, new TemplateMatcher(), log);
            var service = new DevelopService(automation, log);
            Assert.NotNull(await service.FindOnRoadmapAsync("test", template, "", preferLeftEdge: true));
            Assert.Contains(log.Entries, e => e.Message.Contains(nodeMoves ? "初始定位已确认同向移动" : "初始定位已连续两次确认静止"));
            Assert.DoesNotContain(log.Entries, e => e.Message.Contains("重新对齐边界"));
            Assert.Equal(!nodeMoves, fake.Swipes.Last().Y2 != fake.Swipes.Last().Y1);
            Assert.Empty(fake.Taps);
        }
        finally { temp.Delete(true); }
    }

    /// <summary>用手势驱动截图，不用预排帧掩盖实际扫描方向；只清理测试自己的目录。</summary>
    private static async Task SearchAsync(int width, int height, int x, int y, int scansBeforeTarget)
    {
        var directory = Directory.CreateTempSubdirectory("ggea-boundary-");
        try
        {
            var template = Path.Combine(directory.FullName, "unit.png");
            File.WriteAllBytes(template, ImageCodec.EncodePng(TestImageFactory.CreateBgra(width, height, 200), width, height));
            var empty = ImageCodec.EncodePng(TestImageFactory.CreateBgra(1920, 1080, 20), 1920, 1080);
            var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
            TestImageFactory.PasteBlock(pixels, 1920, width, height, x, y, 200);
            var target = ImageCodec.EncodePng(pixels, 1920, 1080);
            var adb = new FakeAdbService(empty);
            adb.ScreenshotProvider = () => adb.Swipes.Count(s => s.X2 < s.X1) >= scansBeforeTarget ? target : empty;
            var service = new DevelopService(new AutomationService(adb, new TemplateMatcher(), new TestLog()), new TestLog());

            var match = await service.FindOnRoadmapAsync("device", template, "", maxDragsPerDirection: 3, dragDurationMs: 100);

            Assert.NotNull(match);
            Assert.Equal(x + width / 2, match.CenterX);
            Assert.Equal(y + height / 2, match.CenterY);
            var scans = adb.Swipes.Where(s => s.X2 < s.X1).ToArray();
            Assert.Equal(scansBeforeTarget, scans.Length);
            if (scans.Length == 2) Assert.NotEqual(scans[0].Y1, scans[1].Y1);
            Assert.DoesNotContain(adb.Swipes, s => s.Y2 < s.Y1); // 找到目标后不能继续换行。
            Assert.Empty(adb.Taps);
            Assert.Empty(adb.PinchInDurations);
        }
        finally { directory.Delete(true); }
    }

    /// <summary>蓝色节点与深色背景的灰度相近，RGB 明显变化仍应表示画布移动。</summary>
    [Fact]
    public void ColoredNodeMovement_WithSimilarLuminance_IsNotBoundary()
    {
        var before = TestImageFactory.CreateBgra(1920, 1080, 20);
        var after = (byte[])before.Clone();
        PaintBlue(before, 600);
        PaintBlue(after, 1200);
        var first = ImageCodec.EncodePng(before, 1920, 1080);
        var next = ImageCodec.EncodePng(after, 1920, 1080);
        Assert.InRange(RoadmapMotion.Measure(first, next, 850, 0), 596, 604);
        Assert.Equal(0, RoadmapMotion.Measure(first, next, -850, 0));
        Assert.Equal(0, RoadmapMotion.Measure(first, next, 0, 250));
    }

    // 用雷电、蓝叠的实机节点裁片拼成两幅画布，分别复核同一组节点平移和不同节点出现在同一位置。
    [Fact]
    public void OverlapRequiresThreeConsistentRealPatches()
    {
        byte[] Canvas(string[] names, int shift)
        {
            var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
            for (int i = 0; i < names.Length; i++)
            {
                var path = Path.Combine(AppContext.BaseDirectory, "Fixtures/Roadmap", names[i] + ".png");
                var tile = ImageCodec.DecodePng(File.ReadAllBytes(path));
                int fromX = (tile.Width - 116) / 2, fromY = (tile.Height - 96) / 2;
                int left = 540 + 350 * i + shift, top = 538;
                for (int y = 0; y < 96; y++)
                    Buffer.BlockCopy(tile.Bgra, ((fromY + y) * tile.Width + fromX) * 4,
                        pixels, ((top + y) * 1920 + left) * 4, 116 * 4);
            }
            return ImageCodec.EncodePng(pixels, 1920, 1080);
        }
        string[] nodes = ["before", "target", "bluestacks_small"];
        var original = Canvas(nodes, 0);
        Assert.True(RoadmapMotion.OverlapsScannedView(original, Canvas(nodes, 24), 100, 0));
        Assert.False(RoadmapMotion.OverlapsScannedView(original,
            Canvas(["before", "target", "bluestacks_other_gundam"], 24), 100, 0));
    }

    /// <summary>生成有明确色差、却几乎没有亮度差的节点，隔离边界比较的灰度缺陷。</summary>
    private static void PaintBlue(byte[] pixels, int left)
    {
        for (var y = 450; y < 590; y++)
        for (var x = left; x < left + 140; x++)
        {
            var offset = (y * 1920 + x) * 4;
            pixels[offset] = 200;
            pixels[offset + 1] = 0;
            pixels[offset + 2] = 0;
        }
    }
}
