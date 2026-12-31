using System.IO;
using System.IO.Compression;
using System.Text.Json;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed class DeliveryLandingEvidenceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeliveryLanding_KeepsLastFrameForSearchTimeoutButNotUserCancellation(bool userStop)
    {
        using var caller = new CancellationTokenSource();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
        var adb = new FakeAdbService(TestImageFactory.StageFrame("resources/templates/develop/delivery/cancel.png", 718, 960));
        adb.BeforeScreenshotAsync = (index, ct) =>
        {
            if (index == 2) (userStop ? caller : budget).Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
        var service = new DeliveryDevelopmentService(auto, log, TapToNextOcrSamples.SharedOcr);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ObserveLandingAsync("replay",
                new(ConfigService.ResolvePath("resources/templates/develop/title_develop.png")),
                DevelopmentRequestIndex.DeliveryTemplate("1501000500"), .86, .84, budget.Token,
                evidence: new(directory.FullName, log), callerToken: caller.Token));
            Assert.Empty(adb.Taps);
            Assert.Equal(2, adb.ScreenshotCount);
            if (userStop) Assert.Empty(directory.GetFiles("*.zip"));
            else
            {
                using var zip = ZipFile.OpenRead(Assert.Single(directory.GetFiles("*.zip")).FullName);
                using var metadata = zip.GetEntry("diagnostic.json")!.Open();
                using var document = JsonDocument.Parse(metadata);
                Assert.Equal("search-timeout", document.RootElement.GetProperty("context").GetProperty("reason").GetString());
            }
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(1280, true)]
    [InlineData(1600, true)]
    [InlineData(1920, true)]
    [InlineData(2560, true)]
    [InlineData(1920, false)]
    public async Task DeliveryLanding_SavesLastFrameBeforeReturningMissingUnitOrFailingPage(int width, bool onMap)
    {
        const string title = "resources/templates/develop/title_develop.png";
        var offer = DevelopmentRequestIndex.FindSpecialDelivery("1501000100", 4)!;
        Assert.Equal("1501000500", offer.UnitId);
        var routes = DevelopmentRequestIndex.DeliveryTargets(offer, new());
        // 两帧位置不同。末帧丢失标题时不能沿用前一帧的路线图判断。
        var first = TestImageFactory.ThroughResolution(TestImageFactory.StageFrame(title, 217, 14), width);
        var last = TestImageFactory.ThroughResolution(onMap ? TestImageFactory.StageFrame(title, 217, 20)
            : ImageCodec.EncodePng(TestImageFactory.CreateBgra(1920, 1080, 20), 1920, 1080), width);
        var adb = new FakeAdbService(first);
        adb.EnqueueScreenshots(last);
        adb.ReadActiveTick = () => adb.ScreenshotCount * (GameTiming.RecognitionTimeoutMs / 2L);
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
        var service = new DeliveryDevelopmentService(auto, log, TapToNextOcrSamples.SharedOcr);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var observation = service.ObserveLandingAsync("replay", new(ConfigService.ResolvePath(title)),
                DevelopmentRequestIndex.DeliveryTemplate(offer.UnitId), .85, .85, default,
                evidence: new RecognitionEvidence(directory.FullName, log), routes: routes);
            if (onMap) Assert.Null((await observation).Unit);
            else await Assert.ThrowsAsync<InvalidOperationException>(() => observation);

            Assert.Equal(2, adb.ScreenshotCount);
            Assert.Empty(adb.Taps);
            Assert.Empty(adb.Swipes);
            using var zip = ZipFile.OpenRead(Assert.Single(directory.GetFiles("*.zip")).FullName);
            using var frame = zip.GetEntry("frame.png")!.Open();
            using var png = new MemoryStream();
            frame.CopyTo(png);
            Assert.Equal(last, png.ToArray());
            using var metadata = zip.GetEntry("diagnostic.json")!.Open();
            using var document = JsonDocument.Parse(metadata);
            Assert.Equal("delivery-development-landing", document.RootElement.GetProperty("kind").GetString());
            var context = document.RootElement.GetProperty("context");
            Assert.Equal(onMap ? "unit-not-recognized" : "landing-unconfirmed", context.GetProperty("reason").GetString());
            Assert.Equal(onMap ? 2 : 0, context.GetProperty("misses").GetInt32());
            Assert.Equal(offer.UnitId, context.GetProperty("unitId").GetString());
            Assert.Equal("ogk_g5010u00500.png", context.GetProperty("target").GetString());
            Assert.Equal("150101", context.GetProperty("candidateRoutes")[0].GetProperty("DiagramId").GetString());
            Assert.Equal(.86, context.GetProperty("threshold").GetDouble());
            Assert.True(context.GetProperty("expandedRoi").GetProperty("Width").GetInt32() >
                context.GetProperty("centerRoi").GetProperty("Width").GetInt32());
        }
        finally { directory.Delete(true); }
    }
}
