using GGEA.App.Automation;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>用真实道具详情和主界面素材回放恢复动作，检查点击时机和动作后的新帧。</summary>
public class ItemDetailRecoveryTests
{
    /// <summary>完整弹窗后的旧帧不能补点。标题先入场时，下一帧单独出现的关闭按钮也应立即可用。</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Recovery_ClosesOnceOnFirstAvailableFrame_ThenConfirmsHome(bool strict, bool animated)
    {
        var first = Frame(title: true, close: !animated);
        var second = animated ? Frame(close: true) : first;
        var home = Frame(home: true);
        var adb = new FakeAdbService(first);
        adb.EnqueueScreenshots(second, Frame(), home, Frame(), home);
        var tapFrames = new List<int>();
        adb.TapFailure = (_, _) => { tapFrames.Add(adb.ScreenshotCount); return null; };
        var navigator = Navigator(adb);

        var recovered = strict
            ? await navigator.RecoverAfterFailureAsync("serial", 15000, 0, 165, 1032, default, 1)
            : await navigator.RecoverAsync("serial", 15000, 0, 165, 1032, pollIntervalMs: 1);

        Assert.True(recovered);
        Assert.Equal(new[] { (960, 850), (165, 1032) }, adb.Taps);
        Assert.Equal(new[] { animated ? 2 : 1, 4 }, tapFrames);
        Assert.Equal(6, adb.ScreenshotCount);
    }

    /// <summary>通用关闭不能独立授权，只有标题也不能盲点固定位置。</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FailureRecovery_IncompleteEvidence_LeavesDialogUntouched(bool title, bool close)
    {
        var adb = new FakeAdbService(Frame(title, close));
        var home = Frame(home: true);
        adb.EnqueueScreenshots(Frame(), home, home);

        Assert.True(await Navigator(adb).RecoverAfterFailureAsync("serial", 15000, 0, 165, 1032, default, 1));
        Assert.Equal((165, 1032), Assert.Single(adb.Taps));
        Assert.Equal(4, adb.ScreenshotCount);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("execute")]
    public void SameRowOtherButton_IsNotClose(string name)
    {
        var frame = ImageCodec.DecodePng(Frame(title: true));
        DismantleEntryTests.Paste(frame.Bgra, $"resources/templates/dialog/{name}.png", 779, 789);
        var detail = new ItemDetailDialogRecognizer().Observe(frame, default);
        Assert.NotNull(detail);
        Assert.Null(detail.Close);
    }

    [Fact]
    public async Task WaitForMainScreen_ItemDetailVisible_DoesNotTap()
    {
        var adb = new FakeAdbService(Frame(title: true, close: true));
        adb.EnqueueScreenshots(Frame(home: true));

        Assert.True(await Navigator(adb).WaitForMainScreenAsync("serial", 15000, 1));
        Assert.Empty(adb.Taps);
        Assert.Equal(2, adb.ScreenshotCount);
    }

    private static MainScreenNavigator Navigator(FakeAdbService adb)
    {
        var log = new TestLog();
        return new MainScreenNavigator(new MainScreenDetector(adb, new TemplateMatcher(), log), adb, log);
    }

    private static byte[] Frame(bool title = false, bool close = false, bool home = false)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        if (title) DismantleEntryTests.Paste(pixels, "resources/templates/dialog/item_detail_title.png", 874, 215);
        if (close) DismantleEntryTests.Paste(pixels, "resources/templates/common/close.png", 779, 789);
        if (home) DismantleEntryTests.Paste(pixels, MainScreenDetector.DefaultOptions.ActivatedTemplatePath, 20, 978);
        return ImageCodec.EncodePng(pixels, 1920, 1080);
    }
}
