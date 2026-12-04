using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

/// <summary>真实原生素材合成画布，验证快捷方向、首次小图优先、失败回退和取消安全边界。</summary>
public sealed class RoadmapShortcutTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Prototype = "ogk_g0070u00100";
    private const string Ball = "ogk_g0010u00700";

    /// <summary>只使用随包素材，避免依赖开发者机器的图片路径。</summary>
    private static string Template(string name) => ConfigService.ResolvePath($"resources/templates/develop/dev_unit/{name}.png");

    /// <summary>按生产模板的宽度舍入规则合成立绘；合成帧用于算法回归，不冒充游戏截图。</summary>
    internal static byte[] Frame(params (string Name, double Scale, int X)[] units)
    {
        using var screen = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(20, 20, 20));
        foreach (var unit in units)
        {
            using var source = Cv2.ImRead(Template(unit.Name), ImreadModes.Unchanged);
            using var scaled = new Mat();
            var width = (int)Math.Round(source.Width * unit.Scale);
            Cv2.Resize(source, scaled, new Size(width, (int)Math.Round(source.Height * (double)width / source.Width)));
            using var color = new Mat();
            using var alpha = new Mat();
            Cv2.CvtColor(scaled, color, ColorConversionCodes.BGRA2BGR);
            Cv2.ExtractChannel(scaled, alpha, 3);
            using var region = new Mat(screen, new Rect(unit.X, 400, scaled.Width, scaled.Height));
            color.CopyTo(region, alpha);
        }
        return screen.ToBytes(".png");
    }

    [Fact]
    public async Task VSeriesDelivery_FindsGunBlasterToLeftBeforeAnyVerticalDrag()
    {
        const string target = "ogk_g1750u02300";
        const string neighbor = "ogk_g1750u00100";
        var initial = Frame((neighbor, 1.3, 570));
        var left = Frame((target, 1.3, 580), (neighbor, 1.3, 1290));
        var adb = new FakeAdbService(initial);
        adb.ScreenshotProvider = () => adb.Swipes.Any(s => s.X2 > s.X1 && s.Y2 == s.Y1) ? left : initial;
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        var service = new DevelopService(automation, log, fixedUnitScales: true);
        var hit = await service.FindOnRoadmapAsync("test", Template(target), "", maxDragsPerDirection: 3, preferLeftEdge: true);
        Assert.NotNull(hit);
        Assert.InRange(hit.CenterX, 580, 920);
        var swipe = Assert.Single(adb.Swipes);
        Assert.True(swipe.X2 > swipe.X1);
        Assert.Equal(swipe.Y1, swipe.Y2);
        Assert.Empty(adb.Taps);
    }

    [Fact]
    [Trait("Category", "Smoke")]
    public async Task IronBloodedRequestFindsWorkerAfterLeftEdge()
    {
        const string worker = "ogk_g4300u03000";
        var atEdge = Frame((Ball, 1.3, 1240));
        var below = Frame((worker, 1.3, 720));
        var adb = new FakeAdbService(atEdge);
        adb.ScreenshotProvider = () => adb.Swipes.Any(s => s.Y2 < s.Y1) ? below : atEdge;
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        var service = new DevelopService(automation, log, fixedUnitScales: true);
        var hit = await service.FindOnRoadmapCoreAsync("test", Template(worker), "", 0, 100, .86, "", .84,
            default, true, DevelopmentMaps.Get("4300"));
        Assert.NotNull(hit);
        Assert.InRange(hit.CenterX, 720, 1040);
        Assert.Equal(2, adb.Swipes.Count(s => s.X2 > s.X1));
        Assert.Single(adb.Swipes, s => s.Y2 < s.Y1);
        Assert.Empty(adb.Taps);
    }

    [Fact]
    public async Task IronBloodedRequestFindsOneFrameWorkerBeyondBlankCorner()
    {
        const string worker = "ogk_g4300u03000";
        using var grid = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(72, 62, 10));
        var blank = grid.ToBytes(".png");
        var target = Frame((worker, 1.3, 720));
        Assert.True(RoadmapMotion.IsEmptyGrid(ImageCodec.DecodePng(blank)));
        // 空白角落、内部与边界产生同一张截图。只有实际到达右上角的一次截图带有目标。
        int x = 1, y = 1, processed = 0, appearances = 0;
        var adb = new FakeAdbService(blank);
        adb.ScreenshotProvider = () =>
        {
            while (processed < adb.Swipes.Count)
            {
                var s = adb.Swipes[processed++];
                x = Math.Clamp(x - Math.Sign(s.X2 - s.X1), 0, 2);
                y = Math.Clamp(y - Math.Sign(s.Y2 - s.Y1), 0, 2);
            }
            return (x, y) == (2, 0) && ++appearances == 1 ? target : blank;
        };
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        var hit = await new DevelopService(automation, log, fixedUnitScales: true)
            .FindOnRoadmapCoreAsync("test", Template(worker), "", 3, 100, .86, "", .84, default, true, DevelopmentMaps.Get("4300"));
        Assert.NotNull(hit);
        Assert.InRange(hit.CenterX, 720, 1040);
        Assert.Equal(1, appearances);
        Assert.InRange(adb.Swipes.Count, 4, 40);
        Assert.Empty(adb.Taps);
    }

    /// <summary>同一张可平移的地图按真实手势更新视口，检验左列优先与惯性跨过目标后的回查。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LeftColumnBase_FindsJeganBeforeChangingColumns(bool overshoot, bool horizontal)
    {
        const string jegan = "ogk_g1100u00300";
        const int initialTop = 1250;
        using var map = new Mat(2750, horizontal ? 3500 : 2820, MatType.CV_8UC3, Scalar.All(20));
        // 不周期重复的纹理使位移测量走生产路径，能区分地图移动与触及边缘。
        var random = new Random(89);
        for (int i = 0; i < 7000; i++)
        {
            var center = new Point(random.Next(map.Width), random.Next(map.Height));
            Cv2.Circle(map, center, random.Next(3, 10), Scalar.All(random.Next(40, 126)), -1);
        }
        using var sprite = Cv2.ImRead(Template(jegan), ImreadModes.Unchanged);
        using var scaled = new Mat();
        int width = (int)Math.Round(sprite.Width * 1.3);
        Cv2.Resize(sprite, scaled, new Size(width, (int)Math.Round(sprite.Height * (double)width / sprite.Width)));
        using var color = new Mat();
        using var alpha = new Mat();
        Cv2.CvtColor(scaled, color, ColorConversionCodes.BGRA2BGR);
        Cv2.ExtractChannel(scaled, alpha, 3);
        const int rightStart = 1450;
        int targetLeft = horizontal ? rightStart + 315 : 720;
        int targetTop = initialTop + (horizontal ? 435 : overshoot ? 160 : -420);
        using var region = new Mat(map, new Rect(targetLeft, targetTop, width, scaled.Height));
        color.CopyTo(region, alpha);

        int processed = 0, left = horizontal ? rightStart : 0, top = initialTop;
        var adb = new FakeAdbService([]);
        var frames = new Dictionary<(int, int), byte[]>();
        adb.ScreenshotProvider = () =>
        {
            while (processed < adb.Swipes.Count)
            {
                var swipe = adb.Swipes[processed++];
                int dx = (int)Math.Round((horizontal ? 1.95 : 1) * (swipe.X2 - swipe.X1));
                left = Math.Clamp(left - dx, 0, horizontal ? rightStart : 900);
                int dy = (int)Math.Round((overshoot ? 1.8 : 1) * (swipe.Y2 - swipe.Y1));
                top = Math.Clamp(top - dy, 200, 1650);
            }
            if (frames.TryGetValue((left, top), out var saved)) return saved;
            using var viewport = new Mat(map, new Rect(left, top, 1920, 1080));
            using var screen = viewport.Clone();
            // 模拟固定面板遮挡立绘，让超步用例仍需回查中间视口。
            Cv2.Rectangle(screen, new Rect(290, 430, 215, 230), Scalar.All(20), -1);
            Cv2.Rectangle(screen, new Rect(710, 145, 325, 175), Scalar.All(20), -1);
            return frames[(left, top)] = screen.ToBytes(".png");
        };
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        var service = new DevelopService(automation, log, true);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var found = await service.FindOnRoadmapAsync("device", Template(jegan), "", preferLeftEdge: true);
        output.WriteLine($"搜索耗时 {timer.Elapsed.TotalSeconds:F1}s，手势 {adb.Swipes.Count} 次。");
        Assert.NotNull(found);
        Assert.InRange(found.CenterX, targetLeft - left, targetLeft - left + width);
        Assert.Empty(adb.Taps);
        if (horizontal)
        {
            Assert.Equal(2, adb.Swipes.Count);
            Assert.Equal(720, adb.Swipes[0].X2 - adb.Swipes[0].X1);
            Assert.InRange(adb.Swipes[1].X2 - adb.Swipes[1].X1, -719, -1);
            return;
        }
        Assert.Equal(4, adb.Swipes.Count);
        Assert.All(adb.Swipes.Take(2), s => Assert.Equal(720, s.X2 - s.X1));
        Assert.Equal(350, adb.Swipes[2].Y2 - adb.Swipes[2].Y1);
        int last = adb.Swipes[3].Y2 - adb.Swipes[3].Y1;
        if (overshoot) Assert.InRange(last, -349, -1);
        else Assert.Equal(350, last);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task RoadmapAfterEntry_UsesTargetWhenTitleIsObscured(bool keepTitle, bool startsOnOtherUnit)
    {
        var unit = Frame((startsOnOtherUnit ? Ball : Prototype, 1.3, 800));
        var path = ConfigService.ResolvePath("resources/templates/develop/title_develop.png");
        var title = ImageCodec.DecodePng(File.ReadAllBytes(path));
        byte[] WithTitle(bool changed)
        {
            var screen = ImageCodec.DecodePng(unit);
            for (var y = 0; y < title.Height; y++)
            for (var x = 0; x < title.Width; x++)
            {
                var source = (y * title.Width + x) * 4;
                var dest = ((19 + y) * screen.Width + 219 + x) * 4;
                for (var c = 0; c < 3; c++)
                {
                    var value = title.Bgra[source + c];
                    screen.Bgra[dest + c] = changed && (!keepTitle || value < 160) ? (byte)135 : value;
                }
            }
            return ImageCodec.EncodePng(screen.Bgra, screen.Width, screen.Height);
        }
        var first = WithTitle(false);
        var second = WithTitle(true);
        var calls = 0;
        var adb = new FakeAdbService(first);
        unit = Frame((Prototype, 1.3, 800));
        var afterSwipe = WithTitle(true);
        adb.ScreenshotProvider = () => adb.Swipes.Count > 0 ? afterSwipe : ++calls == 1 ? first : second;
        var log = new TestLog();
        var service = new DevelopService(new AutomationService(adb, new TemplateMatcher(), log), log, true);
        var find = () => service.FindOnRoadmapAsync("device", Template(Prototype), "", titleTemplatePath: path);
        Assert.NotNull(await find());
        Assert.Empty(adb.Taps);
        Assert.Equal(startsOnOtherUnit ? 1 : 0, adb.Swipes.Count);
    }

    /// <summary>两项任务方向相反；快捷路径只拖一次，找到目标立即结束搜索。</summary>
    [Theory]
    [InlineData(Prototype, Ball, -1)]
    [InlineData(Ball, Prototype, 1)]
    public async Task OtherLargeFirst_MovesInRequestedDirection(string target, string other, int direction)
    {
        var initial = Frame((other, 1.3, 800));
        var after = Frame((target, 1.3, 800));
        var adb = new FakeAdbService(initial);
        adb.ScreenshotProvider = () => adb.Swipes.Count == 0 ? initial : after;
        var service = new DevelopService(new AutomationService(adb, new TemplateMatcher(), new TestLog()), new TestLog(), true);
        var match = await service.FindOnRoadmapAsync("device", Template(target), "", maxDragsPerDirection: 3);
        Assert.NotNull(match);
        var swipe = Assert.Single(adb.Swipes);
        Assert.Equal(direction * 850, swipe.X2 - swipe.X1);
        Assert.Equal(swipe.Y1, swipe.Y2);
        Assert.Equal(2, adb.ScreenshotCount);
        Assert.Empty(adb.Taps); // 共享搜索只返回结果，由上层执行唯一目标点击。
    }

    /// <summary>首屏目标的大、小两档均优先确认；即使另一单位的大图在场也绝不先拖动。</summary>
    [Theory]
    [InlineData(Prototype, Ball, .832)]
    [InlineData(Ball, Prototype, .832)]
    [InlineData(Prototype, Ball, 1.3)]
    [InlineData(Ball, Prototype, 1.3)]
    public async Task InitialTargetAtEitherScale_WinsOverOtherLarge(string target, string other, double scale)
    {
        var adb = new FakeAdbService(Frame((target, scale, 500), (other, 1.3, 1200)));
        var service = new DevelopService(new AutomationService(adb, new TemplateMatcher(), new TestLog()), new TestLog(), true);
        var match = await service.FindOnRoadmapAsync("device", Template(target), "");
        Assert.NotNull(match);
        Assert.InRange(match.CenterX, 500, 800);
        Assert.Equal(1, adb.ScreenshotCount);
        Assert.Empty(adb.Swipes);
    }

    /// <summary>快捷拖动未命中后，从当前位置对齐顶边、短探边后逐行扫描，不反复触发快捷路径。</summary>
    [Theory]
    [InlineData(Prototype, Ball, -1)]
    [InlineData(Ball, Prototype, 1)]
    public async Task ShortcutMiss_ResumesOriginalSearch(string target, string other, int direction)
    {
        var initial = Frame((other, 1.3, 800));
        var blank = Frame();
        var targetFrame = Frame((target, .832, 800));
        var adb = new FakeAdbService(initial);
        // 快捷失败后，只有原逐行扫描的左拖才显示目标，不依赖边界复核增加的截图/手势次数。
        adb.ScreenshotProvider = () => adb.Swipes.Count == 0 ? initial
            : adb.Swipes.Skip(2).Any(s => s.X2 < s.X1) ? targetFrame : blank;
        var service = new DevelopService(new AutomationService(adb, new TemplateMatcher(), new TestLog()), new TestLog(), true);
        Assert.NotNull(await service.FindOnRoadmapAsync("device", Template(target), "", maxDragsPerDirection: 3));
        Assert.Equal(new[] { (direction * 850, 0), (direction * 850, 0), (0, 350), (0, 350), (240, 0), (240, 0), (-720, 0) },
            adb.Swipes.Select(s => (s.X2 - s.X1, s.Y2 - s.Y1)));
    }

    /// <summary>短拖动或首个手势未生效时仍允许第二段；第二段命中后不进入普通归位。</summary>
    [Theory]
    [InlineData(Prototype, Ball, -1, false)]
    [InlineData(Ball, Prototype, 1, false)]
    [InlineData(Prototype, Ball, -1, true)]
    [InlineData(Ball, Prototype, 1, true)]
    public async Task ShortcutSecondDrag_FindsTarget(string target, string other, int direction, bool unchanged)
    {
        var initial = Frame((other, 1.3, 800));
        var intermediate = unchanged ? initial : Frame((other, 1.3, 1000));
        var final = Frame((target, .832, 800));
        var adb = new FakeAdbService(initial);
        adb.ScreenshotProvider = () => adb.Swipes.Count switch { 0 => initial, 1 => intermediate, _ => final };
        var log = new TestLog();
        var service = new DevelopService(new AutomationService(adb, new TemplateMatcher(), log), log, true);
        Assert.NotNull(await service.FindOnRoadmapAsync("device", Template(target), "", maxDragsPerDirection: 3));
        Assert.Equal(2, adb.Swipes.Count);
        Assert.All(adb.Swipes, s => { Assert.Equal(direction * 850, s.X2 - s.X1); Assert.Equal(s.Y1, s.Y2); });
        Assert.Empty(adb.Taps);
    }

    /// <summary>小比例辅助单位和重复大图不触发快捷方向，继续原有首次归位。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SmallOrAmbiguousOther_DoesNotTriggerShortcut(bool ambiguous)
    {
        var initial = ambiguous ? Frame((Ball, 1.3, 500), (Ball, 1.3, 1200)) : Frame((Ball, .832, 800));
        var target = Frame((Prototype, .832, 800));
        var adb = new FakeAdbService(initial);
        adb.ScreenshotProvider = () => adb.Swipes.Count == 0 ? initial : target;
        var service = new DevelopService(new AutomationService(adb, new TemplateMatcher(), new TestLog()), new TestLog(), true);
        Assert.NotNull(await service.FindOnRoadmapAsync("device", Template(Prototype), "", maxDragsPerDirection: 3));
        Assert.Equal(0, adb.Swipes[0].X2 - adb.Swipes[0].X1);
        Assert.Equal(350, adb.Swipes[0].Y2 - adb.Swipes[0].Y1);
    }

    /// <summary>快捷拖动后首次看到目标就结束搜索。</summary>
    [Fact]
    public async Task TargetAppearsAfterShortcut_UsesFirstMatch()
    {
        var first = Frame((Ball, 1.3, 800));
        var next = Frame((Prototype, .832, 800));
        var adb = new FakeAdbService(first);
        adb.ScreenshotProvider = () => adb.ScreenshotCount == 1 ? first : next;
        var service = new DevelopService(new AutomationService(adb, new TemplateMatcher(), new TestLog()), new TestLog(), true);
        Assert.NotNull(await service.FindOnRoadmapAsync("device", Template(Prototype), ""));
        Assert.Single(adb.Swipes);
        Assert.Equal(2, adb.ScreenshotCount);
    }

    /// <summary>首次截图阶段被取消时仍向上抛出，不发出快捷手势或点击。</summary>
    [Fact]
    public async Task CancellationDuringInitialCapture_StopsWithoutInput()
    {
        using var cancel = new CancellationTokenSource();
        var adb = new FakeAdbService(Frame((Ball, 1.3, 800)));
        adb.BeforeScreenshotAsync = (count, ct) =>
        {
            if (count == 1) cancel.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        var service = new DevelopService(new AutomationService(adb, new TemplateMatcher(), new TestLog()), new TestLog(), true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.FindOnRoadmapAsync("device", Template(Prototype), "", ct: cancel.Token));
        Assert.Empty(adb.Swipes);
        Assert.Empty(adb.Taps);
    }

    /// <summary>同一画面序列对比原搜索：官方路径一次拖动完成，自定义同名素材仍走原归位路径。</summary>
    [Theory]
    [InlineData(Prototype, Ball)]
    [InlineData(Ball, Prototype)]
    public async Task ShortcutAndCustomHoming_InspectTheFirstMovedFrame(string target, string other)
    {
        var directory = Directory.CreateTempSubdirectory("ggea-shortcut-");
        try
        {
            var custom = Path.Combine(directory.FullName, target + ".png");
            File.Copy(Template(target), custom);
            // 共享节点随归位手势向下移动，不能用整幅画面更换单位模拟位移。
            static byte[] WithNode(byte[] png, int top)
            {
                using var frame = Cv2.ImDecode(png, ImreadModes.Color);
                Cv2.Rectangle(frame, new Rect(1300, top, 140, 140), Scalar.All(140), -1);
                return frame.ToBytes(".png");
            }
            var first = WithNode(Frame((other, 1.3, 800)), 340);
            var next = WithNode(Frame((target, .832, 800)), 590);
            async Task<(int Dx, int Dy)> Search(string path)
            {
                var adb = new FakeAdbService(first);
                adb.ScreenshotProvider = () => adb.Swipes.Count == 0 ? first : next;
                var service = new DevelopService(new AutomationService(adb, new TemplateMatcher(), new TestLog()), new TestLog(), true);
                Assert.NotNull(await service.FindOnRoadmapAsync("device", path, "", maxDragsPerDirection: 3));
                var drag = Assert.Single(adb.Swipes);
                return (drag.X2 - drag.X1, drag.Y2 - drag.Y1);
            }
            // 自定义目标在归位途中命中立即停，官方目标仍按另一单位提示水平搜索。
            Assert.Equal((0, 350), await Search(custom));
            Assert.Equal((target == Prototype ? -850 : 850, 0), await Search(Template(target)));
        }
        finally { directory.Delete(true); } // 仅清理本测试创建的唯一目录。
    }
}
