using System.IO;
using GGEA.App.Automation;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed class LockedPrototypeWarningTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplaysWarningActions(bool protect)
    {
        byte[] Frame(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, $"Fixtures/Develop/locked_{name}.png"));
        var initial = Frame("off");
        var second = Frame(protect ? "confirm" : "on");
        var adb = new FakeAdbService(initial);
        adb.ScreenshotProvider = () => adb.Taps.Count == 0 ? initial : second;
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        var request = DevelopConfirmationTests.Request() with { ProtectLockedDevelopment = protect, DevelopWaitTimeoutMs = 4000 };
        var reader = new LockedPrototypeWarning(request.ExecuteConfirmTemplatePath);
        var outcome = await reader.HandleAsync(automation, "device", request, _ => { }, default);
        Assert.Equal(protect ? DevelopResult.LockedPrototypeCanceled : (DevelopResult?)null, outcome);
        Assert.Equal(2, adb.Taps.Count);
        Assert.InRange(adb.Taps[0].X, protect ? 590 : 1000, protect ? 950 : 1080);
        Assert.InRange(adb.Taps[1].X, protect ? 590 : 965, protect ? 950 : 1330);
    }

    [Theory]
    [InlineData("off", true, false)]
    [InlineData("on", true, true)]
    [InlineData("confirm", false, false)]
    public void ReadsControlsFromTheSameFrame(string name, bool warning, bool checkedBox)
    {
        var frame = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, $"Fixtures/Develop/locked_{name}.png")));
        var reader = new LockedPrototypeWarning("resources/templates/develop/button/button_execute.png");
        Assert.Equal(warning, reader.Visible(frame, default));
        Assert.Equal(warning, reader.ReadCancel(frame, true, default) is not null);
        Assert.Equal(!warning, reader.ReadCancel(frame, false, default) is not null);
        Assert.Equal(warning && !checkedBox, reader.ReadAuthorization(frame, false, default) is not null);
        Assert.Equal(checkedBox, reader.ReadAuthorization(frame, true, default) is not null);
    }
}
