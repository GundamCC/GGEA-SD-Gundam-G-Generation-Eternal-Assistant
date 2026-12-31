using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using OpenCvSharp;
using Xunit.Abstractions;

namespace GGEA.Tests;

public class DevelopmentDistanceTests(ITestOutputHelper output)
{
    private sealed record SavedFrame(string File, string Series, string Unit, int X, int Y, string Expected);
    private sealed class EndOfFrame : Exception;

    // 实机截图留在用户本地。已确认预览的坐标、旧版错选的坐标与行进中的参照分别重放。
    [Fact]
    public async Task SavedDeviceFramesKeepProvenSelectionsAndRejectRecordedLookalikes()
    {
        var manifest = Environment.GetEnvironmentVariable("GGEA_TEST_DEVELOPMENT_DISTANCE_FRAMES");
        if (string.IsNullOrEmpty(manifest)) return;
        var frames = JsonSerializer.Deserialize<SavedFrame[]>(File.ReadAllBytes(manifest))!;
        Assert.NotEmpty(frames);
        foreach (var item in frames)
        {
            var diagram = DevelopmentMaps.Get(item.Series).Diagrams.Single(d => d.Tab == 1);
            var target = diagram.Nodes!.Single(n => n.UnitId == item.Unit);
            var raw = File.ReadAllBytes(item.File);
            var png = GameResolution.ReadPng(raw).Normalize(raw);
            var image = ImageCodec.DecodePng(png);
            if (item.Expected is "visible-card" or "missing-card" or "not-listed")
            {
                var card = new DevelopmentSeriesLogo(item.Series).Find(image, default);
                if (item.Expected == "visible-card") Assert.True(card is { } found && Math.Abs(found.CenterX - item.X) < 15 &&
                    Math.Abs(found.CenterY - item.Y) < 20, item.File);
                else Assert.Null(card);
#if DEBUG
                if (item.Expected == "not-listed")
                    Assert.True(DevelopmentSeriesNavigator.EventCardAbsent(item.Series, image, default), item.File);
#endif
                continue;
            }
            if (item.Expected is "right-preview" or "wrong-preview")
            {
                using var portraits = new DevelopmentPreviewPortraits(DevelopmentRequestIndex.BaselineUnitIds);
                Assert.Equal(item.Expected == "right-preview", portraits.Identify(image, default).Accepts(target.UnitId));
                continue;
            }
            Assert.Equal(diagram.Id, DevelopmentMinimap.Identify(image, default)?.Diagram);
            if (item.Expected is "found" or "rejected" or "inspect" or "drag-right" or "drag-down")
            {
                var adb = new FakeAdbService(png);
                adb.ScreenshotFailure = _ => new EndOfFrame();
                using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog());
                TemplateMatchResult? hit = null;
                try
                {
                    hit = await new DevelopService(automation, new TestLog(), true).FindOnRoadmapCoreAsync("replay",
                        ConfigService.ResolvePath($"resources/templates/develop/dev_unit/{target.Sprite}.png"), "", 0, 350,
                        .86, "", .84, default, true, DevelopmentMaps.Get(item.Series), diagram, target.UnitId, initialFrame: png,
                        detailInspection: item.Expected == "inspect" ? new() : null);
                }
                catch (EndOfFrame) { } // 静态的原始帧到此结束，不能伪造后续游戏画面。
                if (item.Expected is "drag-right" or "drag-down")
                {
                    Assert.Null(hit);
                    var drag = Assert.Single(adb.Swipes);
                    bool right = item.Expected == "drag-right";
                    Assert.Equal(0, right ? drag.Y2 - drag.Y1 : drag.X2 - drag.X1);
                    Assert.InRange(right ? drag.X2 - drag.X1 : drag.Y2 - drag.Y1, item.X, item.Y);
                }
                else
                {
                    bool same = hit is not null && Math.Abs(hit.CenterX - item.X) <= 55 && Math.Abs(hit.CenterY - item.Y) <= 55;
                    Assert.True(same == (item.Expected != "rejected"), item.File);
                }
            }
            else
            {
                Assert.Equal("anchor", item.Expected);
                using var locator = new DevelopmentLandmarks(diagram);
                var view = locator.Observe(image, target, default);
                Assert.Null(view.Target);
                Assert.True(view.Anchor is { } h && h.Node.Column == item.X && h.Node.Row == item.Y,
                    $"实际参照 {view.Anchor?.Node}，文件 {item.File}");
                var plan = new DevelopmentRoutePlan(target);
                plan.Locate(view.Anchor!);
                output.WriteLine($"{diagram.Id} ({item.X},{item.Y}) → ({target.Column},{target.Row}), {plan.EstimatedDrags} 次");
            }
        }
    }

