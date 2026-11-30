using System.IO;
using GGEA.App.Config;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

public sealed class StoryBannerRecognitionTests
{
    private static string Logo(string series) =>
        ConfigService.ResolvePath($"resources/templates/logo/logo_l_series_{series}.png");

    [Fact]
    public void PreviousEventIsLocatedByItsFeaturesInTheList()
    {
        var frame = ImageCodec.DecodePng(File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/limited-event-list.png")));
        var previous = new FierceEnemyAssaultRecognizer(Logo("2170"));
        var hit = previous.MatchStoryFeatures(frame, default);
        Assert.NotNull(hit);
        Assert.InRange(hit.CenterX, 286, 300);
        Assert.Null(new FierceEnemyAssaultRecognizer(Logo("0290")).MatchStoryBanner(frame, default));
    }

    [Theory]
    [InlineData("0290", .193, 30, 84)]
    [InlineData("2170", .378, 210, 858)]
    [InlineData("0290", .426, 188, 540)]
    public void FindsCardsBetweenPresetScales(string series, double scale, int x, int y)
    {
        var frame = Card(series, scale, x, y, out var size);
        var logo = new FierceEnemyAssaultRecognizer(Logo(series));
        var hit = logo.MatchStoryFeatures(frame, default);
        Assert.NotNull(hit);
        Assert.InRange(hit.CenterX, x + size.Width / 2 - 4, x + size.Width / 2 + 4);
        Assert.InRange(hit.CenterY, y + size.Height / 2 - 4, y + size.Height / 2 + 4);
    }

    [Fact]
    public void RightPosterAloneCannotSelectAnEvent()
    {
        var frame = Card("0290", .32, 820, 300, out _);
        Assert.Null(new FierceEnemyAssaultRecognizer(Logo("0290")).MatchStoryBanner(frame, default));
    }

    private static ScreenImage Card(string series, double scale, int x, int y, out Size size)
    {
        using var original = Cv2.ImRead(Logo(series), ImreadModes.Unchanged);
        using var small = new Mat();
        Cv2.Resize(original, small, new Size(), scale, scale, InterpolationFlags.Area);
        size = small.Size();
        using var frame = new Mat(1080, 1920, MatType.CV_8UC4, new Scalar(80, 65, 50, 255));
        using var area = new Mat(frame, new Rect(x, y, size.Width, size.Height));
        using var mask = new Mat();
        Cv2.ExtractChannel(small, mask, 3);
        small.CopyTo(area, mask);
        return ImageCodec.DecodePng(frame.ToBytes(".png"));
    }
}
