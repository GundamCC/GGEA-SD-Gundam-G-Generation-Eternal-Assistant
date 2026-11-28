using System.IO;
using GGEA.App.Config;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

public sealed class UnitRewardContinueTests
{
    private static ScreenImage Frame() => new() {
        Bgra = TestImageFactory.CreateBgra(1920, 1080, 25), Width = 1920, Height = 1080 };

    private static OnnxTapToNextRecognizer Reader(TestLog log) => new(TapToNextOcrSamples.SharedOcr, log);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MuMuZeroUsesTextFirstAndIconOnlyWhenTextIsMissing(bool hideText)
    {
        var frame = Frame();
        var strip = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "Develop", "mumu-zero-reward-strip.png")));
        Buffer.BlockCopy(strip.Bgra, 0, frame.Bgra, 900 * 1920 * 4, strip.Bgra.Length);
        if (hideText) Array.Clear(frame.Bgra, 995 * 1920 * 4, 70 * 1920 * 4);
        var log = new TestLog();
        var hit = Reader(log).Recognize(frame);
        Assert.NotNull(hit);
        Assert.Equal(1027, hit.CenterY);
        Assert.Contains(log.Entries, e => e.Message.Contains(hideText ? "属性图标" : "单词 TAP"));
    }

    [Theory]
    [InlineData("TAP", 36, 73, 841, 70)]
    [InlineData("TO", 121, 46, 925, 45)]
    [InlineData("NEXT", 183, 95, 985, 94)]
    public void AnyWholeWordCanAdvance(string word, int sourceX, int sourceWidth, int x, int width)
    {
        var frame = Frame();
        var path = ConfigService.ResolvePath("resources/templates/develop/tap_to_next_showcase.png");
        using var image = Cv2.ImRead(path, ImreadModes.Color);
        using var glyphs = image[new Rect(sourceX, 6, sourceWidth, 39)];
        using var sized = glyphs.Resize(new Size(width, 37));
        using var dest = Mat.FromPixelData(1080,1920,MatType.CV_8UC4,frame.Bgra);
        using var area = dest[new Rect(x, 1009, width, 37)];
        Cv2.CvtColor(sized, area, ColorConversionCodes.BGR2BGRA);
        var log = new TestLog();
        Assert.NotNull(Reader(log).Recognize(frame));
        Assert.Contains(log.Entries, e => e.Message.Contains($"单词 {word}"));
    }

    [Theory]
    [InlineData("Attack", 2, 923, true)]
    [InlineData("Defense", 1870, 923, true)]
    [InlineData("Support", 450, 923, true)]
    [InlineData("Support", 450, 835, false)]
    public void OnlyIconsOnTheNameRowAdvance(string role, int x, int y, bool expected)
    {
        var frame = Frame();
        var path = ConfigService.ResolvePath($"resources/templates/common/unit_reward/UI_Common_TypeIcon_{role}_S.png");
        using var icon = Cv2.ImRead(path, ImreadModes.Unchanged);
        using var sized = icon.Resize(new Size(48, 48));
        using var dest = Mat.FromPixelData(1080, 1920, MatType.CV_8UC4, frame.Bgra);
        using var area = dest[new Rect(x, y, 48, 48)];
        using var alpha = new Mat();
        Cv2.ExtractChannel(sized, alpha, 3);
        sized.CopyTo(area, alpha);
        var hit = Reader(new TestLog()).Recognize(frame);
        Assert.Equal(expected, hit is not null);
        if (expected) Assert.Equal((960, 1027), (hit!.CenterX, hit.CenterY));
    }
}