#if DEBUG
    [Fact]
    public void StrikeDaggerReplaySeedIncludesAllFourFailedRequestsInFirstSeven()
    {
        // 委托总数影响洗牌结果，保留四次先锋式失败回放的原始位置。
        var tasks = DevelopmentRequestIndex.PreviewCases(390683645);
        Assert.Equal(147, tasks.Length);
        Assert.Equal(new[] { "request-1130000320015", "request-1130000170015", "request-1130000170005", "request-1130000170009" },
            new[] { tasks[0].Id, tasks[2].Id, tasks[3].Id, tasks[6].Id });
    }
#endif

    [Theory]
    [InlineData(68)]
    [InlineData(89)]
    [InlineData(91)]
    [InlineData(102)]
    [InlineData(100)]
    public async Task StrikeDaggerReframesCoveredNodesBeforeSelecting(int number)
    {
        var directory = Environment.GetEnvironmentVariable("GGEA_TEST_STRIKE_DAGGER_RUN");
        if (string.IsNullOrEmpty(directory)) return;
        byte[] Frame(int index, string stage)
        {
            var raw = File.ReadAllBytes(Directory.GetFiles(directory, $"{index:000}-*-{stage}.png").Single());
            return GameResolution.ReadPng(raw).Normalize(raw);
        }
        var success = Frame(100, "map-1");
        var initial = number == 100 ? success : Frame(number, "failed");
        var adb = new FakeAdbService(initial);
        // 原报告没有手势后的录像。只有把顶部遮挡向下移开后才提供真实成功帧。
        var centered = number == 89 ? Frame(68, "failed") : initial;
        if (number != 100)
        {
            var correction = DevelopmentNodeLayout.RevealTopRow(ImageCodec.DecodePng(centered), default);
            Assert.True(correction is { Y: > 0 }, $"第 {number} 项的顶部机体应向下移入视野");
        }
        adb.ScreenshotProvider = () => adb.Swipes.Any(s => s.Y2 > s.Y1) ? success :
            adb.Swipes.Any(s => s.X2 < s.X1) ? centered : initial;
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        var map = DevelopmentMaps.Get("3000");
        var diagram = map.Diagrams.Single(d => d.Tab == 1);
        var target = diagram.Nodes!.Single(n => n.UnitId == "1300003600");
        var hit = await new DevelopService(automation, new TestLog(), true).FindOnRoadmapCoreAsync("replay",
            ConfigService.ResolvePath($"resources/templates/develop/dev_unit/{target.Sprite}.png"), "", 0, 350,
            .86, "", .84, default, true, map, diagram, target.UnitId, initialFrame: initial,
            settleDraggedSelection: true, detailInspection: new());
        Assert.NotNull(hit);
        Assert.InRange(hit.CenterX, 394, 434);
        Assert.InRange(hit.CenterY, 431, 471);
        Assert.Equal(number != 100, adb.Swipes.Any(s => s.Y2 > s.Y1));
    }

    [Fact]
    public void AllOrdinaryDiagramsHaveReferencesForEveryCoordinate()
    {
        using var art = ZipFile.OpenRead(ConfigService.ResolvePath("resources/data/development_landmarks.zip"));
        var diagrams = DevelopmentMaps.All.Values.SelectMany(m => m.Diagrams).Where(d => !d.Ultimate).ToArray();
        Assert.Equal(45, diagrams.Length);
        var sprites = diagrams.SelectMany(d => d.Nodes!).Select(n => n.Sprite).Distinct().ToArray();
        Assert.Equal(842, sprites.Length);
        Assert.Equal(sprites.Length, art.Entries.Count);
        foreach (var key in sprites) Assert.NotNull(art.GetEntry(key + ".webp"));
    }

    [Fact]
    public void CountPlateBelowRewardBarRevealsArtworkWithoutAuthorizingAClick()
    {
        var diagram = DevelopmentMaps.Get("3000").Diagrams.Single(d => d.Tab == 1);
        using var screen = new Mat(1080, 1920, MatType.CV_8UC4, new Scalar(80, 60, 28, 255));
        var count = new Rect(1346, 320, 140, 50);
        Cv2.Rectangle(screen, count, new Scalar(22, 24, 38, 255), -1);
        Cv2.Rectangle(screen, count, new Scalar(108, 115, 122, 255), 2);
        Cv2.PutText(screen, "x0", new Point(1370, 355), HersheyFonts.HersheySimplex, 1.1, Scalar.White, 2);
        var target = diagram.Nodes!.Single(n => n.UnitId == "1300003600");
        var frame = ImageCodec.DecodePng(screen.ToBytes(".png"));
        Assert.Null(DevelopmentNodeLayout.Match(frame, diagram, target.UnitId, "", default, out var reveal));
        Assert.True(reveal is { X: 0, Y: > 230 and < 310 });
    }

    [Fact]
    public void FirstColumnCoveredBySidebarUsesShortApproachAfterRebound()
    {
        var target = new DevelopmentNode("tank", "tank", 0, 2);
        var neighbor = new DevelopmentNode("fighter", "fighter", 2, 2);
        // 雷电战车失败帧中邻机在 (728,393)，每格 267 像素，目标中心藏在侧栏内。
        var at = new DevelopmentLandmarks.Hit(neighbor, new(new(644, 350, 168, 86), .92), 267d / 210);
        var plan = new DevelopmentRoutePlan(target);
        plan.Locate(at);
        var first = plan.Next()!.Value;
        Assert.Equal(0, first.Y);
        Assert.InRange(first.X, 300, 440);
        plan.Advance(first, -90, true, at);
        var next = plan.Next()!.Value;
        Assert.InRange(next.X, 100, first.X / 2);
        Assert.Equal(0, next.Y);
    }

    [Fact]
    public void EveryBaselineIsReachableFromEachStudyNodeWithDifferentDragGains()
    {
        using var data = JsonDocument.Parse(File.ReadAllBytes(ConfigService.ResolvePath("resources/data/series_development_bases.json")));
        int paths = 0;
        foreach (var work in data.RootElement.EnumerateObject())
        {
            var diagram = DevelopmentMaps.Get(work.Name).Diagrams.Single(d => d.Id == work.Value.GetProperty("DiagramId").GetString());
            var nodes = diagram.Nodes!;
            var target = nodes.Single(n => n.UnitId == work.Value.GetProperty("UnitId").GetString());
            foreach (var start in nodes)
            foreach (double gain in new[] { .81, 1.31 })
            {
                const double scale = 1.32, pitch = scale * 210;
                double x = 970 - start.Column * pitch, y = 540 - start.Row * pitch;
                DevelopmentLandmarks.Hit At(DevelopmentNode n) => new(n,
                    new(new((int)Math.Round(x + n.Column * pitch) - 50, (int)Math.Round(y + n.Row * pitch) - 50, 100, 100), .94), scale);
                bool Visible(DevelopmentLandmarks.Hit hit) => RoadmapViewport.CanSelect(hit.Art.CenterX, hit.Art.CenterY);
                var plan = new DevelopmentRoutePlan(target);
                plan.Locate(At(start));
                Assert.Equal(target.Column - start.Column, plan.ColumnDelta);
                Assert.Equal(target.Row - start.Row, plan.RowDelta);
                int moves = 0, remaining = plan.EstimatedDrags;
                while (!Visible(At(target)))
                {
                    Assert.True(plan.Next() is not null && moves < remaining * 2 + 2, $"{work.Name} {start.UnitId} → {target.UnitId}");
                    var drag = plan.Next()!.Value;
                    x += drag.X * gain;
                    y += drag.Y * gain;
                    var anchor = nodes.Select(At).FirstOrDefault(Visible);
                    plan.Advance(drag, (int)Math.Round(drag.Distance * gain), false, anchor);
                    moves++;
                }
                paths++;
            }
        }
        output.WriteLine($"{paths} 条起点、目标与拖动增益组合");
    }

    [Theory]
    [InlineData("3700", 1920, 1080, 10, 4, 1.23)]
    [InlineData("3700", 1280, 720, 14, 6, .81)]
    [InlineData("1750", 1920, 1080, 6, 6, .87)]
    [InlineData("1750", 1280, 720, 6, 6, 1.18)]
    [InlineData("3700", 1280, 720, 0, 10, 1.07, true)]
    [InlineData("3700", 1920, 1080, -5, -3, 1.0, true)]
    [InlineData("4310", 1920, 1080, 14, 4, 1.15)]
    [InlineData("1620", 1280, 720, 12, 12, .84)]
    [InlineData("4300", 1280, 720, 18, 23, 1.07)]
    [InlineData("1440", 1920, 1080, 12, 0, .95)]
    public async Task FindsStudyTargetFromDistantCameraAcrossBlankCanvas(string series, int width, int height,
        int column, int row, double gain, bool startsBlank = false)
    {
        var work = DevelopmentMaps.Get(series);
        var diagram = work.Diagrams.Single(d => d.Tab == 1);
        var target = diagram.Nodes!.Single(n => n.Column == work.Column && n.Row == work.Row);
        var start = diagram.Nodes!.MinBy(n => Math.Abs(n.Column - column) + Math.Abs(n.Row - row))!;
        using var archive = ZipFile.OpenRead(ConfigService.ResolvePath("resources/data/development_landmarks.zip"));
        var templates = diagram.Nodes!.ToDictionary(n => n, n =>
        {
            using var entry = archive.GetEntry(n.Sprite + ".webp")!.Open();
            using var bytes = new MemoryStream();
            entry.CopyTo(bytes);
            using var original = Cv2.ImDecode(bytes.ToArray(), ImreadModes.Unchanged);
            return original.Resize(default, 1.31, 1.31);
        });
        try
        {
            const double pitch = 275;
            double originX = 870 - (startsBlank ? column : start.Column) * pitch;
            double originY = 512 - (startsBlank ? row : start.Row) * pitch;
            double boundaryX = Math.Max(1090, originX), boundaryY = Math.Max(550, originY);
            byte[] Render()
            {
                using var map = new Mat(1080, 1920, MatType.CV_8UC4, new Scalar(80, 65, 18, 255));
                foreach (var (node, sprite) in templates)
                {
                    var center = new Point(originX + node.Column * pitch, originY + node.Row * pitch);
                    if (!RoadmapViewport.CanSelect(center.X, center.Y)) continue;
                    var full = new Rect(center.X - sprite.Width / 2, center.Y - sprite.Height / 2, sprite.Width, sprite.Height);
                    var visible = full.Intersect(new Rect(360, 100, 1560, 980));
                    using var source = sprite[new Rect(visible.X - full.X, visible.Y - full.Y, visible.Width, visible.Height)];
                    using var area = map[visible];
                    using var alpha = source.ExtractChannel(3);
                    source.CopyTo(area, alpha);
                }
                var frame = ImageCodec.DecodePng(map.ToBytes(".png"));
                DevelopmentMapTests.DrawMinimap(frame, diagram);
                return ResolutionReplay.Png(ImageCodec.EncodePng(frame.Bgra, 1920, 1080), width, height);
            }
            var current = Render();
            if (startsBlank) Assert.True(RoadmapMotion.IsEmptyGrid(ImageCodec.DecodePng(current)));
            var adb = new FakeAdbService(current);
            int applied = 0, stale = 0;
            adb.ScreenshotProvider = () =>
            {
                if (applied == adb.Swipes.Count) return current;
                // 低帧率端在抬手后仍交付同一帧；位置由手势和设备实际增益决定。
                if (width == 1280 && stale++ % 2 == 0) return current;
                var d = adb.Swipes[applied++];
                Assert.True(RoadmapViewport.CanSelect(d.X1, d.Y1) && RoadmapViewport.CanSelect(d.X2, d.Y2));
                originX = Math.Clamp(originX + (d.X2 - d.X1) * gain, 870 - (diagram.Columns - 1) * pitch, boundaryX);
                originY = Math.Clamp(originY + (d.Y2 - d.Y1) * gain, 512 - (diagram.Rows - 1) * pitch, boundaryY);
                return current = Render();
            };
            var log = new TestLog();
            using var automation = new AutomationService(adb, new TemplateMatcher(), log);
            var timer = Stopwatch.StartNew();
            var hit = await new DevelopService(automation, log, true).FindOnRoadmapCoreAsync("replay",
                ConfigService.ResolvePath($"resources/templates/develop/dev_unit/{target.Sprite}.png"), "", 0, 350, .86, "", .84, default, true,
                DevelopmentMaps.Get(series), diagram, target.UnitId, initialFrame: current);
            Assert.True(hit is not null, string.Join("\n", log.Entries.Select(e => e.Message)));
            Assert.InRange(Math.Abs(hit.CenterX - (originX + target.Column * pitch)), 0, 8);
            Assert.InRange(Math.Abs(hit.CenterY - (originY + target.Row * pitch)), 0, 8);
            Assert.Contains(log.Entries, e => e.Message.Contains(startsBlank ? "相邻节点" : "预计拖动"));
            Assert.True(timer.Elapsed < DevelopmentSearchBudget.Limit);
            int gridSteps = (int)Math.Ceiling(Math.Abs(column - target.Column) * pitch / (1060 * gain)) +
                (int)Math.Ceiling(Math.Abs(row - target.Row) * pitch / (740 * gain));
            Assert.InRange(applied, 1, gridSteps + (startsBlank ? 8 : 4));
            output.WriteLine($"{series} {width}×{height}, {applied} 次拖动, {timer.Elapsed.TotalSeconds:F2} 秒");
            Assert.Empty(adb.Taps);
        }
        finally { foreach (var art in templates.Values) art.Dispose(); }
    }

    [Fact]
    public void SimilarUnitNeedsUniqueAppearanceOrAConsistentNeighbor()
    {
        var diagram = DevelopmentMaps.Get("3300").Diagrams.Single(d => d.Tab == 1);
        var target = diagram.Nodes!.Single(n => n.UnitId == "1330001800");
        var other = diagram.Nodes!.Single(n => n.Column == 4 && n.Row == 8);
        var neighbor = diagram.Nodes!.Single(n => n.Column == 2 && n.Row == 10);
        var same = new TemplateMatchResult(new(1420, 350, 200, 200), .85);
        DevelopmentLandmarks.Hit a = new(target, same, 1.3), b = new(other, same, 1.3);
        var ambiguous = DevelopmentLandmarks.Resolve([a, b], target);
        Assert.Null(ambiguous.Anchor);
        Assert.False(ambiguous.Allows(target, same));
        var view = DevelopmentLandmarks.Resolve([a, b, new(neighbor, new(new(874, 896, 200, 200), .78), 1.3)], target);
        Assert.NotNull(view.Anchor);
        Assert.Null(view.Target);
        Assert.False(view.Allows(target, same));
    }

    private static DevelopmentOffer SeedDestinyZakuOffer() => new("test", "3300", "1330001800", "渣古战士",
        "resources/templates/develop/dev_unit/ogk_g3300u01800.png", 1, 3500);

    [Fact]
    public async Task SeedDestinyZakuReplaysTheDragFromBehindTheSidebar()
    {
        // 仅本地读取原始诊断包。拖动前只能看到相似机，抬手与停稳后的两帧有不同光效。
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_ZAKU_ROADMAP_ZIP");
        if (string.IsNullOrEmpty(path)) return;
        using var zip = ZipFile.OpenRead(path);
        byte[] Frame(string name)
        {
            using var source = zip.GetEntry(name)!.Open();
            using var bytes = new MemoryStream();
            source.CopyTo(bytes);
            return bytes.ToArray();
        }
        var adb = new FakeAdbService(Frame("before-click.png")) { ScreenshotFailure = n => n > 3 ? new EndOfFrame() : null };
        adb.EnqueueScreenshots(Frame("after-click.png"), Frame("frame.png"));
        var title = ConfigService.ResolvePath("resources/templates/develop/title_develop.png");
        var request = DevelopConfirmationTests.Request() with { DevelopTitleTemplatePath = title };
        var offer = SeedDestinyZakuOffer();
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        await Assert.ThrowsAsync<EndOfFrame>(() => new DevelopService(auto, log, true).OpenRequestUnitAsync(
            "replay", offer, request, ConfigService.ResolvePath(offer.Template), title, default));
        var trace = string.Join("\n", log.Entries.Select(e => e.Message));
        output.WriteLine(trace);
        Assert.True(adb.Taps.Count == 1 && adb.Swipes.Count == 1, trace);
        Assert.True(adb.Swipes[0].X2 > adb.Swipes[0].X1);
        Assert.InRange(adb.Taps[0].X, 570, 580);
        Assert.InRange(adb.Taps[0].Y, 491, 501);
    }

    [Fact]
    public void SeedDestinyZakuReferenceNeedsAnIndependentNeighborAndTheTargetsRow()
    {
        var diagram = DevelopmentMaps.Get("3300").Diagrams.Single(d => d.Id == "133002");
        var target = diagram.Nodes!.Single(n => n.UnitId == "1330001800");
        DevelopmentLandmarks.Hit At(int column, int row, double score)
        {
            var node = diagram.Nodes!.Single(n => n.Column == column && n.Row == row);
            return new(node, new(new(575 + column * 128 - 60, 496 + (row - 2) * 128 - 45, 120, 90), score), 128d / 210);
        }
        var sameRow = At(6, 2, .80);
        var otherRow = At(8, 4, .92);
        Assert.Null(DevelopmentLandmarks.Resolve([sameRow], target).SameRowReference(target));
        Assert.Null(DevelopmentLandmarks.Resolve([otherRow, At(4, 6, .88)], target).SameRowReference(target));
        // 最清晰的参照位于另一排，缩放应以同排机体为准。
        var view = DevelopmentLandmarks.Resolve([otherRow, sameRow], target);
        Assert.Equal(otherRow, view.Anchor);
        Assert.Equal(sameRow, view.SameRowReference(target));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SeedDestinyZakuDoesNotSelectTheSharperGunnerInTheNextColumn(bool targetVisible)
    {
        var diagram = DevelopmentMaps.Get("3300").Diagrams.Single(d => d.Id == "133002");
        var target = diagram.Nodes!.Single(n => n.UnitId == "1330001800");
        var offer = SeedDestinyZakuOffer();
        var title = ConfigService.ResolvePath("resources/templates/develop/title_develop.png");
        var request = DevelopConfirmationTests.Request() with { DevelopTitleTemplatePath = title };
        using var archive = ZipFile.OpenRead(ConfigService.ResolvePath("resources/data/development_landmarks.zip"));
        var board = new ScreenImage { Width = 1920, Height = 1080, Bgra = TestImageFactory.CreateBgra(1920, 1080, 20) };
        DevelopmentMapTests.DrawMinimap(board, diagram);
        var header = ImageCodec.DecodePng(File.ReadAllBytes(title));
        for (int row = 0; row < header.Height; row++)
            Buffer.BlockCopy(header.Bgra, row * header.Width * 4, board.Bgra, ((19 + row) * 1920 + 219) * 4, header.Width * 4);
        var entry = ImageCodec.EncodePng(board.Bgra, 1920, 1080);

        // 入场后标题消失。只提供一帧机体，模拟远景下 N 型比右侧 R 型更模糊，二者外观分差不足。
        using var map = new Mat(1080, 1920, MatType.CV_8UC4, new Scalar(80, 65, 18, 255));
        foreach (var node in diagram.Nodes!.Where(n => n.Row == target.Row && n.Column <= 8))
        {
            if (node == target && !targetVisible) continue;
            using var source = archive.GetEntry(node.Sprite + ".webp")!.Open();
            using var bytes = new MemoryStream();
            source.CopyTo(bytes);
            using var native = Cv2.ImDecode(bytes.ToArray(), ImreadModes.Unchanged);
            using var sprite = native.Resize(default, .61, .61);
            using var mask = sprite.ExtractChannel(3);
            int x = 575 + node.Column * 128, y = node.Column switch { 0 => 496, 4 => 490, _ => 486 };
            using var region = map[new Rect(x - sprite.Width / 2, y - sprite.Height / 2, sprite.Width, sprite.Height)];
            sprite.CopyTo(region, mask);
        }
        using (var left = map[new Rect(400, 400, 375, 200)]) Cv2.GaussianBlur(left, left, new Size(0, 0), 2.4);
        var frame = ImageCodec.DecodePng(map.ToBytes(".png"));
        DevelopmentMapTests.DrawMinimap(frame, diagram);
        var adb = new FakeAdbService(entry) { ScreenshotFailure = n => n > 2 ? new EndOfFrame() : null };
        adb.EnqueueScreenshots(ImageCodec.EncodePng(frame.Bgra, 1920, 1080));
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        await Assert.ThrowsAsync<EndOfFrame>(() => new DevelopService(auto, log, true).OpenRequestUnitAsync(
            "replay", offer, request, ConfigService.ResolvePath(offer.Template), title, default, diagram));
        if (!targetVisible)
        {
            Assert.Empty(adb.Taps);
            return;
        }
        Assert.Empty(adb.Swipes);
        var tap = Assert.Single(adb.Taps);
        Assert.InRange(tap.X, 570, 580);
        Assert.InRange(tap.Y, 491, 501);
    }

#if DEBUG
    private sealed class TestClock : TimeProvider
    {
        internal long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    private sealed class TriggerDeadline : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(DevelopmentSearchBudget.Limit, dueTime);
            return base.CreateTimer(callback, state, TimeSpan.FromMilliseconds(15), period);
        }
    }

    [Fact]
    public async Task SearchDeadlinePreservesDeviceAndConnectionFailures()
    {
        var clock = new TestClock();
        Exception[] failures = [new ConnectionErrorException(), new GGEA.App.Device.AdbException("test"),
            new ScreenshotCaptureException("test", new IOException())];
        foreach (var failure in failures)
        {
            var observed = await Record.ExceptionAsync(() => DevelopmentSearchBudget.RunAsync<bool>(_ =>
            {
                clock.Milliseconds += 60_001;
                throw failure;
            }, default, clock));
            Assert.Same(failure, observed);
        }
    }

    [Fact]
    public async Task ExpirationStopsAnActiveObservationAndUserCancellationStaysDistinct()
    {
        static async Task<bool> Wait(CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return true;
        }
        await Assert.ThrowsAsync<TimeoutException>(() => DevelopmentSearchBudget.RunAsync(Wait, default, new TriggerDeadline()));
        using var manual = new CancellationTokenSource();
        manual.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DevelopmentSearchBudget.RunAsync(Wait, manual.Token));
    }

    [Fact]
    public async Task WholePreviewSearchRejectsLateSuccessAndContinuesWithANewBudget()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var report = new DevelopmentPreviewReport(root.FullName, "replay", null, 8, DevelopmentRequestIndex.PreviewCases(8)[..3]);
            var clock = new TestClock();
            await report.RunAsync((e, _) =>
            {
                clock.Milliseconds += e.Number == 1 ? 60_001 : e.Number == 2 ? 60_000 : 59_999;
                e.ObservedSeriesId = e.Task.Target.SeriesId;
                e.ObservedDiagramId = e.Task.DiagramId;
                e.Portrait = new(e.Task.Target.UnitId, 1, 1);
                foreach (var stage in new[] { "map-1", "detail-1", "preview" }) report.Screenshot(e, stage, [1]);
                return Task.CompletedTask;
            }, (_, token) => { Assert.False(token.IsCancellationRequested); return Task.FromResult(true); }, _ => { }, default, clock);
            Assert.Equal(new[] { "failed", "failed", "passed" }, report.Entries.Select(e => e.Status));
            Assert.All(report.Entries[..2], e => Assert.Contains("算法超时", e.Detail));
            Assert.Equal(1, report.Passed);
        }
        finally { root.Delete(true); }
    }
#endif
}
