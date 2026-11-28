using System.IO;
using GGEA.App.Config;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

public sealed class ZeroGundamRoadmapTests
{
    [Theory]
    [InlineData("gn-drive", false)]
    [InlineData("gn-condenser", false)]
    [InlineData("base", true)]
    public void SelectsOnlyBaseOnMuMu(string sample, bool expected)
    {
        var file = ConfigService.ResolvePath("resources/templates/develop/dev_unit/ogk_g3700u01300.png");
        var template = RoadmapUnitTemplate.ForAsset(File.ReadAllBytes(file), file);
        using var image = Cv2.ImRead(Path.Combine(AppContext.BaseDirectory, $"Fixtures/Roadmap/zero-{sample}.png"));
        var hit = new RoadmapUnitRecognizer().Match(image.ToBytes(".png"), template, .86,
            new(0, 0, image.Width, image.Height), fixedScales: true);
        Assert.Equal(expected, hit is not null);
        if (hit is not null) Assert.InRange(hit.CenterX, 130, 210);
    }

    [Fact]
    public void BothVariantsInViewAllowTheBaseToBeSelected()
    {
        using var canvas = new Mat(297, 1008, MatType.CV_8UC3);
        var samples = new[] { "gn-drive", "base", "gn-condenser" };
        for (int i = 0; i < samples.Length; i++)
        {
            using var crop = Cv2.ImRead(Path.Combine(AppContext.BaseDirectory, $"Fixtures/Roadmap/zero-{samples[i]}.png"));
            using var region = canvas[new Rect(i * 336, 0, 336, 297)];
            crop.CopyTo(region);
        }
        var file = ConfigService.ResolvePath("resources/templates/develop/dev_unit/ogk_g3700u01300.png");
        var hit = new RoadmapUnitRecognizer().Match(canvas.ToBytes(".png"), RoadmapUnitTemplate.ForAsset(File.ReadAllBytes(file), file),
            .86, new(0, 0, canvas.Width, canvas.Height), fixedScales: true);
        Assert.NotNull(hit);
        Assert.InRange(hit.CenterX, 470, 545);
    }
}
