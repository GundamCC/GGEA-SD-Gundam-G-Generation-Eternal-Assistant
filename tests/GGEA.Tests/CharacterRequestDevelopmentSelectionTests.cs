using System.IO;
using System.IO.Compression;
using System.Text.Json;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

public partial class CharacterRequestPageTests
{
    private static readonly string WorkerPath = ConfigService.ResolvePath("resources/templates/develop/dev_unit/ogk_g4300u03000.png");

    private static DevelopRequest WorkerRequest() => DevelopConfirmationTests.Request() with
    {
        DevelopTitleTemplatePath = ConfigService.ResolvePath("resources/templates/develop/title_develop.png"),
        DevelopAllTemplatePath = ConfigService.ResolvePath("resources/templates/develop/button/button_bulk_development.png"),
        BackButtonTemplatePath = ConfigService.ResolvePath("resources/templates/develop/button_back.png"),
        DevelopLayout = new() { Anchors = [new() { Name = "developTitle", X = 210, Y = 12, Width = 350, Height = 88 }] },
        TitleWaitMs = 1500, StepDelayMs = 0, DragDurationMs = 100, DevelopWaitTimeoutMs = 1200, MaxDragsPerDirection = 3
    };

    // 机体与画布控件取正式素材；可用本地诊断 ZIP 替换失败时的画布，用户截图不随测试分发。
    private static byte[] WorkerMap(DevelopRequest request, int? x = null, int y = 165)
    {
        var frame = Empty();
        DevelopmentMapTests.DrawMinimap(frame, DevelopmentMaps.Get("4300").Diagrams.First(d => d.Tab == 1));
        TestImageFactory.PasteColoredBlock(frame.Bgra, 1920, 1560, 976, 360, 104, 11, 66, 72);
        Paste(frame, request.DevelopTitleTemplatePath, 219, 19);
        Paste(frame, request.BackButtonTemplatePath, 0, 0);
        PasteTemplate(frame, "roadmap_expand.png", 1780, 977);
        if (x is int left)
        {
            using var artwork = Cv2.ImRead(WorkerPath, ImreadModes.Unchanged);
            using var sized = artwork.Resize(new Size(88, 65));
            using var mask = sized.ExtractChannel(3);
            using var destination = Mat.FromPixelData(1080, 1920, MatType.CV_8UC4, frame.Bgra);
            using var node = destination[new Rect(left, y, 88, 65)];
            sized.CopyTo(node, mask);
        }
        return Encode(frame);
    }

