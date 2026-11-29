using System.IO;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed class DevelopmentDetailButtonsTests
{
    [Fact]
    public void DirectConfirmationMatchesExistingExecuteTemplate()
    {
        var frame = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Develop/mumu_direct_confirm.png")));
        var button = new TemplateImages("resources/templates/develop/button/button_execute.png");
        var hit = button.Match(new TemplateMatcher(), frame, .85, new Roi(0, 0, frame.Width, frame.Height));
        Assert.NotNull(hit);
        Assert.InRange(hit.CenterX + 950, 980, 1320);
    }

    [Theory]
    [InlineData("enabled")]
    [InlineData("disabled")]
    [InlineData("bulk")]
    [InlineData("blank")]
    public void RecognizesEachButtonWithoutTitle(string sample)
    {
        const string root = "resources/templates/develop/button/";
        var reader = new DevelopmentDetailButtons(root + "button_execute_develop.png", root + "button_bulk_development.png");
        var frame = new ScreenImage { Width = 1920, Height = 1080, Bgra = TestImageFactory.CreateBgra(1920, 1080, 20) };
        if (sample != "blank")
        {
            var file = sample == "enabled"
                ? Path.Combine(AppContext.BaseDirectory, "Fixtures/Develop/mumu_1080p_unit_detail_execute_enabled.png")
                : ConfigService.ResolvePath(root + (sample == "bulk" ? "button_bulk_development.png" : "button_execute_develop_disabled.png"));
            var crop = ImageCodec.DecodePng(File.ReadAllBytes(file));
            var x = sample == "bulk" ? 1550 : 968;
            for (var y = 0; y < crop.Height; y++)
                Array.Copy(crop.Bgra, y * crop.Width * 4, frame.Bgra, ((935 + y) * frame.Width + x) * 4, crop.Width * 4);
        }
        var state = reader.Read(frame, default);
        Assert.Equal(sample != "blank", state is not null);
        Assert.Equal(sample == "bulk", state?.Bulk is not null);
        Assert.Equal(sample == "enabled", state?.Direct is not null);
        if (sample == "enabled") Assert.Equal(DevelopButtonState.Ready, state!.Execute);
        if (sample == "disabled") Assert.Equal(DevelopButtonState.Disabled, state!.Execute);
    }
}
