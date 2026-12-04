using System.IO;
using System.Text.Json;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

public partial class CharacterRequestPageTests
{
    private static byte[] EdgeView(int width, int height)
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_CLIPPED_ROADMAP");
        if (!string.IsNullOrEmpty(path))
        {
            // 用户附件是游戏窗口裁图，先还原到标准坐标，再经过生产设备尺寸归一化。
            using var supplied = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
            using var normalized = supplied.Resize(new Size(1920, 1080));
            return ResolutionReplay.Png(normalized.ToBytes(".png"), width, height);
        }
        using var board = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(79, 63, 19));
        Cv2.Rectangle(board, new Rect(0, 100, 354, 980), Scalar.White, -1);
        Cv2.Rectangle(board, new Rect(1200, 115, 650, 110), Scalar.White, -1);
        Cv2.Rectangle(board, new Rect(1775, 972, 80, 78), Scalar.White, -1);
        Cv2.Ellipse(board, new Point(1540, 1065), new Size(100, 94), 0, 0, 360, new Scalar(142, 63, 129), -1);
        return ResolutionReplay.Png(board.ToBytes(".png"), width, height);
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1280, 720)]
    public async Task ClippedRoadmapReframesFromClearCanvasAndFindsBottomUnitDespiteHudDuplicates(int width, int height)
    {
        var entry = EdgeView(width, height);
        Assert.True(RoadmapViewport.InwardDrag(ImageCodec.DecodePng(entry)) is { X: < 0, Y: < 0 });
        var after = ImageCodec.DecodePng(WorkerMap(WorkerRequest(), 1360, 959));
        // 同一张立绘复制到奖励条和展开按钮上。只有中下方真实机体可以点击。
        using (var bg = Mat.FromPixelData(1080, 1920, MatType.CV_8UC4, after.Bgra))
        using (var copy = bg[new Rect(1360, 959, 88, 65)].Clone())
        {
            foreach (var p in new[] { new Point(1370, 144), new Point(1774, 973), new Point(194, 350) })
            {
                using var ui = bg[new Rect(p, copy.Size())];
                copy.CopyTo(ui);
            }
        }
        var moved = ResolutionReplay.Png(Encode(after), width, height);
        var adb = new FakeAdbService(entry);
        adb.ScreenshotProvider = () => adb.Swipes.LastOrDefault() is { X1: 1120, Y1: 585, X2: < 1120, Y2: < 585 } ? moved : entry;
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var hit = await new DevelopService(auto, log, true).FindOnRoadmapCoreAsync("replay", WorkerPath, "", 3,
            150, .86, "", .84, timeout.Token, true, DevelopmentMaps.Get("4300"));
        Assert.NotNull(hit);
        Assert.InRange(hit.CenterX, 1399, 1409);
        Assert.InRange(hit.CenterY, 985, 997);
        Assert.Single(adb.Swipes);
        Assert.Empty(adb.Taps);
    }

    private static void PastePreviewPortrait(ScreenImage frame, string id)
    {
        using var stream = typeof(DevelopService).Assembly.GetManifestResourceStream($"GGEA.Preview.{id}.png")!;
        using var data = new MemoryStream();
        stream.CopyTo(data);
        using var patch = Cv2.ImDecode(data.ToArray(), ImreadModes.Unchanged);
        using var sized = patch.Resize(new Size(95, 75));
        using var alpha = sized.ExtractChannel(3);
        using var bg = Mat.FromPixelData(1080, 1920, MatType.CV_8UC4, frame.Bgra);
        using var area = bg[new Rect(170, 253, 95, 75)];
        sized.CopyTo(area, alpha);
    }

