using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed class EventStageDownloadTests
{
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(false, 3)]
    [InlineData(false, 1, true)]
    public async Task DownloadDialogWinsOverVisibleStageTitle(bool allow, int framesWithoutCancel, bool alternating = false)
    {
        byte[] Frame(string name) => File.ReadAllBytes(ConfigService.ResolvePath($"Fixtures/Navigation/{name}.png"));
        var story = Frame("limited-daily-story_return");
        var stages = Frame("limited-daily-hard1");
        var overlay = ImageCodec.DecodePng(stages);
        string Button(string name) => ConfigService.ResolvePath($"resources/templates/dialog/{name}.png");
        (int, int) Paste(string name, int x)
        {
            var image = ImageCodec.DecodePng(File.ReadAllBytes(Button(name)));
            for (int y = 0; y < image.Height; y++)
                Buffer.BlockCopy(image.Bgra, y * image.Width * 4, overlay.Bgra,
                    ((800 + y) * overlay.Width + x) * 4, image.Width * 4);
            return (x + image.Width / 2, 800 + image.Height / 2);
        }
        var download = Paste("download", 990);
        var downloadOnly = ImageCodec.EncodePng(overlay.Bgra, overlay.Width, overlay.Height);
        var cancel = Paste("cancel", 560);
        var modal = ImageCodec.EncodePng(overlay.Bgra, overlay.Width, overlay.Height);
        if (alternating)
        {
            var cancelOnly = ImageCodec.DecodePng(stages);
            DismantleEntryTests.Paste(cancelOnly.Bgra, "resources/templates/dialog/cancel.png", 560, 800);
            modal = ImageCodec.EncodePng(cancelOnly.Bgra, cancelOnly.Width, cancelOnly.Height);
        }
        var adb = new FakeAdbService(story);
        int afterDownload = 0;
        int dialogFrames = 0;
        adb.ScreenshotProvider = () =>
        {
            if (adb.Taps.Count == 0) return story;
            if (adb.Taps.Count == 1) return ++dialogFrames <= framesWithoutCancel ? downloadOnly : modal;
            return ++afterDownload is 1 or 3 ? modal : stages;
        };
        var matcher = new TemplateMatcher();
        var log = new TestLog();
        using var automation = new AutomationService(adb, matcher, log);
        var dialog = new DownloadDialogService(automation, matcher, log, Button("download"), Button("cancel"), .85);
        var service = new EventStagesService(automation, "test", downloadDialog: dialog, allowDownload: allow);
        if (allow)
        {
            Assert.True(await service.EnterAsync(false, default));
            Assert.Equal(5, afterDownload);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.EnterAsync(false, default));
            Assert.Contains("未允许下载", error.Message);
            Assert.Equal(framesWithoutCancel + 1, dialogFrames);
        }
        Assert.Equal(new[] { (1240, 407), allow ? download : cancel }, adb.Taps);
    }
}
