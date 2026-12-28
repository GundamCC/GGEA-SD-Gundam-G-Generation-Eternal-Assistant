using System.IO;
using GGEA.App.Automation;
using GGEA.App.Vision;

namespace GGEA.Tests;

public class HomeRecoveryTitleTests
{
    private static TemplateMatchResult ReadTitle(ScreenImage frame, string key)
    {
        var title = new TemplateImages($"resources/templates/{key}.png", includeLowResolution: true);
        return Assert.IsType<TemplateMatchResult>(title.Match(new TemplateMatcher(), frame, .90, new(175, 0, 650, 108)));
    }

    [Theory]
    [InlineData("upgrade/title_upgrade.png")]
    [InlineData("stage/title_stage.png")]
    public void JapaneseTitleWidthAndBrightDecorationDoNotCountAsExtraLetters(string file)
    {
        var title = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "resources/ja/templates", file)));
        var frame = new ScreenImage { Width = 825, Height = 108, Bgra = TestImageFactory.CreateBgra(825, 108, 20) };
        for (var y = 0; y < title.Height; y++)
            Buffer.BlockCopy(title.Bgra, y * title.Width * 4, frame.Bgra,
                ((14 + y) * frame.Width + 210) * 4, title.Width * 4);
        TestImageFactory.PasteBlock(frame.Bgra, frame.Width, 40, 3, 210 + title.Width, 52, 255);
        var match = new TemplateMatcher().Match(frame.Bgra, frame.Width, frame.Height,
            title.Bgra, title.Width, title.Height, .90, new(175, 0, 650, 108));
        Assert.NotNull(match);
        Assert.True(HomeRecoveryTitles.IsStandalone(frame, match));
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void UpgradeStageCannotAuthorizeEitherShortTitle(int width, int height)
    {
        var replay = HomeRecoveryReplay.Frame("before-click.png", width, height);
        var frame = ImageCodec.DecodePng(replay ?? ResolutionReplay.Png(
            TestImageFactory.StageFrame("resources/templates/stage/upgrade_stage.png"), width, height));
        Assert.False(HomeRecoveryTitles.IsStandalone(frame, ReadTitle(frame, "upgrade/title_upgrade")));

        // 原故障两处短标题均能命中。无诊断包时用真实菜单文字保留后缀位置，模拟前半段被遮挡。
        var suffix = replay is null
            ? ResolutionReplay.Screen(TestImageFactory.CreateStageMenuPng(483), width, height) : frame;
        Assert.False(HomeRecoveryTitles.IsStandalone(suffix, ReadTitle(suffix, "stage/title_stage")));

        var list = ResolutionReplay.Screen(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures/Upgrade/filtered_ld1080_lv1.png")), width, height);
        Assert.True(HomeRecoveryTitles.IsStandalone(list, ReadTitle(list, "upgrade/title_upgrade")));
        var menu = ResolutionReplay.Screen(TestImageFactory.CreateStageMenuPng(219), width, height);
        Assert.True(HomeRecoveryTitles.IsStandalone(menu, ReadTitle(menu, "stage/title_stage")));
    }
}