#if DEBUG
    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1280, 720)]
    public void EachBaselineMatchesItsOwnSmallMapArtworkAndItsDiagram(int width, int height)
    {
        var bases = DevelopmentRequestIndex.PreviewCases(17).Where(c => c.Id.StartsWith("base-")).ToArray();
        Assert.Equal(32, bases.Length);
        var recognizer = new RoadmapUnitRecognizer();
        foreach (var item in bases)
        {
            var target = item.Target;
            var diagram = DevelopmentMaps.Get(target.SeriesId).Diagrams.Single(d => d.Id == item.DiagramId);
            var frame = Empty();
            DevelopmentMapTests.DrawMinimap(frame, diagram);
            var path = ConfigService.ResolvePath(target.Template);
            var prepared = RoadmapUnitTemplate.ForAsset(File.ReadAllBytes(path), path);
            using var art = Cv2.ImRead(path, ImreadModes.Unchanged);
            using var canvas = Mat.FromPixelData(1080, 1920, MatType.CV_8UC4, frame.Bgra);
            foreach (double scale in new[] { RoadmapUnitTemplate.SmallScale, RoadmapUnitTemplate.InitialSmallScale })
            {
                using var area = canvas[new Rect(620, 300, 430, 330)];
                area.SetTo(new Scalar(83, 71, 26, 255));
                int w = (int)Math.Round(art.Width * scale);
                using var sprite = art.Resize(new Size(w, Math.Round(art.Height * (double)w / art.Width)));
                using var alpha = sprite.ExtractChannel(3);
                using var spot = canvas[new Rect(700, 340, w, sprite.Height)];
                sprite.CopyTo(spot, alpha);
                var png = ResolutionReplay.Png(Encode(frame), width, height);
                Assert.Equal((target.SeriesId, diagram.Id), DevelopmentMinimap.Identify(ImageCodec.DecodePng(png), default));
                var hit = recognizer.MatchOnCanvas(png, prepared, .86, new(620, 300, 430, 330), default, true, false, true, true);
                Assert.True(hit is not null && Math.Abs(hit.CenterX - (700 + w / 2)) <= 4 &&
                    Math.Abs(hit.CenterY - (340 + sprite.Height / 2)) <= 4, $"{width} {item.Id} {target.UnitName} {scale} {hit}");
            }
        }
    }

    private static byte[] PreviewFrame(string id)
    {
        var frame = Empty();
        Paste(frame, ConfigService.ResolvePath("resources/templates/develop/delivery/preview.png"), 879, 65);
        Paste(frame, ConfigService.ResolvePath("resources/templates/develop/delivery/cancel.png"), 718, 960);
        PastePreviewPortrait(frame, id);
        return Encode(frame);
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1280, 720)]
    public void EveryShuffledCaseHasTheRightDistinctPreviewPortrait(int width, int height)
    {
        var cases = DevelopmentRequestIndex.PreviewCases(4200);
        Assert.Equal(139, cases.Count(c => c.Id.StartsWith("request-")));
        Assert.Equal(32, cases.Count(c => c.Id.StartsWith("base-")));
        Assert.Equal(171, cases.Select(c => c.Id).Distinct().Count());
        Assert.Equal(cases, DevelopmentRequestIndex.PreviewCases(4200));
        Assert.NotEqual(cases.Select(c => c.Id), DevelopmentRequestIndex.PreviewCases(4201).Select(c => c.Id));
        using var icons = new DevelopmentPreviewPortraits(cases.Select(c => c.Target.UnitId));
        var seen = cases.Select(c => c.Target.UnitId).Distinct().ToDictionary(id => id,
            id => icons.Identify(ResolutionReplay.Screen(PreviewFrame(id), width, height), default));
        foreach (var c in cases)
            Assert.True(seen[c.Target.UnitId].Accepts(c.Target.UnitId), $"{c.Id} {c.Target.UnitName}: {seen[c.Target.UnitId]}");
    }

    [Theory]
    [InlineData(1920, 1080, false)]
    [InlineData(1920, 1080, true)]
    [InlineData(1280, 720, false)]
    [InlineData(1280, 720, true)]
    public async Task PreviewRunSavesEvidenceChecksIdentityAndOnlyCancels(int width, int height, bool wrongUnit)
    {
        var root = Directory.CreateTempSubdirectory("ggea-preview-replay-");
        try
        {
            var request = WorkerRequest() with { DevelopWaitTimeoutMs = 2600 };
            var cases = DevelopmentRequestIndex.PreviewCases(99);
            var task = cases.Single(c => c.Id == "base-10");
            var series = DevelopmentMaps.Get("10");
            var list = DevelopmentMapTests.Canvas("ld-original-gundam-first-row", 100, 130);
            Paste(list, ConfigService.ResolvePath("resources/templates/develop/series_list_header.png"), 700, 145);
            var selected = ImageCodec.DecodePng(DevelopmentMapTests.EmptyDiagram(series, request.DevelopTitleTemplatePath, 1));
            DevelopmentMapTests.DrawMinimap(selected, series.Diagrams.Single(d => d.Id == task.DiagramId));
            Paste(selected, request.BackButtonTemplatePath, 0, 0);
            PasteTemplate(selected, "roadmap_expand.png", 1780, 977);
            using (var art = Cv2.ImRead(ConfigService.ResolvePath(task.Target.Template), ImreadModes.Unchanged))
            using (var sized = art.Resize(new Size(), 1.3, 1.3))
            using (var bg = Mat.FromPixelData(1080, 1920, MatType.CV_8UC4, selected.Bgra))
            using (var roi = bg[new Rect(915, 460, sized.Width, sized.Height)])
            using (var mask = sized.ExtractChannel(3)) sized.CopyTo(roi, mask);
            var detail = Empty();
            Paste(detail, request.DevelopAllTemplatePath, 1598, 935);
            Paste(detail, ConfigService.ResolvePath("resources/templates/develop/delivery/cancel.png"), 718, 960);
            var native = Environment.GetEnvironmentVariable("GGEA_TEST_FOREIGN_PREVIEW");
            var expectedPreview = wrongUnit && !string.IsNullOrEmpty(native) ? File.ReadAllBytes(native) :
                PreviewFrame(wrongUnit ? cases.First(c => c.Target.UnitId != task.Target.UnitId).Target.UnitId : task.Target.UnitId);
            var late = Empty();
            Paste(late, ConfigService.ResolvePath("resources/templates/develop/delivery/preview.png"), 879, 65);
            var detailPath = Environment.GetEnvironmentVariable("GGEA_TEST_UNIT_DETAIL");
            var detailPng = string.IsNullOrEmpty(detailPath) ? Encode(detail) : File.ReadAllBytes(detailPath);
            var frames = new[] { Encode(list), Encode(selected), detailPng, expectedPreview, Encode(late) }
                .Select(f => ResolutionReplay.Png(f, width, height)).ToArray();
            int previewReads = 0, stage = 0, applied = 0;
            var adb = new FakeAdbService(frames[0])
            {
                BeforeScreenshotAsync = (_, token) => Task.Delay(width == 1920 ? 17 : 100, token)
            };
            adb.ScreenshotProvider = () =>
            {
                while (applied < adb.Taps.Count)
                {
                    var (x, y) = adb.Taps[applied++];
                    stage = (stage, x, y) switch {
                        (0, > 445 and < 750, > 245 and < 420) => 1,
                        (1, > 915 and < 1270, > 460 and < 750) => 2,
                        (2, > 1560, > 900) => 3,
                        (3, > 650 and < 900, > 920) => 2,
                        (2, > 650 and < 900, > 920) => 1,
                        (1, < 215, < 110) => 0,
                        _ => throw new InvalidOperationException($"Unexpected input {stage} {x},{y}") };
                }
                return stage == 3 && previewReads++ == 0 ? frames[4] : frames[stage];
            };
            var log = new TestLog();
            using var auto = new AutomationService(adb, new TemplateMatcher(), log);
            using var portraits = new DevelopmentPreviewPortraits(cases.Select(c => c.Target.UnitId));
            var mapFrame = ImageCodec.DecodePng(frames[1]);
            Assert.True(await new DevelopService(auto, log).IsOpenRequestCanvasAsync(mapFrame, request.DevelopTitleTemplatePath, request.TitleThreshold, default), "路线图标题和展开控件");
            Assert.NotNull(await auto.MatchImageAsync(mapFrame, request.BackButtonTemplatePath, new() { Roi = new(0, 0, 360, 145), Threshold = .85 }));
            var report = new DevelopmentPreviewReport(root.FullName, "replay", new(width, height), 99, [task]);
            var run = new DevelopmentPreviewRunner(auto, log, "replay", request, report, portraits);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            await run.StartAtListAsync(_ => throw new InvalidOperationException("already on list"), stop.Token);
            var messages = new List<string>();
            var error = await Record.ExceptionAsync(() => report.RunAsync(run.ProbeAsync, run.ReturnToListAsync, messages.Add, stop.Token));
            Assert.True(error is null, $"{error?.Message} stage={stage} taps={string.Join(" ", adb.Taps)}\n" +
                string.Join("\n", messages.Concat(log.Entries.Select(e => e.Message))));
            var row = Assert.Single(report.Entries);
            Assert.True(row.Status == (wrongUnit ? "failed" : "passed"), row.Stage + " " + row.Detail);
            Assert.Equal(task.Target.SeriesId, row.ObservedSeriesId);
            Assert.Equal(task.DiagramId, row.ObservedDiagramId);
            Assert.Equal(wrongUnit ? null : task.Target.UnitId, row.ConfirmedUnitId);
            Assert.Equal(wrongUnit ? 0 : 1, report.Passed);
            Assert.Equal(6, adb.Taps.Count);
            Assert.Equal(0, stage);
            Assert.Equal(frames[1], File.ReadAllBytes(Path.Combine(report.DirectoryPath, row.Screenshots["map-1"])));
            Assert.Equal(frames[2], File.ReadAllBytes(Path.Combine(report.DirectoryPath, row.Screenshots["detail-1"])));
            Assert.Equal(frames[3], File.ReadAllBytes(Path.Combine(report.DirectoryPath, row.Screenshots["preview"])));
            using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(report.DirectoryPath, "results.json")));
            Assert.Equal(report.Passed, json.RootElement.GetProperty("Passed").GetInt32());
            Assert.Equal(!wrongUnit, json.RootElement.GetProperty("AllPassed").GetBoolean());
            Assert.True(json.RootElement.GetProperty("Finished").GetBoolean());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task PreviewReportKeepsUnrunCasesAndRejectsMissingEvidence()
    {
        var root = Directory.CreateTempSubdirectory("ggea-preview-report-");
        try
        {
            var cases = DevelopmentRequestIndex.PreviewCases(71).Take(3).ToArray();
            var report = new DevelopmentPreviewReport(root.FullName, "replay", new(1280, 720), 71, cases);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => report.RunAsync((entry, _) =>
            {
                entry.Portrait = new(entry.Task.Target.UnitId, 1, 1);
                return Task.CompletedTask;
            }, (entry, _) => Task.FromResult(entry.Number == 1), _ => { }, default));
            Assert.Equal(new[] { "failed", "failed", "pending" }, report.Entries.Select(e => e.Status));
            Assert.Equal(error.Message, report.StopReason);
            using var file = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(report.DirectoryPath, "results.json")));
            Assert.Equal(1, file.RootElement.GetProperty("Incomplete").GetInt32());
            Assert.False(file.RootElement.GetProperty("AllPassed").GetBoolean());
            Assert.Equal(720, file.RootElement.GetProperty("Resolution").GetProperty("Height").GetInt32());
        }
        finally { root.Delete(true); }
    }
#endif
}
