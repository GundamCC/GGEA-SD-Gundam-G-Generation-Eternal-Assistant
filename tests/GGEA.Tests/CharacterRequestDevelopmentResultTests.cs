using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public partial class CharacterRequestPageTests
{
    private static DevelopmentOrder WorkerDevelopmentOrder() => new(DevelopmentRequestIndex.Find("1430002500", 6)!, 0);

    [Fact]
    public async Task McGillisWorkerSkipsOnceAndUsesTheOnlyBackFrameAfterTheTitleFades()
    {
        var request = WorkerRequest();
        var showcase = WorkerDevelopmentFrames(request).Showcase;
        var arrival = Empty();
        Paste(arrival, request.DevelopTitleTemplatePath, 219, 19);
        PasteTemplate(arrival, "roadmap_expand.png", 1780, 977);
        var back = Empty();
        PasteTemplate(back, "roadmap_expand.png", 1780, 977);
        Paste(back, request.BackButtonTemplatePath, 0, 0);
        var adb = new FakeAdbService(showcase);
        adb.EnqueueScreenshots(showcase, Encode(arrival), Encode(back), Encode(Empty()));
        adb.ReadActiveTick = () => adb.ScreenshotCount * 350;
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
        await new DevelopService(auto, log).ReturnAfterRequestSubmissionAsync("replay", WorkerDevelopmentOrder(), request, default);
        Assert.Equal(4, adb.ScreenshotCount);
        Assert.Equal(2, adb.Taps.Count);
        Assert.True(adb.Taps[0].Y >= 900);
        Assert.Equal(WorkerButtonCenter(request.BackButtonTemplatePath, 0, 0), adb.Taps[1]);
    }

    [Fact]
    public async Task McGillisWorkerNeverAcceptsAStaleConfirmationOrTitleAloneAndSavesTheLastFrame()
    {
        var request = WorkerRequest();
        var old = ImageCodec.DecodePng(WorkerMap(request));
        Paste(old, request.ExecuteConfirmTemplatePath, 580, 900);
        var last = Empty();
        Paste(last, request.DevelopTitleTemplatePath, 219, 19);
        Paste(last, request.BackButtonTemplatePath, 0, 0);
        var adb = new FakeAdbService(Encode(old));
        adb.EnqueueScreenshots(Encode(last), WorkerMap(request));
        adb.ReadActiveTick = () => adb.ScreenshotCount * (request.DevelopWaitTimeoutMs - 1);
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DevelopService(auto, log).ReturnAfterRequestSubmissionAsync("replay", WorkerDevelopmentOrder(),
                    request, default, new RecognitionEvidence(directory.FullName, log)));
            Assert.Contains("未能确认返回路线图", error.Message);
            Assert.Empty(adb.Taps);
            Assert.Equal(2, adb.ScreenshotCount);
            using var zip = ZipFile.OpenRead(Assert.Single(directory.GetFiles("*.zip")).FullName);
            using var input = zip.GetEntry("frame.png")!.Open();
            using var png = new MemoryStream();
            input.CopyTo(png);
            Assert.True(last.Bgra.AsSpan().SequenceEqual(ImageCodec.DecodePng(png.ToArray()).Bgra));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task McGillisWorkerCancellingResultObservationPreventsAllInput()
    {
        var request = WorkerRequest();
        using var stop = new CancellationTokenSource();
        var adb = new FakeAdbService(WorkerMap(request))
        {
            BeforeScreenshotAsync = (_, _) => stop.CancelAsync()
        };
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DevelopService(auto, log).ReturnAfterRequestSubmissionAsync("replay", WorkerDevelopmentOrder(), request, stop.Token));
        Assert.Empty(adb.Taps);
    }
}
