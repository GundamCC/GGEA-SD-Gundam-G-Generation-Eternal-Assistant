using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public class StoryTitleRecognitionTests
{
    [Theory]
    [InlineData("limited-daily-story_return", true)]
    [InlineData("limited-event-list", false)]
    [InlineData("limited-daily-hard1", false)]
    [InlineData("limited-daily-mission_ready", false)]
    [InlineData("medal-replay-supply", false)]
    public async Task OnlyStoryHomeMatches(string fixture, bool expected)
    {
        var png = File.ReadAllBytes(ConfigService.ResolvePath($"Fixtures/Navigation/{fixture}.png"));
        await VerifyFrame(png, expected);
    }

    internal static async Task VerifyFrame(byte[] png, bool expected)
    {
        using var automation = new AutomationService(new FakeAdbService(png), new TemplateMatcher(), new TestLog());
        var hit = await automation.MatchImageAsync(ImageCodec.DecodePng(png), EventStagesService.PathFor("story"),
            new WaitOptions { Roi = new Roi(190, 0, 470, 105), Threshold = .90 }, default);
        Assert.Equal(expected, hit is not null);
        if (hit is not null)
            Assert.InRange(hit.CenterX, 350, 365);
    }
}
