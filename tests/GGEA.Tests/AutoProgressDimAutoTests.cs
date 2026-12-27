using System.IO;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed partial class AutoProgressFlowTests
{
    /// <summary>用 MuMu 暗相位实拍再模拟亮度波动，字形保持不变，不将合成亮度当作用户截图。</summary>
    private static byte[] DimAutoFrame(int width, int decrease)
    {
        var phase = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "Sortie", "mumu-buttons-phase-6.png")));
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 0);
        for (var y = 0; y < phase.Height; y++)
        for (var x = 0; x < 200; x++)
        for (var c = 0; c < 3; c++)
            pixels[((y * 1920) + 1400 + x) * 4 + c] =
                (byte)Math.Max(0, phase.Bgra[(y * phase.Width + x) * 4 + c] - decrease);
        return ResolutionReplay.Png(ImageCodec.EncodePng(pixels, 1920, 1080), width, width * 9 / 16);
    }

    /// <summary>亮度略降后灰度更像红色素材；超出蓝色 RGB 门槛时即使笔画完全吻合也不能确认。</summary>
    [Theory]
    [InlineData(1920, 8, AutoButtonState.All)]
    [InlineData(1280, 8, AutoButtonState.All)]
    [InlineData(1920, 24, AutoButtonState.Unknown)]
    [InlineData(1280, 24, AutoButtonState.Unknown)]
    public void DimAutoRequiresOwnGlyphAndOriginalColor(int width, int decrease, AutoButtonState expected)
    {
        var screen = ImageCodec.DecodePng(DimAutoFrame(width, decrease));
        var templates = AutoProgressFlowTemplates.FromDefaults();
        var recognizer = new AutoButtonRecognizer(new TemplateMatcher(), templates.AutoAll, templates.AutoEnemy, templates.AutoClose);
        var result = recognizer.Recognize(screen, new(1448, 15, 120, 70));
        Assert.Equal(expected, result?.State);
    }

    /// <summary>有动画遮挡时不重复告警。只出现一次的青色可结束复查，随后再遇未知帧仍须保留告警。</summary>
    [Fact]
    public async Task DimAutoSingleVisibleFrameResolvesWarningWithoutToggling()
    {
        using var scene = new Scene();
        var unknown = DimAutoFrame(1280, 24);
        var blue = DimAutoFrame(1280, 8);
        var story = scene.Frame(("story", 1500, 930));
        var stage = scene.Frame(("title", 200, 20));
        byte[][] frames = [unknown, scene.Frame(), unknown, blue, unknown, story];
        var i = 0;
        scene.Adb.ScreenshotProvider = () => scene.Adb.Taps.Count > 0 ? stage : frames[Math.Min(i++, frames.Length - 1)];
        Assert.Equal(SortieFlowResult.ProgressStageCompleted, await scene.Run(detectHome: false));
        Assert.Equal(new[] { scene.Center("story", 1500, 930) }, scene.Adb.Taps);
        Assert.Equal(2, scene.Log.Entries.Count(e => e.Level == "WARN" && e.Message.Contains("AUTO 字形但状态证据不足")));
    }
}
