using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public class DevelopmentMapTests
{
    private static ScreenImage Canvas(string fixture, int x, int y)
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
            byte[] Frame(int selected, bool showUnit)
            {
                var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
                TestImageFactory.PasteColoredBlock(pixels, 1920, 1560, 980, 360, 100, 10, 62, 72);
                var frame = new ScreenImage { Bgra = pixels, Width = 1920, Height = 1080 };
                Paste(frame, ImageCodec.DecodePng(File.ReadAllBytes(title)), 219, 19);
                foreach (var diagram in map.Diagrams.Where(d => d.Tab <= 2))
                {
                    var y = 195 + (diagram.Tab - 1) * 155;
                    using var art = OpenCvSharp.Cv2.ImRead(ConfigService.ResolvePath(diagram.Banner));
                    using var scaled = art.Resize(new OpenCvSharp.Size(281, 107), interpolation: OpenCvSharp.InterpolationFlags.Area);
                    Paste(frame, ImageCodec.DecodePng(OpenCvSharp.Cv2.ImEncode(".png", scaled, out var bytes) ? bytes : throw new InvalidDataException()), 55, y);
                    if (selected == diagram.Tab)
                        TestImageFactory.PasteColoredBlock(pixels, 1920, 4, 60, 336, y + 24, 50, 200, 250);
                }
                if (showUnit) TestImageFactory.PasteBlock(pixels, 1920, 40, 30, 810, 510, 240);
                return ImageCodec.EncodePng(pixels, 1920, 1080);
            }
            var first = Frame(1, false);
            var alternate = Frame(2, true);
            var target = Frame(1, true);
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
