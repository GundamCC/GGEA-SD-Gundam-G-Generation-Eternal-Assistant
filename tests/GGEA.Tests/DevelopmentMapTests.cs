using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public class DevelopmentMapTests
{
    internal static void DrawMinimap(ScreenImage frame, DevelopmentDiagram diagram)
    {
        using var image = OpenCvSharp.Mat.FromPixelData(frame.Height, frame.Width, OpenCvSharp.MatType.CV_8UC4, frame.Bgra);
        foreach (var node in diagram.Nodes!)
        {
            var at = new OpenCvSharp.Point((int)Math.Round(84 + node.Column * 250d / diagram.Columns),
                (int)Math.Round(714 + node.Row * 315d / (diagram.Rows + 1)));
            OpenCvSharp.Cv2.Circle(image, at, 7, new(238, 201, 87, 255), 2, OpenCvSharp.LineTypes.AntiAlias);
            OpenCvSharp.Cv2.Circle(image, at, 3, new(252, 239, 176, 255), -1);
        }
    }

    internal static ScreenImage Canvas(string fixture, int x, int y)
    {
        var patch = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Develop", fixture + ".png")));
        var frame = new ScreenImage { Width = 1920, Height = 1080, Bgra = TestImageFactory.CreateBgra(1920, 1080, 20) };
        Paste(frame, patch, x, y);
        return frame;
    }

    private static void Paste(ScreenImage frame, ScreenImage patch, int x, int y)
    {
        for (int i = 0; i < patch.Height; i++)
            Buffer.BlockCopy(patch.Bgra, i * patch.Width * 4, frame.Bgra, ((y + i) * frame.Width + x) * 4, patch.Width * 4);
    }

    internal static byte[] EmptyDiagram(DevelopmentMap map, string title, int selected, bool showBlock = false)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        TestImageFactory.PasteColoredBlock(pixels, 1920, 1560, 980, 360, 100, 10, 62, 72);
        var frame = new ScreenImage { Bgra = pixels, Width = 1920, Height = 1080 };
        Paste(frame, ImageCodec.DecodePng(File.ReadAllBytes(title)), 219, 19);
        foreach (var diagram in map.Diagrams.Where(d => d.Tab <= 2))
        {
            int y = 195 + (diagram.Tab - 1) * 155;
            using var art = OpenCvSharp.Cv2.ImRead(ConfigService.ResolvePath(diagram.Banner));
            using var scaled = art.Resize(new OpenCvSharp.Size(281, 107), interpolation: OpenCvSharp.InterpolationFlags.Area);
            Paste(frame, ImageCodec.DecodePng(scaled.ToBytes(".png")), 55, y);
            if (selected == diagram.Tab)
                TestImageFactory.PasteColoredBlock(pixels, 1920, 4, 60, 336, y + 24, 50, 200, 250);
        }
        if (showBlock) TestImageFactory.PasteBlock(pixels, 1920, 40, 30, 810, 510, 240);
        return ImageCodec.EncodePng(pixels, 1920, 1080);
    }

    private static HashSet<string> DevelopmentWorks()
    {
        var root = ConfigService.ResolvePath("resources/data/series_development_bases.json");
        using var data = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(root));
        return data.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet();
    }

    [Fact]
    [Trait("Category", "Smoke")]
    public void ShippedDevelopmentTargetsResolveToTheirOwnOrdinaryDiagramsAcrossAllWorks()
    {
        var works = DevelopmentWorks();
        var reached = new HashSet<string>();
        var directory = Path.GetDirectoryName(ConfigService.ResolvePath(BallFactoryService.UnitTemplate))!;
        foreach (var file in Directory.EnumerateFiles(directory, "ogk_*.png"))
        {
            var route = DevelopmentRequestIndex.RouteForTemplate(file);
            Assert.True(route.HasValue, file);
            var (series, id) = route.Value;
            var diagram = Assert.Single(DevelopmentMaps.Get(series).Diagrams, d => d.Id == id);
            Assert.False(diagram.Ultimate);
            var node = Assert.IsType<DevelopmentNode>(diagram.FindNode(Path.GetFileNameWithoutExtension(file), null));
            Assert.InRange(node.Column, 0, diagram.Columns - 1);
            Assert.InRange(node.Row, 0, diagram.Rows - 1);
            reached.Add(series);
        }
        Assert.True(works.SetEquals(reached));
        var external = Path.Combine(Path.GetTempPath(), Path.GetFileName(BallFactoryService.UnitTemplate));
        Assert.Null(DevelopmentRequestIndex.RouteForTemplate(external));
        // 终极分图中同一棋子可能用于多个开发阶段，必须用机体 ID 方能区分。
        var ultimate = DevelopmentMaps.Get("10").Diagrams.Single(d => d.Ultimate);
        Assert.Null(ultimate.FindNode("ogk_g7640u00200", null));
        Assert.Equal(4, ultimate.FindNode("ogk_g7640u00200", "1764000202")!.Column);
    }

    [Fact]
    public void ReconguistaUnitIconsCoverBothOrdinaryDiagrams()
    {
        var map = DevelopmentMaps.Get("4200");
        Assert.Equal(new[] { "142001", "142002" }, map.Diagrams.Select(d => d.Id));
        Assert.Equal(new[] { 23, 20 }, map.Diagrams.Select(d => d.Nodes!.Length));
        foreach (var diagram in map.Diagrams)
        foreach (var node in diagram.Nodes!)
        {
            var path = ConfigService.ResolvePath(DevelopmentRequestIndex.DeliveryTemplate(node.UnitId));
            Assert.Equal(node.Sprite + ".png", Path.GetFileName(path));
            Assert.True(File.Exists(path), path);
            Assert.Equal(("4200", diagram.Id), DevelopmentRequestIndex.RouteForTemplate(path));
        }
    }

    [Fact]
    [Trait("Category", "Smoke")]
    public async Task EveryOrdinaryNodeCanBeReachedFromTheLargestEmptyAreaOfItsDiagram()
    {
        foreach (var series in DevelopmentWorks())
        foreach (var diagram in DevelopmentMaps.Get(series).Diagrams.Where(d => !d.Ultimate))
        {
            var nodes = Assert.IsType<DevelopmentNode[]>(diagram.Nodes);
            Assert.NotEmpty(nodes);
            var occupied = nodes.Select(n => (X: n.Column, Y: n.Row)).ToHashSet();
            var cells = from x in Enumerable.Range(0, diagram.Columns)
                        from y in Enumerable.Range(0, diagram.Rows) select (X: x, Y: y);
            // 从离任何机体最远的位置出发。空白处撞到边缘也不给搜索器边界或位移提示。
            var start = cells.MaxBy(p => occupied.Min(n => Math.Abs(n.X - p.X) + Math.Abs(n.Y - p.Y)));
            foreach (var node in nodes)
            {
                var position = start;
                var target = (X: node.Column, Y: node.Row);
                if (position == target) continue;
                var directions = diagram.SearchDirections(target.X, target.Y);
                var search = new RequestCanvasSearch(diagram.Columns + 1, diagram.Rows + 1, 1, 1);
                int gestures = 0;
                var result = await search.RunAsync(directions.First, directions.Second, (dir, distance) =>
                {
                    Assert.InRange(++gestures, 1, 12 * (diagram.Columns + 2) * (diagram.Rows + 2));
                    var before = position;
                    position = (Math.Clamp(position.X + dir.X * distance, 0, diagram.Columns - 1),
                                Math.Clamp(position.Y + dir.Y * distance, 0, diagram.Rows - 1));
                    var state = position == target ? RoadmapPan.Found : !occupied.Contains(position) ? RoadmapPan.Blank :
                        position == before ? RoadmapPan.Edge : RoadmapPan.Sparse;
                    return Task.FromResult(new RequestCanvasSearch.Reading(state, state == RoadmapPan.Sparse ? 1 : null, distance));
                }, default);
                Assert.True(result.Found && position == target, $"Series {series}, diagram {diagram.Id}, unit {node.UnitId}, from {start} to {target}");
            }
        }
    }

    [Fact]
    public async Task LegacyDiagramWithoutLayoutKeepsTheLeftBaselineSearch()
    {
        const string sprite = "ogk_g0310u01900";
        var target = RoadmapShortcutTests.Frame((sprite, 1.3, 760));
        var start = RoadmapShortcutTests.Frame();
        var adb = new FakeAdbService(start);
        adb.ScreenshotProvider = () => adb.Swipes.Count == 0 ? start : target;
        var legacy = new DevelopmentMap("", [new("203301", 1, false, "")], 0, 2);
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        var hit = await new DevelopService(auto, log, true).FindOnRoadmapCoreAsync("test",
            ConfigService.ResolvePath($"resources/templates/develop/dev_unit/{sprite}.png"), "", 0,
            100, .86, "", .84, default, preferLeftEdge: true, requestMap: legacy);
        Assert.NotNull(hit);
        var swipe = Assert.Single(adb.Swipes);
        Assert.True(swipe.X2 > swipe.X1);
        Assert.Equal(swipe.Y1, swipe.Y2);
        Assert.Empty(adb.Taps);
    }

    [Theory]
    [InlineData("330", 1, "ogk_g0310u01900", 0, 0)]
    [InlineData("10", 2, "ogk_g0010u01400", 2, 2)]
    [InlineData("10", 1, "ogk_g0010u00700", 0, 2)]
    public async Task DailyDevelopmentUsesTheSelectedDiagramFromTheWorkList(string series, int tab, string sprite, int goalX, int goalY)
    {
        var title = ConfigService.ResolvePath("resources/templates/develop/title_develop.png");
        var firstCard = ConfigService.ResolvePath("resources/templates/develop/dev_0079.png");
        var map = DevelopmentMaps.Get(series);
        var list = series == "330" ? Canvas("thunderbolt_band_flower_card", 461, 440) : Canvas("ld-original-gundam-first-row", 100, 130);
        var header = ConfigService.ResolvePath("resources/templates/develop/series_list_header.png");
        Paste(list, ImageCodec.DecodePng(File.ReadAllBytes(header)), 700, 145);
        var workList = ImageCodec.EncodePng(list.Bgra, 1920, 1080);
        var idle = EmptyDiagram(map, title, tab == 1 ? 2 : 1);
        var selected = EmptyDiagram(map, title, tab);
        var target = RoadmapShortcutTests.Frame((sprite, 1.3, 760));
        int x = 1, y = 1, processed = 0, appearances = 0;
        var adb = new FakeAdbService(workList);
        adb.ScreenshotProvider = () =>
        {
            if (adb.Taps.Count < 2) return workList;
            if (adb.Taps.Count == 2 && map.Diagrams.Length > 1) return idle;
            while (processed < adb.Swipes.Count)
            {
                var s = adb.Swipes[processed++];
                x = Math.Clamp(x - Math.Sign(s.X2 - s.X1), 0, 2);
                y = Math.Clamp(y - Math.Sign(s.Y2 - s.Y1), 0, 2);
            }
            return (x, y) == (goalX, goalY) && ++appearances == 1 ? target : selected;
        };
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        var service = new DevelopService(auto, log, fixedUnitScales: true);
        var hit = await service.FindAndTapMsAsync("test",
            new() { Anchors = [new() { Name = "navDevelop", X = 600, Y = 900, Width = 100, Height = 100 }] },
            new() { Anchors = [new() { Name = "firstRoadmap", X = 450, Y = 240, Width = 420, Height = 250 },
                new() { Name = "developTitle", X = 200, Y = 0, Width = 650, Height = 150 }] },
            firstCard, ConfigService.ResolvePath($"resources/templates/develop/dev_unit/{sprite}.png"), "", title,
            maxDragsPerDirection: 3, dragDurationMs: 100, stepDelayMs: 0, networkSettleDelayMs: 0);
        Assert.NotNull(hit);
        Assert.Equal(1, appearances);
        Assert.Equal(2, adb.Swipes.Count);
        Assert.Equal(map.Diagrams.Length > 1 ? 4 : 3, adb.Taps.Count);
        if (series == "10")
        {
            Assert.InRange(adb.Taps[1].X, 561, 575);
            Assert.InRange(adb.Taps[1].Y, 335, 349);
        }
        if (map.Diagrams.Length > 1)
            Assert.InRange(adb.Taps[2].Y, 225 + 155 * (tab - 1), 270 + 155 * (tab - 1));
        Assert.Equal((hit.CenterX, hit.CenterY), adb.Taps[^1]);
        Assert.InRange(hit.CenterX, 760, 1090);
        Assert.Contains(log.Entries, e => e.Message.Contains(map.Diagrams.Single(d => d.Tab == tab).Id));
    }

    [Fact]
    public void DeliveryPreviewNeedsSingleUnitCountAfterRoadmapMatch()
    {
        var frame = Canvas("mumu-heart-preview-quantity", 1424, 809);
        var title = ConfigService.ResolvePath("resources/templates/develop/delivery/preview.png");
        Paste(frame, ImageCodec.DecodePng(File.ReadAllBytes(title)), 879, 65);
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        using var auto = new AutomationService(new FakeAdbService([]), new TemplateMatcher(), log);
        var service = new DeliveryDevelopmentService(auto, log, ocr);
        Assert.True(service.ReadPreview(frame, default));
        TestImageFactory.PasteColoredBlock(frame.Bgra, frame.Width, 54, 55, 1424, 809, 128, 128, 128);
        Assert.Null(service.ReadPreview(frame, default));
    }

    [Fact]
    public void OriginalGundamLogoMatchesVisibleLdPlayerCard()
    {
        var frame = Canvas("ld-original-gundam-first-row", 100, 130);
        var hit = new DevelopmentSeriesLogo("10").Find(frame, default);
        Assert.NotNull(hit);
        Assert.InRange(hit.Value.CenterX, 561, 575);
        Assert.InRange(hit.Value.CenterY, 335, 349);
    }

    [Fact]
    public void SeedDestinyBaselineStartsTowardsItsNearTopRow()
    {
        var diagram = DevelopmentMaps.Get("3300").Diagrams.Single(d => d.Id == "133002");
        var target = diagram.Nodes!.Single(n => n.UnitId == "1330001800");
        var (first, second) = diagram.SearchDirections(target.Column, target.Row, baseline: true);
        Assert.Equal(new RequestCanvasSearch.Step(-1, 0), first);
        Assert.Equal(new RequestCanvasSearch.Step(0, -1), second);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CharacterDevelopment_FirstTabUsesFixedPositionAfterPageEntry(bool entered)
    {
        var title = ConfigService.ResolvePath("resources/templates/develop/title_develop.png");
        var frame = new ScreenImage { Width = 1920, Height = 1080, Bgra = TestImageFactory.CreateBgra(1920, 1080, 20) };
        if (entered) Paste(frame, ImageCodec.DecodePng(File.ReadAllBytes(title)), 219, 19);
        var adb = new FakeAdbService(ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height));
        using var stop = new CancellationTokenSource();
        adb.TapFailure = (_, _) => { stop.Cancel(); return null; };
        using var auto = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        var service = new DevelopService(auto, new TestLog());
        var request = new DevelopRequest
        {
            MainLayout = new(), DevelopLayout = new(), RoadmapFirstTemplatePath = "",
            MsTemplatePath = "", MsLargeTemplatePath = "", DevelopAllTemplatePath = "", DevelopAllDisabledTemplatePath = "",
            ExecuteDevelopTemplatePath = "", ExecuteConfirmTemplatePath = "", ShowcaseTapToNextTemplatePath = "",
            BackButtonTemplatePath = "", DevelopTitleTemplatePath = title, TitleWaitMs = entered ? 5000 : 0
        };
        var order = new DevelopmentOrder(new("test", "1750", "", "", "", 3, 0), 1);
        Task Run() => service.DevelopForCharacterAsync("device", order, request, stop.Token);
        if (entered)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
            Assert.Equal((198, 255), Assert.Single(adb.Taps));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(Run);
            Assert.Empty(adb.Taps);
        }
    }

    [Fact]
    public async Task Gundam00RequestSelectsVisibleTopRowWithoutDragging()
    {
        var title = ConfigService.ResolvePath("resources/templates/develop/title_develop.png");
        var unit = ConfigService.ResolvePath("resources/templates/develop/dev_unit/ogk_g3700u01300.png");
        var frame = new ScreenImage { Width = 1920, Height = 1080, Bgra = TestImageFactory.CreateBgra(1920, 1080, 20) };
        Paste(frame, ImageCodec.DecodePng(File.ReadAllBytes(title)), 219, 19);
        var crop = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Roadmap/zero-base.png")));
        // 实机裁剪放回路线图背景色，避免人造灰底与普通 0 高达的灰白装甲混淆。
        TestImageFactory.PasteColoredBlock(frame.Bgra, 1920, 1560, 976, 360, 104, 8, 90, 70);
        Paste(frame, crop, 680, 80);
        DrawMinimap(frame, DevelopmentMaps.Get("3700").Diagrams.First(d => d.Tab == 1));
        var adb = new FakeAdbService(ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height));
        using var stop = new CancellationTokenSource();
        adb.TapFailure = (x, _) =>
        {
            if (x == 198) return null;
            stop.Cancel();
            return new OperationCanceledException(stop.Token);
        };
        using var auto = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        var request = new DevelopRequest
        {
            MainLayout = new(), DevelopLayout = new(), RoadmapFirstTemplatePath = "",
            MsTemplatePath = unit, MsLargeTemplatePath = "", DevelopAllTemplatePath = "", DevelopAllDisabledTemplatePath = "",
            ExecuteDevelopTemplatePath = "", ExecuteConfirmTemplatePath = "", ShowcaseTapToNextTemplatePath = "",
            BackButtonTemplatePath = "", DevelopTitleTemplatePath = title
        };
        var order = new DevelopmentOrder(new("test", "3700", "1370001300", "0高达", unit, 1, 3500), 0);
        var log = new TestLog();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DevelopService(auto, log, true).DevelopForCharacterAsync("device", order, request, stop.Token));
        Assert.Empty(adb.Swipes);
        Assert.Equal(2, adb.Taps.Count);
        Assert.InRange(adb.Taps[1].X, 810, 890);
        Assert.InRange(adb.Taps[1].Y, 104, 239);
    }

    [Theory]
    [InlineData("3700", true)]
    [InlineData("1750", true)]
    [InlineData("1750", false)]
    public async Task EmptyRequestMapReselectsFirstDiagramOnce(string series, bool restored)
    {
        var map = DevelopmentMaps.Get(series);
        var title = ConfigService.ResolvePath("resources/templates/develop/title_develop.png");
        var temp = Directory.CreateTempSubdirectory("ggea-reanchor-");
        try
        {
            var unit = Path.Combine(temp.FullName, "unit.png");
            File.WriteAllBytes(unit, ImageCodec.EncodePng(TestImageFactory.CreateBgra(40, 30, 240), 40, 30));
            var first = EmptyDiagram(map, title, 1);
            var alternate = EmptyDiagram(map, title, 2, true);
            var target = EmptyDiagram(map, title, 1, true);
            var adb = new FakeAdbService(first);
            // 切回首图后仍然可能全空，只有换轴实际拖到目标所在的邻区才提供目标帧。
            adb.ScreenshotProvider = () => adb.Taps.Count switch
            {
                0 => first, 1 => alternate,
                _ => restored || adb.Swipes.Any(s => s.X2 > s.X1) ? target : first
            };
            var log = new TestLog();
            using var auto = new AutomationService(adb, new TemplateMatcher(), log);
            var search = new DevelopService(auto, log).FindOnRoadmapCoreAsync("test", unit, "", 0, 100, .86, title, .84, default, true, map);
            Assert.NotNull(await search);
            Assert.Equal(2, adb.Taps.Count);
            Assert.InRange(adb.Taps[0].Y, 390, 430);
            Assert.InRange(adb.Taps[1].Y, 225, 270);
            if (restored) Assert.Empty(adb.Swipes);
            else Assert.Equal(2, adb.Swipes.Count);
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData("10", true, true)]
    [InlineData("10", false, true)]
    [InlineData("330", false, false)]
    public async Task CatalogAnchorSelectsOnlyOriginalGundamWhenLogoIsMissing(string series, bool hasScrollbar, bool expected)
    {
        var frame = Canvas("ld-original-gundam-first-row", 100, 130);
        if (hasScrollbar)
            TestImageFactory.PasteColoredBlock(frame.Bgra, frame.Width, 4, 376, 1820, 264, 255, 255, 255);
        TestImageFactory.PasteColoredBlock(frame.Bgra, frame.Width, 120, 105, 505, 290, 0, 0, 0);
        Assert.Null(new DevelopmentSeriesLogo(series).Find(frame, default));
        var adb = new FakeAdbService(ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height));
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        Assert.Equal(expected, await new DevelopmentSeriesNavigator(auto, log).OpenAsync("test", series, default));
        Assert.Empty(adb.Swipes);
        if (expected)
        {
            var tap = Assert.Single(adb.Taps);
            Assert.InRange(tap.X, 561, 575);
            Assert.InRange(tap.Y, 335, 349);
        }
        else Assert.Empty(adb.Taps);
    }

    [Fact]
    public void NativeLogo_RejectsOtherThunderboltSubtitle()
    {
        var frame = Canvas("thunderbolt_band_flower_card", 461, 440);
        Assert.InRange(new DevelopmentSeriesLogo("330").Find(frame, default)!.Value.CenterX, 557, 576);
        Assert.Null(new DevelopmentSeriesLogo("320").Find(frame, default));
    }

    [Theory]
    [InlineData(false, 1280, false)]
    [InlineData(false, 1920, true)]
    [InlineData(true, 1920, false)]
    public async Task SecondDiagram_RequiresNativeTabAndSelectedBorder(bool alreadySelected, int deviceWidth, bool marginalTitle)
    {
        var target = DevelopmentMaps.Get("1750").Diagrams.Single(d => d.Tab == 2);
        var title = ConfigService.ResolvePath("resources/templates/develop/title_develop.png");
        byte[] Frame(string fixture)
        {
            var frame = Canvas(fixture, 45, 309);
            var patch = ImageCodec.DecodePng(File.ReadAllBytes(title));
            if (marginalTitle)
            {
                // 每像素的灰度偏差为 37，标题得分约为 85.5%，覆盖两道旧门槛之间的区间。
                for (int i = 0; i < patch.Bgra.Length; i += 4)
                {
                    int gray = (299 * patch.Bgra[i + 2] + 587 * patch.Bgra[i + 1] + 114 * patch.Bgra[i]) / 1000;
                    byte shifted = (byte)(gray < 128 ? gray + 37 : gray - 37);
                    patch.Bgra[i] = patch.Bgra[i + 1] = patch.Bgra[i + 2] = shifted;
                }
            }
            Paste(frame, patch, 219, 19);
            return TestImageFactory.ThroughResolution(ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height), deviceWidth);
        }
        var idle = Frame("second_tab_idle");
        var selected = Frame("second_tab_selected");
        if (marginalTitle)
        {
            var page = ImageCodec.DecodePng(idle);
            var match = new TemplateImages(title).Match(new TemplateMatcher(), page, .85, new(200, 0, 650, 150));
            Assert.NotNull(match);
            Assert.InRange(match.Confidence, .85, .85999);
            Assert.Null(new TemplateImages(title).Match(new TemplateMatcher(), page, .86, new(200, 0, 650, 150)));
        }
        var adb = new FakeAdbService(idle);
        adb.ScreenshotProvider = () => alreadySelected || adb.Taps.Count > 0 ? selected : idle;
        using var auto = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        Assert.True(await new DevelopmentTabNavigator(auto).SelectAsync("test", target, title, .85, default));
        Assert.Equal(alreadySelected ? 0 : 1, adb.Taps.Count);
        Assert.All(adb.Taps, p => { Assert.InRange(p.X, 183, 213); Assert.InRange(p.Y, 390, 430); });
        var wrong = DevelopmentMaps.Get("1750").Diagrams.Single(d => d.Tab == 1) with { Tab = 2 };
        Assert.Null(DevelopmentTabNavigator.Read(ImageCodec.DecodePng(selected), wrong, default));
    }
}
