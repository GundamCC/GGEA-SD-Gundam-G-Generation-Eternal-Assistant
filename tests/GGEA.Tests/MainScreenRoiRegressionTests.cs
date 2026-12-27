using System.IO;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>回放 AP 不足退出后真实关卡页的左下角裁剪，防止搜索右界再次裁掉导航按钮。</summary>
public class MainScreenRoiRegressionTests
{
    /// <summary>1080P 原图在旧区域漏识别。720P 重采样后边缘略有变化，两种画面在当前区域都应定位未选中按钮。</summary>
    [Theory]
    [InlineData(1920, MainScreenButtonState.NotFound)]
    [InlineData(1280, MainScreenButtonState.Inactive)]
    public async Task StageHomeButton_ExpandedRoiKeepsOriginalTarget(int width, MainScreenButtonState legacyState)
    {
        // 用生产入口解析语言和通用模板，避免把逻辑路径拼成不存在的绝对文件名。
        var options = MainScreenDetector.DefaultOptions;
        var strip = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures/Navigation/ap-insufficient-home-strip.png")));
        var screen = TestImageFactory.CreateBgra(1920, 1080, 0);
        for (var y = 0; y < strip.Height; y++)
            Buffer.BlockCopy(strip.Bgra, y * strip.Width * 4, screen, (975 + y) * 1920 * 4, strip.Width * 4);
        var adb = new FakeAdbService(ResolutionReplay.Png(ImageCodec.EncodePng(screen, 1920, 1080), width, width * 9 / 16));
        var legacy = new MainScreenDetector(adb, new TemplateMatcher(), new TestLog(),
            options with { ButtonRoi = new Roi(0, 975, 282, 105) });
        Assert.Equal(legacyState, (await legacy.DetectButtonAsync("serial")).State);
        var detector = new MainScreenDetector(adb, new TemplateMatcher(), new TestLog(), options);
        var result = await detector.DetectButtonAsync("serial");
        Assert.Equal(MainScreenButtonState.Inactive, result.State);
        Assert.True(result.Match!.Confidence >= 0.85);
        Assert.InRange(result.Match.CenterX, 150, 160);
        Assert.InRange(result.Match.CenterY, 1020, 1035);
        Assert.False(await detector.IsMainScreenAsync("serial"));
    }
}
