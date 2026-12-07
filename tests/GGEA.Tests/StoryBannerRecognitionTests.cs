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

    [Fact]
    public void LatestMissingLinkPhaseHasItsOwnStagesAndSelectedCard()
    {
        var phases = LimitedEventDefinition.Load();
        var latest = phases[0];
        Assert.Equal((3, 2, 2, 1), (latest.Id, latest.NormalCount, latest.HardCount, latest.SpecialHardCount));
        Assert.Equal(3, latest.CreateWork().HardCount);
        Assert.Equal(new[] { 3 }, latest.SpecialHardStages);
        Assert.Equal(new[] { 1, 2 }, latest.SkippableHardStages());
        Assert.Equal(new[] { 1, 3 }, (latest with { SpecialHardStages = [2] }).SkippableHardStages());
        Assert.Equal(new[] { 1, 2 }, (latest with { SpecialHardStages = null }).SkippableHardStages());
        var first = Assert.Single(phases, item => item.Id == 2);
        Assert.Equal((11, 2), (first.NormalCount, first.HardCount));

        string Banner(LimitedEventDefinition phase) =>
            ConfigService.ResolvePath($"resources/templates/logo/{phase.Screenshot}.png");
        using var frame = Cv2.ImRead(ConfigService.ResolvePath("Fixtures/Navigation/limited-event-list.png"), ImreadModes.Color);
        void PutCard(LimitedEventDefinition phase, int y)
        {
            using var art = Cv2.ImRead(Banner(phase), ImreadModes.Color);
            using var card = new Mat();
            Cv2.Resize(art, card, new Size(), .48, .48, InterpolationFlags.Area);
            using var row = new Mat(frame, new Rect(77, y, card.Width, card.Height));
            card.CopyTo(row);
        }
        // 复用列表原帧的已选箭头，第二行虽已显示，尚未选中。
        PutCard(latest, 183);
        PutCard(first, 336);
        var screen = ImageCodec.DecodePng(frame.ToBytes(".png"));
        var second = new FierceEnemyAssaultRecognizer(Banner(latest));
        var previous = new FierceEnemyAssaultRecognizer(Banner(first));
        Assert.True(second.IsPhaseBannerSelected(screen, default));
        Assert.NotNull(previous.MatchPhaseBanner(screen, default));
        Assert.False(previous.IsPhaseBannerSelected(screen, default));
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
