using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

public partial class CharacterRequestPageTests
{
    // 允许直接回放本地诊断图。仓库里的替代帧只使用现有字形和关闭按钮。
    private static byte[] PrerequisiteInfo()
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_DELIVERY_UNIT_INFO");
        if (!string.IsNullOrEmpty(path)) return File.ReadAllBytes(path);
        var frame = Empty();
        PasteTemplate(frame, "button_obtain.png", 1519, 708);
        Paste(frame, ConfigService.ResolvePath("resources/templates/common/close.png"), 779, 934);
        return Encode(frame);
    }

    private static byte[] DeliveryMethodsPanel()
    {
        var panel = Empty();
        PasteTemplate(panel, "title_obtain_methods.png", 830, 69);
        Paste(panel, ConfigService.ResolvePath("resources/templates/common/close.png"), 779, 934);
        PasteTemplate(panel, "source_develop.png", 772, 480);
        PasteTemplate(panel, "source_move.png", 1534, 495);
        return Encode(panel);
    }

    private static ScreenImage DeliveryLandingMap(string unitId, int left, double scale = RoadmapUnitTemplate.SmallScale,
        ScreenImage? background = null)
    {
        var frame = background ?? Empty();
        using var art = Cv2.ImRead(ConfigService.ResolvePath(DevelopmentRequestIndex.DeliveryTemplate(unitId)), ImreadModes.Unchanged);
        int width = (int)Math.Round(art.Width * scale);
        using var sprite = art.Resize(new Size(width, (int)Math.Round(art.Height * (double)width / art.Width)));
        using var mask = sprite.ExtractChannel(3);
        using var canvas = Mat.FromPixelData(1080, 1920, MatType.CV_8UC4, frame.Bgra);
        using var node = canvas[new Rect(left, 364, sprite.Width, sprite.Height)];
        sprite.CopyTo(node, mask);
        return frame;
    }

    // 复用交付表、原生透明机体和分图节点表。故障现场没有保存原帧，此处只重现可控的缩放与位移。
    private static byte[] SulettaLandingFrame(int width, string unitId, int left, double scale,
        int tab = 1, bool overlay = false, bool hideTitle = false)
    {
        var map = DevelopmentMaps.Get("5010");
        var label = ConfigService.ResolvePath("resources/templates/develop/title_develop.png");
        var background = ImageCodec.DecodePng(DevelopmentMapTests.EmptyDiagram(map, label, tab));
        if (hideTitle) Array.Clear(background.Bgra, 0, 1920 * 145 * 4);
        var frame = DeliveryLandingMap(unitId, left, scale, background);
        DevelopmentMapTests.DrawMinimap(frame, map.Diagrams.Single(d => d.Tab == tab));
        if (overlay) Paste(frame, ConfigService.ResolvePath("resources/templates/develop/delivery/cancel.png"), 718, 960);
        return TestImageFactory.ThroughResolution(Encode(frame), width);
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task DeliveryLanding_DirectDetailThenScaledTargetAtCenterAndOffCenter(int width)
    {
        var offer = DevelopmentRequestIndex.FindSpecialDelivery("1501000100", 4)!;
        var request = WorkerRequest();
        var detail = Empty();
        Paste(detail, ConfigService.ResolvePath("resources/templates/develop/delivery/unit_detail.png"), 108, 32);
        Paste(detail, ConfigService.ResolvePath("resources/templates/develop/delivery/cancel.png"), 718, 960);
        var dialog = TestImageFactory.ThroughResolution(Encode(detail), width);
        var methods = TestImageFactory.ThroughResolution(DeliveryMethodsPanel(), width);
        foreach (var (left, scale) in new[] { (1010, .48), (1450, 1.04) })
        {
            var map = SulettaLandingFrame(width, offer.UnitId, left, scale);
            var adb = new FakeAdbService(methods);
            adb.EnqueueScreenshots(dialog, dialog, map, dialog);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(16));
            adb.TapFailure = (_, _) => adb.Taps.Count == 3 ? new OperationCanceledException(stop.Token) : null;
            var log = new TestLog();
            using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
            var svc = new DeliveryDevelopmentService(auto, log, TapToNextOcrSamples.SharedOcr);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                svc.FromMethodsAsync("replay", offer, new(), request, stop.Token));
            Assert.Equal(3, adb.Taps.Count);
            Assert.Equal(4, adb.ScreenshotCount);
            Assert.Empty(adb.Swipes);
            Assert.InRange(adb.Taps[0].X, 1540, 1808);
            Assert.InRange(adb.Taps[1].X, 710, 850);
            Assert.InRange(adb.Taps[1].Y, 930, 1040);
            var art = ImageCodec.DecodePng(File.ReadAllBytes(ConfigService.ResolvePath(DevelopmentRequestIndex.DeliveryTemplate(offer.UnitId))));
            Assert.InRange(Math.Abs(adb.Taps[2].X - left - art.Width * scale / 2), 0, 5);
            Assert.InRange(Math.Abs(adb.Taps[2].Y - 364 - art.Height * scale / 2), 0, 5);
        }
    }

    [Fact]
    public async Task DeliveryLanding_DoesNotUseWrongDiagramOrFadingMinimap()
    {
        var routes = DevelopmentRequestIndex.DeliveryTargets(DevelopmentRequestIndex.FindSpecialDelivery("1501000100", 4)!, new());
        var target = Assert.Single(routes);
        var other = SulettaLandingFrame(1920, target.UnitId, 912, .832, tab: 2);
        var transition = Encode(DeliveryLandingMap(target.UnitId, 968));
        var correct = SulettaLandingFrame(1920, target.UnitId, 1040, .832);
        var adb = new FakeAdbService(other);
        adb.EnqueueScreenshots(transition, correct);
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
        var svc = new DeliveryDevelopmentService(auto, log, TapToNextOcrSamples.SharedOcr);
        var landing = await svc.ObserveLandingAsync("replay", new(WorkerRequest().DevelopTitleTemplatePath),
            target.Template, .86, .84, default, routes: routes);
        Assert.Equal(3, adb.ScreenshotCount);
        Assert.InRange(landing.Unit!.Value.X, 1037, 1043);
        Assert.Empty(adb.Taps);
        Assert.Empty(adb.Swipes);
    }

    [Theory]
    [InlineData(1280, 1, false)]
    [InlineData(1600, 1, false)]
    [InlineData(1920, 1, false)]
    [InlineData(2560, 1, false)]
    [InlineData(1920, 2, false)]
    [InlineData(1920, 1, true)]
    public async Task DeliveryLanding_RelocatesOnlyOnOriginalDiagramAndDiscardsMovingHit(int width, int tab, bool overlay)
    {
        var routes = DevelopmentRequestIndex.DeliveryTargets(DevelopmentRequestIndex.FindSpecialDelivery("1501000100", 4)!, new());
        var target = Assert.Single(routes);
        // 异端审判者在目标左侧两格，目标在屏外。拖后第一帧尚在移动，第二帧才落定。
        var anchor = SulettaLandingFrame(width, "1500000200", 1510, 1.1);
        var moving = SulettaLandingFrame(width, target.UnitId, 1250, .832, tab, overlay, hideTitle: true);
        var settled = SulettaLandingFrame(width, target.UnitId, 950, .832, hideTitle: true);
        var adb = new FakeAdbService(anchor);
        var afterDrag = 0;
        adb.ScreenshotProvider = () => adb.Swipes.Count == 0 ? anchor : afterDrag++ == 0 ? moving : settled;
        adb.ReadActiveTick = () => adb.ScreenshotCount * (long)GameTiming.RecognitionIntervalMs;
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
        var svc = new DeliveryDevelopmentService(auto, log, TapToNextOcrSamples.SharedOcr);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var observation = svc.ObserveLandingAsync("replay", new(WorkerRequest().DevelopTitleTemplatePath),
                target.Template, .86, .84, default, evidence: new(dir.FullName, log), routes: routes);
            if (tab == 1 && !overlay)
            {
                var landing = await observation;
                Assert.NotNull(landing.Unit);
                Assert.InRange(landing.Unit.Value.X, 945, 955);
                Assert.Equal(ImageCodec.DecodePng(settled).Bgra, landing.Frame.Bgra);
                Assert.True(afterDrag >= 3);
                Assert.Empty(dir.GetFiles("*.zip"));
            }
            else
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => observation);
                Assert.Equal(1, afterDrag);
                Assert.Single(dir.GetFiles("*.zip"));
            }
            Assert.Empty(adb.Taps);
            var drag = Assert.Single(adb.Swipes);
            Assert.True(drag.X1 > drag.X2);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeliveryLanding_RechecksGundamOnceAfterPrerequisiteInfo(bool opensAgain)
    {
        var request = WorkerRequest();
        var offer = new DeliveryOffer("1001000100", "高达", 1) { RoleId = "1001000101", Number = 6 };
        var cancel = ConfigService.ResolvePath("resources/templates/develop/delivery/cancel.png");
        byte[] Map(int left, string? overlay = null)
        {
            var frame = DeliveryLandingMap(offer.UnitId, left);
            if (overlay == cancel) Paste(frame, cancel, 718, 960);
            else if (overlay is not null) Paste(frame, overlay, 968, 935);
            return Encode(frame);
        }
        var detail = Empty();
        Paste(detail, ConfigService.ResolvePath(DevelopExecutionButton.DisabledTemplate), 968, 935);
        var disabled = Encode(detail);
        Paste(detail, ConfigService.ResolvePath("resources/templates/develop/delivery/unit_detail.png"), 108, 32);
        Paste(detail, cancel, 718, 960);
        Paste(detail, request.DevelopAllTemplatePath, 1598, 935);
        var parent = Encode(detail);
        var info = PrerequisiteInfo();
        var bulk = Empty();
        Paste(bulk, request.DevelopAllTemplatePath, 1598, 935);
        // 开发层按钮比标题早出现时，背后的棋子不能授权选点。重选时高达已换位置。
        var adb = new FakeAdbService(DeliveryMethodsPanel());
        adb.EnqueueScreenshots(Map(860, cancel), Map(900, ConfigService.ResolvePath(DevelopExecutionButton.DisabledTemplate)),
            Map(989), disabled, info, info, parent, parent,
            Map(1090), opensAgain ? info : Encode(bulk));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        adb.TapFailure = (_, _) => adb.Taps.Count == 6 ? new OperationCanceledException(stop.Token) : null;
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        using var ocr = new OnnxTextRecognizer();
        Task Run() => new DeliveryDevelopmentService(auto, log, ocr).FromMethodsAsync("test", offer, new(), request, stop.Token);
        if (opensAgain)
            Assert.Contains("前置机体", (await Assert.ThrowsAsync<InvalidOperationException>(Run)).Message);
        else
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        Assert.Equal(opensAgain ? 5 : 6, adb.Taps.Count);
        Assert.InRange(adb.Taps[0].X, 1540, 1808);
        Assert.InRange(adb.Taps[1].X, 1075, 1085);
        Assert.InRange(adb.Taps[2].X, 950, 970);
        Assert.InRange(adb.Taps[2].Y, 985, 1005);
        Assert.InRange(adb.Taps[3].X, 710, 850);
        Assert.InRange(adb.Taps[4].X, 1175, 1187);
        if (!opensAgain) Assert.InRange(adb.Taps[5].X, 1598, 1880);
        Assert.Empty(adb.Swipes);
    }

    [Fact]
    public async Task RequestDevelopment_ClosesOnlyIdentifiedUnitInfoBeforeLeavingDevelopment()
    {
        var request = WorkerRequest();
        var closeOnly = Empty();
        Paste(closeOnly, ConfigService.ResolvePath("resources/templates/common/close.png"), 779, 934);
        var info = Empty();
        PasteTemplate(info, "button_obtain.png", 1519, 708);
        var detail = Empty();
        Paste(detail, ConfigService.ResolvePath("resources/templates/develop/delivery/unit_detail.png"), 108, 32);
        Paste(detail, ConfigService.ResolvePath("resources/templates/develop/delivery/cancel.png"), 718, 960);
        var list = Encode(CreateList(false, true, true));
        var adb = new FakeAdbService(Encode(closeOnly));
        // 未确认页面时单独的关闭无效。确认页面后字样淡出，按钮只出现一帧。
        adb.EnqueueScreenshots(Encode(info), Encode(closeOnly), PrerequisiteInfo(), Encode(detail),
            Encode(detail), WorkerMap(request), list);
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        using var ocr = new OnnxTextRecognizer();
        using var service = new CharacterRequestService(auto, log, ocr, development: request);
        Assert.True(await service.RecoverSlotListAsync("test", default));
        Assert.Equal(3, adb.Taps.Count);
        Assert.InRange(adb.Taps[0].X, 950, 970);
        Assert.InRange(adb.Taps[1].X, 710, 850);
        Assert.InRange(adb.Taps[2].X, 0, 225);
    }

    // 与实际导航相同，目标确认后才可再次进入详情。用假设备拦在批量预览之前，不执行开发。
    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task DeliveryLanding_DirectDetailClosesOnceAndRechecksUnitBeforeBulk(int width)
    {
        var dir = Environment.GetEnvironmentVariable("GGEA_TEST_DELIVERY_LANDING_DIR");
        var request = WorkerRequest();
        var detail = Empty();
        Paste(detail, ConfigService.ResolvePath("resources/templates/develop/delivery/unit_detail.png"), 108, 32);
        Paste(detail, ConfigService.ResolvePath("resources/templates/develop/delivery/cancel.png"), 718, 960);
        Paste(detail, request.DevelopAllTemplatePath, 1598, 935);
        byte[] Normalize(string path)
        {
            var native = File.ReadAllBytes(path);
            return GameResolution.ReadPng(native).Normalize(native);
        }
        var offer = new DeliveryOffer("1150000600", "梅萨F01型", 1) { RoleId = "1150000500", Number = 6 };
        var methods = DeliveryMethodsPanel();
        var dialog = Encode(detail);
        var map = Normalize(Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/ld-messer-landing.png"));
        if (!string.IsNullOrEmpty(dir))
        {
            offer = new("1210002300", "比尔哥", 1) { RoleId = "1210001602", Number = 3 };
            methods = Normalize(Path.Combine(dir, "methodsScroll2.png"));
            dialog = Normalize(Path.Combine(dir, "directDetail.png"));
            map = Normalize(Path.Combine(dir, "afterCancel.png"));
        }
        // 点取消后还有一帧旧详情，真正的路线图只出现一帧。
        methods = TestImageFactory.ThroughResolution(methods, width);
        dialog = TestImageFactory.ThroughResolution(dialog, width);
        map = TestImageFactory.ThroughResolution(map, width);
        var adb = new FakeAdbService(methods);
        adb.EnqueueScreenshots(dialog, dialog, map, dialog);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        adb.TapFailure = (_, _) => adb.Taps.Count == 4 ? new OperationCanceledException(stop.Token) : null;
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        using var ocr = new OnnxTextRecognizer();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DeliveryDevelopmentService(auto, log, ocr).FromMethodsAsync("replay", offer, new(), request, stop.Token));
        Assert.Equal(4, adb.Taps.Count);
        Assert.Equal(5, adb.ScreenshotCount);
        Assert.InRange(adb.Taps[0].X, 1540, 1808);
        Assert.InRange(adb.Taps[1].X, 710, 850);
        Assert.InRange(adb.Taps[1].Y, 930, 1040);
        Assert.InRange(adb.Taps[2].X, 980, 1170);
        Assert.InRange(adb.Taps[2].Y, 350, 540);
        Assert.InRange(adb.Taps[3].X, 1598, 1880);
        Assert.InRange(adb.Taps[3].Y, 920, 1050);
        Assert.Empty(adb.Swipes);
        Assert.Contains(log.Entries, e => e.Message.Contains($"已在路线图落点识别交付机体 {offer.UnitId}"));
    }

    [Fact]
    public async Task DeliveryLanding_PreviewAndUnrelatedCancelDoNotAuthorizeInput()
    {
        var frame = Empty();
        Paste(frame, ConfigService.ResolvePath("resources/templates/develop/delivery/cancel.png"), 718, 960);
        var adb = new FakeAdbService(Encode(frame));
        Paste(frame, ConfigService.ResolvePath("resources/templates/develop/delivery/preview.png"), 879, 65);
        Paste(frame, ConfigService.ResolvePath("resources/templates/develop/delivery/unit_detail.png"), 108, 32);
        adb.EnqueueScreenshots(Encode(frame));
        using var stop = new CancellationTokenSource();
        adb.BeforeScreenshotAsync = (number, ct) =>
        {
            if (number == 3) stop.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        using var ocr = new OnnxTextRecognizer();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DeliveryDevelopmentService(auto, log, ocr).ObserveLandingAsync("replay", new(WorkerRequest().DevelopTitleTemplatePath),
                DevelopmentRequestIndex.DeliveryTemplate("1210002300"), .86, .85, stop.Token));
        Assert.Equal(3, adb.ScreenshotCount);
        Assert.Empty(adb.Taps);
        Assert.Empty(adb.Swipes);
    }

    [Theory]
    [InlineData(1280, 720, true, false)]
    [InlineData(1600, 900, false, false)]
    [InlineData(1920, 1080, false, false)]
    [InlineData(2560, 1440, true, false)]
    [InlineData(1920, 1080, true, true)]
    public async Task DeliveryLanding_RechecksBulkAfterPrototypeWarning(int width, int height, bool protect, bool refreshed)
    {
        // 31000 的警告涉及多台库存机体，关闭上锁保护也只能取消。
        var warning = RequestDiagnosticReplay.MultiPrototypeFrame("after-click.png", width, height)
            ?? RequestDiagnosticReplay.CheckedMultiPrototype(width, height);
        var stale = RequestDiagnosticReplay.MultiPrototypeFrame("frame.png", width, height) ?? warning;
        var confirm = RequestDiagnosticReplay.MultiPrototypeFrame("before-click.png", width, height)
            ?? ResolutionReplay.Png(File.ReadAllBytes(Path.Combine(
                AppContext.BaseDirectory, "Fixtures/Develop/locked_confirm.png")), width, height);
        var offer = new DeliveryOffer("1200003100", "洗牌同盟·红心", 1) { RoleId = "1200000101", Number = 6 };
        var methods = DeliveryMethodsPanel();
        var map = Encode(DeliveryLandingMap(offer.UnitId, 980));
        var adb = new FakeAdbService(methods);
        var request = WorkerRequest() with
        {
            ProtectLockedDevelopment = protect,
            DevelopWaitTimeoutMs = 4000,
            IsRequestCurrent = () => !refreshed || adb.Taps.Count < 7
        };
        byte[] Detail(int bulkX)
        {
            var screen = Empty();
            Paste(screen, ConfigService.ResolvePath("resources/templates/develop/delivery/unit_detail.png"), 108, 32);
            Paste(screen, ConfigService.ResolvePath("resources/templates/develop/delivery/cancel.png"), 718, 960);
            Paste(screen, request.ExecuteDevelopTemplatePath, 968, 935);
            Paste(screen, request.DevelopAllTemplatePath, bulkX, 935);
            return Encode(screen);
        }
        // 两次取消后各残留一帧旧弹窗。详情的执行开发仍亮，全部开发已移位，不能复用首次落点。
        var initial = Detail(1598);
        var returned = Detail(1520);
        int afterWarning = 0, afterConfirm = 0;
        adb.ScreenshotProvider = () => adb.Taps.Count switch
        {
            0 => methods,
            1 or 3 => initial,
            2 => map,
            4 => confirm,
            5 => warning,
            6 => afterWarning++ == 0 ? stale : confirm,
            7 => afterConfirm++ == 0 ? confirm : returned,
            _ => throw new InvalidOperationException("不应继续提交开发")
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        adb.TapFailure = (_, _) => adb.Taps.Count == 8 ? new OperationCanceledException(stop.Token) : null;
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
        using var ocr = new OnnxTextRecognizer();
        Task Run() => new DeliveryDevelopmentService(auto, log, ocr).FromMethodsAsync("test", offer, new(), request, stop.Token);
        if (refreshed) await Assert.ThrowsAsync<InvalidOperationException>(Run);
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);

        Assert.Equal(refreshed ? 7 : 8, adb.Taps.Count);
        Assert.InRange(adb.Taps[0].X, 1540, 1808);
        Assert.InRange(adb.Taps[1].X, 710, 850);
        Assert.InRange(adb.Taps[2].X, 1075, 1085);
        Assert.Equal(WorkerButtonCenter(request.ExecuteDevelopTemplatePath, 968, 935), adb.Taps[3]);
        Assert.InRange(adb.Taps[4].X, 1125, 1170);
        Assert.All(adb.Taps.Skip(5).Take(2), tap => Assert.InRange(tap.X, 740, 790));
        Assert.True(afterWarning >= 2 && afterConfirm >= 2);
        if (!refreshed) Assert.Equal(WorkerButtonCenter(request.DevelopAllTemplatePath, 1520, 935), adb.Taps[7]);
        Assert.Empty(adb.Swipes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObtainMethods_UsesSingleMoveFrameAndIgnoresMovingRows(bool drag)
    {
        byte[] Panel(int? y, bool move, bool title = false)
        {
            var screen = Empty();
            if (title) PasteTemplate(screen, "title_obtain_methods.png", 830, 69);
            Paste(screen, ConfigService.ResolvePath("resources/templates/common/close.png"), 779, 934);
            if (y is int top)
            {
                PasteTemplate(screen, "source_develop.png", 772, top);
                if (move) PasteTemplate(screen, "source_move.png", 1534, top + 15);
            }
            return Encode(screen);
        }

        // 滚动期间的按钮先后经过两处，停下时只有一帧亮起。无需再次命中按钮或窗口标题。
        var adb = new FakeAdbService(drag ? Panel(null, false, true) : Panel(480, true, true));
        if (drag) adb.EnqueueScreenshots(Panel(695, true), Panel(570, true), Panel(480, true));
        adb.EnqueueScreenshots(Panel(480, false));
        using var auto = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        Assert.True(await new ObtainMethodsNavigator(auto).OpenDevelopmentAsync("test", default));
        Assert.Equal(drag ? 1 : 0, adb.Swipes.Count);
        Assert.Equal(drag ? 5 : 1, adb.ScreenshotCount);
        Assert.InRange(Assert.Single(adb.Taps).Y, 526, 545);
    }

    [Fact]
    public async Task ObtainMethods_NoMoveNeverTapsAnotherCardAndHonorsCancellation()
    {
        var screen = Empty();
        PasteTemplate(screen, "title_obtain_methods.png", 830, 69);
        Paste(screen, ConfigService.ResolvePath("resources/templates/common/close.png"), 779, 934);
        PasteTemplate(screen, "source_develop.png", 772, 480);
        PasteTemplate(screen, "source_move.png", 1534, 214);
        using var stop = new CancellationTokenSource();
        var adb = new FakeAdbService(Encode(screen))
        {
            BeforeScreenshotAsync = (number, _) =>
            {
                if (number == 4) stop.Cancel();
                return Task.CompletedTask;
            }
        };
        using var auto = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ObtainMethodsNavigator(auto).OpenDevelopmentAsync("test", stop.Token));
        Assert.Empty(adb.Taps);
    }

    [Fact]
    public async Task RecoverSlotListClosesObtainMethodsOnlyOnce()
    {
        var screen = Empty();
        PasteTemplate(screen, "title_obtain_methods.png", 830, 69);
        Paste(screen, ConfigService.ResolvePath("resources/templates/common/close.png"), 779, 933);
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_OBTAIN_RECOVERY_FRAME");
        var panel = string.IsNullOrEmpty(path) ? Encode(screen) : File.ReadAllBytes(path);
        var detailPath = Environment.GetEnvironmentVariable("GGEA_TEST_OBTAIN_RECOVERY_DETAIL");
        var listPath = Environment.GetEnvironmentVariable("GGEA_TEST_OBTAIN_RECOVERY_LIST");
        var detail = string.IsNullOrEmpty(detailPath) ? null : File.ReadAllBytes(detailPath);
        var list = string.IsNullOrEmpty(listPath) ? Encode(CreateList(true, false, true)) : File.ReadAllBytes(listPath);
        var adb = new FakeAdbService(panel);
        var delayed = 3;
        adb.ScreenshotProvider = () => adb.Taps.Count == 0 || delayed-- > 0 ? panel : adb.Taps.Count == 1 && detail is not null ? detail : list;
        using var auto = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        using var ocr = new OnnxTextRecognizer();
        using var service = new CharacterRequestService(auto, new TestLog(), ocr);
        Assert.True(await service.RecoverSlotListAsync("test", default));
        Assert.Equal(detail is null ? [(960, 994)] : new[] { (960, 994), (122, 51) }, adb.Taps.ToArray());
    }

    [Fact]
    public async Task RoadmapReturn_WaitsForSlowPageAndRetriesOnlyBack()
    {
        var frame = Empty();
        Paste(frame, ConfigService.ResolvePath("resources/templates/develop/title_develop.png"), 219, 19);
        Paste(frame, ConfigService.ResolvePath("resources/templates/develop/button_back.png"), 0, 1);
        // 可选的本地原图只参与回放，不随测试或产物发布。
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_ROADMAP_FRAME");
        var roadmap = string.IsNullOrEmpty(path) ? Encode(frame) : File.ReadAllBytes(path);
        var arrival = Empty();
        arrival.Bgra[0] = 173;
        var destination = Encode(arrival);
        var adb = new FakeAdbService(roadmap);
        var delayedFrames = 3;
        adb.ScreenshotProvider = () => adb.Taps.Count == 0 || delayedFrames-- > 0 ? roadmap : destination;
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        using var service = new CharacterRequestService(auto, log);
        var result = await service.WaitRoadmapReturnAsync("test", screen => screen.Bgra[0] == 173 ? "arrived" : null,
            () => true, default);
        Assert.Equal("arrived", result);
        var tap = Assert.Single(adb.Taps);
        Assert.InRange(tap.X, 0, 225);
        Assert.InRange(tap.Y, 0, 120);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task DeliveryLanding_PrefersCenterThenFindsEdge(bool centerPresent, bool duplicate)
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_DELIVERY_FRAME");
        var native = File.ReadAllBytes(string.IsNullOrEmpty(path)
            ? Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/ld-messer-landing.png") : path);
        var frame = ImageCodec.DecodePng(GameResolution.ReadPng(native).Normalize(native));
        // 中央和右侧都有目标时优先中央；仅右侧有目标时验证扩大搜索。
        for (int y = 235; duplicate && y < 640; y++)
        {
            var offset = (y * frame.Width + 845) * 4;
            Buffer.BlockCopy(frame.Bgra, offset, frame.Bgra, offset + 535 * 4, 495 * 4);
            if (!centerPresent) Array.Clear(frame.Bgra, offset, 495 * 4);
        }
        var adb = new FakeAdbService(Encode(frame));
        using var auto = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        using var ocr = new OnnxTextRecognizer();
        var landing = await new DeliveryDevelopmentService(auto, new TestLog(), ocr).ObserveLandingAsync("test",
            new(ConfigService.ResolvePath("resources/templates/develop/title_develop.png")),
            DevelopmentRequestIndex.DeliveryTemplate(string.IsNullOrEmpty(path) ? "1150000600" : "1125004900"), .86, .85, default);
        if (centerPresent)
        {
            Assert.InRange(landing.Unit!.Value.CenterX, 980, 1170);
            Assert.InRange(landing.Unit.Value.CenterY, 350, 540);
        }
        else
        {
            Assert.InRange(landing.Unit!.Value.CenterX, 1515, 1705);
            Assert.InRange(landing.Unit.Value.CenterY, 350, 540);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObtainMethods_OnlyMovesOnDevelopmentCard(bool scroll)
    {
        var screen = Empty();
        PasteTemplate(screen, "title_obtain_methods.png", 830, 69);
        Paste(screen, ConfigService.ResolvePath("resources/templates/common/close.png"), 779, 934);
        PasteTemplate(screen, "source_move.png", 1534, 214);
        // 起始帧仅下一卡有开发标题，上一卡的移动按钮不能授权点击。
        PasteTemplate(screen, "source_develop.png", 772, 480);
        var before = Encode(screen);
        PasteTemplate(screen, "source_move.png", 1534, 495);
        var ready = Encode(screen);
        var adb = new FakeAdbService(before);
        var oldFrames = 4;
        adb.ScreenshotProvider = () => scroll && (adb.Swipes.Count == 0 || oldFrames-- > 0) ? before : ready;
        using var auto = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        Assert.True(await new ObtainMethodsNavigator(auto).OpenDevelopmentAsync("device", default));
        Assert.Equal(scroll ? 1 : 0, adb.Swipes.Count);
        Assert.InRange(Assert.Single(adb.Taps).Y, 526, 545);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MesserLandingSelectsCenterAndRejectsBareType(bool includeTarget)
    {
        var frame = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures/Base/ld-messer-landing.png")));
        if (!includeTarget)
            for (var y = 0; y < frame.Height; y++)
                Array.Clear(frame.Bgra, (y * frame.Width + 530) * 4, (frame.Width - 530) * 4);
        var png = ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height);
        var adb = new FakeAdbService(GameResolution.ReadPng(png).Normalize(png));
        using var auto = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        var hit = await auto.MatchRoadmapImageAsync(await auto.ScreenshotAsync("device", default),
            ConfigService.ResolvePath(DevelopmentRequestIndex.DeliveryTemplate("1150000600")),
            new WaitOptions { Threshold = .86, Roi = new(360, 240, 1520, 700), RoadmapFixedScales = true });
        if (!includeTarget) Assert.Null(hit);
        else
        {
            Assert.NotNull(hit);
            Assert.InRange(hit.CenterX, 1050, 1110);
            Assert.InRange(hit.CenterY, 410, 465);
            using var ocr = new OnnxTextRecognizer();
            var landing = await new DeliveryDevelopmentService(auto, new TestLog(), ocr).ObserveLandingAsync(
                "device", new(ConfigService.ResolvePath("resources/templates/develop/title_develop.png")),
                DevelopmentRequestIndex.DeliveryTemplate("1150000600"), .86, .85, default);
            Assert.Equal(hit.Region, landing.Unit);

        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ObtainMethods_LandingRequiresStableColoredUnit(bool developed)
    {
        var screen = Empty();
        var title = ConfigService.ResolvePath("resources/templates/develop/title_develop.png");
        Paste(screen, title, 217, 14);
        PasteTemplate(screen, "roadmap_expand.png", 1780, 977);
        if (developed)
            Paste(screen, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/obtain_leo_landing.png"), 910, 333);
        var adb = new FakeAdbService(Encode(screen));
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        using var ocr = new OnnxTextRecognizer();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var landing = await new DeliveryDevelopmentService(auto, log, ocr)
                .ObserveLandingAsync("device", new(title), DevelopmentRequestIndex.DeliveryTemplate("1210001700"),
                    .86, .85, default, evidence: new(directory.FullName, log));
            if (developed)
            {
                Assert.InRange(landing.Unit!.Value.CenterX, 1040, 1085);
                Assert.InRange(landing.Unit.Value.CenterY, 419, 470);
            }
            else Assert.Null(landing.Unit);
        }
        finally { directory.Delete(true); }
        Assert.Empty(adb.Swipes);
        Assert.Empty(adb.Taps);
    }
}