    private static byte[] MissedSelection(DevelopRequest request)
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_REQUEST_SELECTION_DIAGNOSTIC");
        if (string.IsNullOrEmpty(path)) return WorkerMap(request);
        using var zip = ZipFile.OpenRead(path);
        using var source = zip.GetEntry("frame.png")!.Open();
        using var png = new MemoryStream();
        source.CopyTo(png);
        return png.ToArray();
    }

    private static byte[] McGillisOrder(bool completed)
    {
        var frame = Empty();
        PasteTemplate(frame, "title_character_requests.png", 216, 17);
        PasteTemplate(frame, "button_next_character.png", 1869, 502);
        PasteTemplate(frame, "title_development.png", 1403, 246);
        Paste(frame, ConfigService.ResolvePath("resources/templates/common/back.png"), 40, 14);
        PasteTemplate(frame, completed ? "button_report.png" : "button_challenge.png", 1584, 837);
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures/Base");
        Paste(frame, Path.Combine(fixtures, "development_number6.png"), 1538, 243);
        Paste(frame, Path.Combine(fixtures, completed ? "development_three.png" : "development_zero.png"), 1703, 410);
        using var roles = JsonDocument.Parse(File.ReadAllBytes(ConfigService.ResolvePath("resources/data/strengthen_requests.json")));
        var role = roles.RootElement.EnumerateArray().Single(r => r.GetProperty("Id").GetString() == "1430002500");
        var patch = ImageCodec.DecodePng(role.GetProperty("Portrait").GetBytesFromBase64());
        int left = role.GetProperty("PortraitX").GetInt32(), top = role.GetProperty("PortraitY").GetInt32();
        for (int row = 0; row < patch.Height; row++)
            Buffer.BlockCopy(patch.Bgra, row * patch.Width * 4, frame.Bgra, ((top + row) * 1920 + left) * 4, patch.Width * 4);
        return Encode(frame);
    }

    private static (byte[] List, byte[] Done) WorkerSlotList(int activeSlot)
    {
        var slots = CreateList(locked: activeSlot != 2, thirdRank: activeSlot == 2, hasTitle: true);
        void CompleteSlot(int slot)
        {
            // 保留 y=677 的卡片边框，三栏都完成时仍须证明已回到列表。
            for (int y = 604; y < 677; y++) Array.Clear(slots.Bgra, (y * 1920 + 191 + 535 * slot) * 4, 166 * 4);
        }
        for (int slot = 0; slot < 3; slot++)
            if (slot != activeSlot) CompleteSlot(slot);
        var list = Encode(slots);
        CompleteSlot(activeSlot);
        return (list, Encode(slots));
    }

    private static (int X, int Y) WorkerButtonCenter(string path, int left, int top)
    {
        var image = ImageCodec.DecodePng(File.ReadAllBytes(path));
        return (left + image.Width / 2, top + image.Height / 2);
    }

    private static (byte[] Bulk, byte[] Prepared, byte[] Confirm, byte[] Showcase, byte[] Claim) WorkerDevelopmentFrames(DevelopRequest request)
    {
        byte[] Button(string path, int x, int y)
        {
            var f = Empty(); Paste(f, path, x, y); return Encode(f);
        }
        var bulk = Button(request.DevelopAllTemplatePath, 1598, 935);
        var preview = Empty();
        PastePreviewPortrait(preview, DevelopmentRequestIndex.Find("1430002500", 6)!.UnitId);
        Paste(preview, request.ExecuteDevelopTemplatePath, 968, 934);
        Paste(preview, ConfigService.ResolvePath("resources/templates/develop/button/set_min_button.png"), 1090, 801);
        Paste(preview, ConfigService.ResolvePath("resources/templates/develop/button/increment_button.png"), 1566, 801);
        var prepared = Encode(preview);
        var confirm = Button(request.ExecuteConfirmTemplatePath, 580, 900);
        var showcase = Button(request.ShowcaseTapToNextTemplatePath, 1080, 900);
        var reward = Empty();
        PasteTemplate(reward, "title_claim_result.png", 868, 60);
        var ok = ConfigService.ResolvePath("resources/templates/dialog/button_ok.png");
        var okImage = ImageCodec.DecodePng(File.ReadAllBytes(ok));
        Paste(reward, ok, 960 - okImage.Width / 2, 995 - okImage.Height / 2);
        return (bulk, prepared, confirm, showcase, Encode(reward));
    }

    [Fact]
    [Trait("Category", "Smoke")]
    public async Task McGillisWorkerMissReacquiresTheNodeAndReportsThreeFromTheOriginalSlot()
    {
        var request = WorkerRequest();
        var (list, done) = WorkerSlotList(0);
        var order = McGillisOrder(false);
        var report = McGillisOrder(true);
        var map = WorkerMap(request);
        var first = WorkerMap(request, 747);
        var missed = MissedSelection(request);
        var moving = WorkerMap(request, 815, 348);
        var stable = WorkerMap(request, 1020, 348);
        var (bulk, prepared, confirm, showcase, claim) = WorkerDevelopmentFrames(request);
        var empty = Encode(Empty());
        int movingFrames = 0, bulkFrames = 0;
        var adb = new FakeAdbService(list);
        adb.ScreenshotProvider = () => adb.Taps.Count switch
        {
            0 => list, 1 => order, 2 => map, 3 => first,
            4 => adb.Swipes.Count == 0 ? missed : movingFrames++ == 0 ? moving : stable,
            5 => bulkFrames++ == 0 ? bulk : empty,
            >= 6 and <= 9 => prepared, 10 => confirm, 11 => showcase,
            12 => map, 13 => report, 14 => claim, _ => done
        };
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log,
            tapToNextTemplatePaths: [request.ShowcaseTapToNextTemplatePath], tapToNextCheckDelayMs: 0, textOcr: ocr);
        using var service = new CharacterRequestService(auto, log, ocr, development: request);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var result = await service.RunFromListAsync("replay", stop.Token);
        Assert.True(result.FailedRoles.Count == 0, string.Join("\n", log.Entries.Select(e => e.Message)));
        Assert.Equal(1, result.Reported);
        Assert.Single(adb.Swipes);
        Assert.Equal(15, adb.Taps.Count);
        Assert.Equal((427, 410), adb.Taps[0]);
        Assert.Equal((1623, 857), adb.Taps[1]);
        Assert.Equal((198, 255), adb.Taps[2]);
        Assert.Equal((791, 197), adb.Taps[3]);
        Assert.Equal((1064, 380), adb.Taps[4]);
        Assert.Equal(1, bulkFrames);
        Assert.Equal(WorkerButtonCenter(request.DevelopAllTemplatePath, 1598, 935), adb.Taps[5]);
        Assert.Equal(WorkerButtonCenter(ConfigService.ResolvePath("resources/templates/develop/button/set_min_button.png"), 1090, 801), adb.Taps[6]);
        Assert.Equal((1625, 837), adb.Taps[7]);
        Assert.Equal(adb.Taps[7], adb.Taps[8]);
        Assert.Equal(WorkerButtonCenter(request.ExecuteDevelopTemplatePath, 968, 934), adb.Taps[9]);
        Assert.Equal(WorkerButtonCenter(request.ExecuteConfirmTemplatePath, 580, 900), adb.Taps[10]);
        Assert.Equal(WorkerButtonCenter(request.BackButtonTemplatePath, 0, 0), adb.Taps[12]);
        Assert.Equal((1623, 857), adb.Taps[13]);
        Assert.Equal((960, 995), adb.Taps[^1]);
        Assert.Contains(log.Entries, e => e.Message.Contains("第 1 栏已领取委托奖励"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task McGillisWorkerReturnsWithoutShowcaseAndChecksOriginalOrder(bool completed)
    {
        var request = WorkerRequest();
        var (list, done) = WorkerSlotList(2);
        var order = McGillisOrder(false);
        var returned = completed ? McGillisOrder(true) : order;
        var map = WorkerMap(request);
        var first = WorkerMap(request, 747);
        var (bulk, prepared, confirm, _, claim) = WorkerDevelopmentFrames(request);
        // 二次确认后先残留一帧确认框，随后直接回到路线图，全程没有展示页。
        int afterConfirm = 0, afterReturn = 0;
        var adb = new FakeAdbService(list);
        adb.ScreenshotProvider = () => adb.Taps.Count switch
        {
            0 => list, 1 => order, 2 => map, 3 => first, 4 => bulk,
            >= 5 and <= 8 => prepared, 9 => confirm,
            10 => afterConfirm++ == 0 ? confirm : map,
            11 => afterReturn++ == 0 ? order : returned, 12 when completed => claim, _ => completed ? done : list
        };
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log,
            tapToNextTemplatePaths: [request.ShowcaseTapToNextTemplatePath], tapToNextCheckDelayMs: 0, textOcr: ocr);
        using var service = new CharacterRequestService(auto, log, ocr, development: request);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var result = await service.RunFromListAsync("replay", stop.Token);
        Assert.True(afterConfirm >= 2, string.Join("\n", log.Entries.Select(e => e.Message)));
        Assert.True(afterReturn >= 2);
        Assert.Empty(adb.Swipes);
        Assert.Equal(completed ? 13 : 12, adb.Taps.Count);
        Assert.Equal((1497, 410), adb.Taps[0]);
        Assert.Equal((1623, 857), adb.Taps[1]);
        var execute = WorkerButtonCenter(request.ExecuteDevelopTemplatePath, 968, 934);
        var submit = WorkerButtonCenter(request.ExecuteConfirmTemplatePath, 580, 900);
        Assert.Equal(execute, adb.Taps[8]);
        Assert.Equal(submit, adb.Taps[9]);
        Assert.Single(adb.Taps, tap => tap == execute);
        Assert.Single(adb.Taps, tap => tap == submit);
        Assert.Equal(WorkerButtonCenter(request.BackButtonTemplatePath, 0, 0), adb.Taps[10]);
        if (completed)
        {
            Assert.Empty(result.FailedRoles);
            Assert.Equal(1, result.Reported);
            Assert.Equal((1623, 857), adb.Taps[11]);
            Assert.Equal((960, 995), adb.Taps[12]);
            Assert.Contains(log.Entries, e => e.Message.Contains("第 3 栏已领取委托奖励"));
        }
        else
        {
            Assert.Equal(0, result.Reported);
            var failure = Assert.Single(result.FailedRoles);
            Assert.Contains("第 3 栏未完成", failure);
            Assert.Contains("0/3", failure);
            Assert.Equal(WorkerButtonCenter(ConfigService.ResolvePath("resources/templates/common/back.png"), 40, 14), adb.Taps[11]);
        }
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1280, 720)]
    public async Task FirstDraggedSelectionClicksAndRecordsTheSettledNode(int width, int height)
    {
        var request = WorkerRequest();
        var offer = DevelopmentRequestIndex.Find("1430002500", 6)!;
        byte[] Device(byte[] png) => ResolutionReplay.Png(png, width, height);
        var entry = Device(WorkerMap(request));
        var positions = new[] { 815, 1002, 1017 };
        var moving = positions.Select(x => Device(WorkerMap(request, x, 348))).ToArray();
        var detail = Empty();
        Paste(detail, request.DevelopAllTemplatePath, 1598, 935);
        var opened = Device(Encode(detail));
        int reads = 0;
        var adb = new FakeAdbService(entry);
        adb.ScreenshotProvider = () => adb.Taps.Count > 0 ? opened : adb.Swipes.Count == 0 ? entry :
            moving[Math.Min(reads++, moving.Length - 1)];
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        using var stop = new CancellationTokenSource(DevelopmentSearchBudget.Limit);
        var saved = new Dictionary<string, byte[]>();
        await new DevelopService(auto, log, true).OpenRequestUnitAsync("replay", offer, request, WorkerPath,
            request.DevelopTitleTemplatePath, stop.Token, record: (stage, png) => saved[stage] = png);
        var tap = Assert.Single(adb.Taps);
        Assert.InRange(tap.X, 1058, 1064);
        Assert.InRange(tap.Y, 377, 383);
        Assert.True(reads >= 4);
        Assert.Equal(moving[^1], saved["map-1"]);
        Assert.Equal(opened, saved["detail-1"]);
    }

    [Fact]
    public async Task WrongDetailReturnsToMapAndWaitsForLateArtBeforeAllowingBulk()
    {
        var request = WorkerRequest() with { DevelopWaitTimeoutMs = 3500 };
        var offer = new DevelopmentOffer("test", "3300", "1330001800", "渣古战士",
            "resources/templates/develop/dev_unit/ogk_g3300u01800.png", 1, 3500);
        var diagram = DevelopmentMaps.Get(offer.SeriesId).Diagrams.Single(d => d.Tab == 1);
        string unitPath = ConfigService.ResolvePath(offer.Template);
        byte[] Board(int cx)
        {
            var board = Empty();
            DevelopmentMapTests.DrawMinimap(board, diagram);
            Paste(board, request.DevelopTitleTemplatePath, 219, 19);
            using var native = Cv2.ImRead(unitPath, ImreadModes.Unchanged);
            using var sprite = native.Resize(default, 1.3, 1.3);
            using var mask = sprite.ExtractChannel(3);
            using var raw = Mat.FromPixelData(1080, 1920, MatType.CV_8UC4, board.Bgra);
            using var at = raw[new Rect(cx - sprite.Width / 2, 395 - sprite.Height / 2, sprite.Width, sprite.Height)];
            sprite.CopyTo(at, mask);
            return Encode(board);
        }
        byte[] Detail(string? id)
        {
            var frame = Empty();
            Paste(frame, request.DevelopAllTemplatePath, 1598, 935);
            Paste(frame, ConfigService.ResolvePath("resources/templates/develop/delivery/cancel.png"), 718, 960);
            if (id is not null) PasteDetailArt(frame, id);
            return Encode(frame);
        }
        var map = Board(800);
        var returned = Board(1080);
        var wrong = Detail("1370001300");
        var loading = Detail(null);
        var correct = Detail(offer.UnitId);
        int reads = 0;
        var adb = new FakeAdbService(map);
        adb.ScreenshotProvider = () => adb.Taps.Count switch
        {
            0 => map, 1 => wrong, 2 => returned, _ => reads++ == 0 ? loading : correct
        };
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        var saved = new Dictionary<string, byte[]>();
        var bulk = await new DevelopService(auto, log, true).OpenRequestUnitAsync("replay", offer, request,
            unitPath, request.DevelopTitleTemplatePath, default, diagram, (key, png) => saved[key] = png);
        Assert.InRange(bulk.CenterX, 1600, 1875);
        Assert.Equal(3, adb.Taps.Count);
        Assert.InRange(adb.Taps[1].X, 665, 900);
        Assert.InRange(adb.Taps[1].Y, 920, 1060);
        Assert.InRange(adb.Taps[0].X, 795, 805);
        Assert.InRange(adb.Taps[2].X, 1075, 1085);
        Assert.Equal(wrong, saved["detail-1"]);
        Assert.Equal(correct, saved["detail-2"]);
        Assert.True(reads >= 2);
    }

    [Fact]
    public async Task UnknownPageAfterSelectingWorkerStopsBeforeAnyRetryOrDevelopment()
    {
        var request = WorkerRequest() with { DevelopWaitTimeoutMs = 120 };
        var target = WorkerMap(request, 747);
        var unknown = Encode(Empty());
        var adb = new FakeAdbService(target);
        adb.ScreenshotProvider = () => adb.Taps.Count < 2 ? target : unknown;
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        var order = new DevelopmentOrder(DevelopmentRequestIndex.Find("1430002500", 6)!, 0);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DevelopService(auto, log, true).DevelopForCharacterAsync("replay", order, request, default));
        Assert.Contains("无法确认当前页面", ex.Message);
        Assert.Equal(new[] { (198, 255), (791, 197) }, adb.Taps);
        Assert.Empty(adb.Swipes);
    }

    [Fact]
    public void CommissionSmallWorkerNeedsItsInternalTextureEvenAtCalibratedSize()
    {
        using var source = Cv2.ImRead(WorkerPath, ImreadModes.Unchanged);
        using var resized = source.Resize(new Size(88, 65));
        using var color = resized.CvtColor(ColorConversionCodes.BGRA2BGR);
        using var alpha = resized.ExtractChannel(3);
        using var mask = alpha.Threshold(254, 255, ThresholdTypes.Binary);
        var mean = color.Mean(mask);
        // 保留棋子轮廓和配色，但移去内部明暗，模拟固定小图上仅凭配色取得的高分。
        using var wrong = new Mat(color.Size(), color.Type(), mean);
        using var screen = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(8));
        using var region = screen[new Rect(747, 165, 88, 65)];
        wrong.CopyTo(region, mask);
        using var score = region.MatchTemplate(color, TemplateMatchModes.CCorrNormed, mask);
        Assert.True(score.At<float>(0, 0) > .90);
        var recognizer = new RoadmapUnitRecognizer();
        var prepared = new RoadmapUnitTemplate(File.ReadAllBytes(WorkerPath));
        var roi = new Roi(700, 135, 200, 115);
        Assert.Null(recognizer.Match(screen.ToBytes(".png"), prepared, .86, roi, fixedScales: true, adaptiveSmall: true));
        color.CopyTo(region, mask);
        var hit = recognizer.Match(screen.ToBytes(".png"), prepared, .86, roi, fixedScales: true, adaptiveSmall: true);
        Assert.NotNull(hit);
        Assert.Equal((791, 197), (hit.CenterX, hit.CenterY));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdenticalUnitArtworkCannotAuthorizeSelectionInAnotherOrUnreadableWork(bool wrongWork)
    {
        var request = WorkerRequest() with { TitleWaitMs = 100 };
        var frame = ImageCodec.DecodePng(WorkerMap(request, 747));
        using (var raw = Mat.FromPixelData(1080, 1920, MatType.CV_8UC4, frame.Bgra))
        using (var mini = raw[new Rect(54, 640, 279, 435)]) mini.SetTo(0);
        if (wrongWork) DevelopmentMapTests.DrawMinimap(frame, DevelopmentMaps.Get("2000").Diagrams[0]);
        var adb = new FakeAdbService(Encode(frame));
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        var offer = DevelopmentRequestIndex.Find("1430002500", 6)!;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DevelopService(auto, log, true).OpenRequestUnitAsync("replay", offer, request, WorkerPath, request.DevelopTitleTemplatePath, default));
        Assert.Contains(wrongWork ? "2000" : "未能从路线图缩略图确认", error.Message);
        Assert.Empty(adb.Swipes);
        Assert.Empty(adb.Taps);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CharacterCommissionRequiresCorrectSmallPortraitBeforeQuantityAndBeforeExecution(bool wrongAtEntry)
    {
        var order = new DevelopmentOrder(DevelopmentRequestIndex.Find("1430002500", 6)!, 2);
        var request = WorkerRequest();
        var map = WorkerMap(request, 747);
        var detail = Empty();
        Paste(detail, request.DevelopAllTemplatePath, 1598, 935);
        var detailPng = Encode(detail);
        var preview = Empty();
        Paste(preview, request.ExecuteDevelopTemplatePath, 968, 934);
        Paste(preview, ConfigService.ResolvePath("resources/templates/develop/button/set_min_button.png"), 1090, 801);
        PastePreviewPortrait(preview, order.Offer.UnitId);
        var correct = Encode(preview);
        PastePreviewPortrait(preview, "1370001300");
        var wrong = Encode(preview);
        var adb = new FakeAdbService(map);
        adb.ScreenshotProvider = () => adb.Taps.Count switch { < 2 => map, 2 => detailPng, 3 when !wrongAtEntry => correct, _ => wrong };
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DevelopService(auto, log, true).DevelopForCharacterAsync("replay", order, request, default));
        Assert.Contains("目标机体小图", ex.Message);
        Assert.Equal(wrongAtEntry ? 3 : 4, adb.Taps.Count);
        Assert.DoesNotContain(adb.Taps, tap => tap.X is > 950 and < 1370 && tap.Y > 920);
    }
}
