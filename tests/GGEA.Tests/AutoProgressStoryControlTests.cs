using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed partial class AutoProgressFlowTests
{
    // 两个旧透明模板的有效像素都是亮字，右上闪白时即使没有文字也会超过 90%。
    // 用日志中的误点位置复现，混入仅一帧可见的真实剧情按钮，检验识别及实际输入。
    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task StoryControls_FlashAndBattleButtonsNeverReceiveStoryTaps(int width)
    {
        using var scene = new Scene(replayFrameMs: 500);
        byte[] AtResolution(byte[] png) => TestImageFactory.ThroughResolution(png, width);
        byte[] Flash(byte[] png)
        {
            var frame = ImageCodec.DecodePng(png);
            for (var y = 0; y < 100; y++)
                Array.Fill(frame.Bgra, (byte)255, (1920 * y + 1390) * 4, 525 * 4);
            return AtResolution(ImageCodec.EncodePng(frame.Bgra, 1920, 1080));
        }

        var flash = Flash(scene.Frame());
        var white = ImageCodec.DecodePng(flash);
        var templates = AutoProgressFlowTemplates.FromDefaults();
        using var vision = new ProgressTemplateMatcher();
        var skipArea = new Roi(960, 0, 960, 540);
        var menuArea = new Roi(1595, 0, 325, 100);
        Assert.NotNull(vision.Match(white, templates.Skip, skipArea, .90, default));
        Assert.NotNull(vision.Match(white, templates.Menu, menuArea, .90, default));
        Assert.Null(vision.MatchStoryLabel(white, templates.Skip, skipArea, .90, default));
        Assert.Null(vision.MatchStoryLabel(white, templates.Menu, menuArea, .90, default));

        byte[][] frames =
        [
            flash,
            AtResolution(scene.Frame(("auto_all", 1425, 10), ("speed_on", 1630, 14))),
            // 即使误识别分数很高，SKIP 也绝不允许点到 AUTO 和倍速的实际范围。
            AtResolution(scene.Frame(("skip", 1417, 10))),
            AtResolution(scene.Frame(("skip", 1603, 13))),
            AtResolution(scene.Frame(("menu", 1603, 12))),
            Flash(scene.Frame(("skip", 1603, 356))),
            scene.Frame(("story", 1500, 930)),
            scene.Frame(("title", 200, 20))
        ];
        var tappedFrames = new List<int>();
        scene.Adb.ScreenshotProvider = () => frames[Math.Min(scene.Adb.ScreenshotCount, frames.Length) - 1];
        scene.Adb.TapFailure = (_, _) => { tappedFrames.Add(scene.Adb.ScreenshotCount); return null; };
        Assert.Equal(SortieFlowResult.ProgressStageCompleted, await scene.Run(detectHome: false));
        Assert.Equal(new[] { 5, 6, 7 }, tappedFrames);
        Assert.InRange(scene.Adb.Taps[0].X, 1701, 1703);
        Assert.InRange(scene.Adb.Taps[0].Y, 47, 49);
        Assert.InRange(scene.Adb.Taps[1].X, 1701, 1703);
        Assert.InRange(scene.Adb.Taps[1].Y, 390, 392);
        Assert.Equal(scene.Center("story", 1500, 930), scene.Adb.Taps[2]);
    }
}
