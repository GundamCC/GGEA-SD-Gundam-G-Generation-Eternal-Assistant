using GGEA.App.Automation;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>点击主画面后，旧帧和未知页都不能重发操作。只有新识别的可退出页面才能解除本次等待。</summary>
public sealed class HomeTransitionRecoveryTests
{
    [Theory]
    [InlineData(1280, false)]
    [InlineData(1920, false)]
    [InlineData(1280, true)]
    [InlineData(1920, true)]
    public async Task HomeInterrupted_UsesFreshExitAndRelocatesHomeOnce(int width, bool item)
    {
        byte[] Frame(params (string Path, int X, int Y)[] assets)
        {
            var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
            foreach (var (path, x, y) in assets) DismantleEntryTests.Paste(pixels, path, x, y);
            return TestImageFactory.ThroughResolution(ImageCodec.EncodePng(pixels, 1920, 1080), width);
        }

        var options = MainScreenDetector.DefaultOptions;
        var stage = Frame((options.InactiveTemplatePath, 27, 984));
        var unknown = Frame((options.BackTemplatePath, 6, 12));
        var interrupt = item
            ? Frame(("resources/templates/dialog/item_detail_title.png", 874, 215),
                ("resources/templates/common/close.png", 779, 789))
            : Frame(("resources/templates/stage/title_stage.png", 219, 12), (options.BackTemplatePath, 30, 12));
        var parent = Frame((options.InactiveTemplatePath, 12, 978));
        var home = Frame((options.ActivatedTemplatePath, 20, 978));
        var adb = new FakeAdbService(stage);
        // 未知页只露出返回箭头。已确认页在退出后仍残留一帧，新落点的主页按钮只出现一次。
        adb.EnqueueScreenshots(stage, unknown, interrupt, interrupt, parent, unknown, home, home);
        var tapFrames = new List<int>();
        adb.TapFailure = (_, _) => { tapFrames.Add(adb.ScreenshotCount); return null; };
        var log = new TestLog();
        var navigator = new MainScreenNavigator(new MainScreenDetector(adb, new TemplateMatcher(), log), adb, log);
        Assert.True(await navigator.RecoverAsync("s", 15000, 0, 165, 1032, pollIntervalMs: 1));
        Assert.Equal(new[] { 1, 4, 6, 8 }, tapFrames);
        Assert.InRange(adb.Taps[0].X, 154, 156);
        Assert.InRange(adb.Taps[1].X, item ? 959 : 111, item ? 961 : 113);
        Assert.InRange(adb.Taps[2].X, 139, 141);
        Assert.Equal((165, 1032), adb.Taps[3]);
        Assert.Equal(9, adb.ScreenshotCount);
    }
}
