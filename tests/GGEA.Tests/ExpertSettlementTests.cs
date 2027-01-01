using GGEA.App.Tasks;
using Scene = GGEA.Tests.AutoProgressFlowTests.Scene;

namespace GGEA.Tests;

/// <summary>限次主线末关只退出结算，实际到达选关页后才允许交回队列。</summary>
public sealed class ExpertSettlementTests
{
    private static Task<SortieFlowResult> Observe(Scene scene) =>
        scene.Flow.ExecuteAfterSortieAsync("test", true, false, false,
            pollIntervalMs: 1, forAutoProgress: true, mainExpertAttempt: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisabledOrAbsentAgain_ExitsOnceAndWaitsForRealStage(bool disabled)
    {
        using var scene = new Scene(realResultButtons: true);
        var result = disabled
            ? scene.Frame(("again_close", 1140, 932), ("select", 1580, 962))
            : scene.Frame(("reward", 930, 15), ("select", 1580, 962));
        // 单独出现的选择关卡不授权。仅下一帧有完整证据，点击后旧页残留，随后经历黑场。
        byte[][] frames = [scene.Frame(("select", 1580, 962)), result, result, scene.Frame(),
            scene.Frame(("button_sortie_preparations", 1494, 834))];
        scene.Adb.ScreenshotProvider = () => frames[scene.Adb.ScreenshotCount - 1];
        var observed = await Observe(scene);
        Assert.Equal(SortieFlowResult.AllRoundsCompleted, observed);
        Assert.Equal(2, scene.Adb.ScreenshotCount);
        Assert.Equal(scene.Center("select", 1580, 962), Assert.Single(scene.Adb.Taps));
        var returned = await scene.Flow.ConfirmHardProgressReturnAsync("test", observed,
            AutoProgressFlowTemplates.FromDefaults().SelectStageTitle, pollIntervalMs: 1, mainExpertAttempt: true);
        Assert.Equal(SortieFlowResult.ProgressStageCompleted, returned);
        Assert.Equal(frames.Length, scene.Adb.ScreenshotCount);
        Assert.Single(scene.Adb.Taps);
        Assert.DoesNotContain(scene.Log.Entries, entry => entry.Message.Contains("AP 不足"));
    }

    [Fact]
    public async Task ActualNoApDialogStillCancelsBeforeExit()
    {
        using var scene = new Scene(realResultButtons: true);
        scene.Steps(scene.Frame(("again_close", 1140, 932), ("select", 1580, 962),
            ("no_ap", 830, 300), ("cancel", 700, 830)));
        Assert.Equal(SortieFlowResult.NoApCancelled, await Observe(scene));
        Assert.Equal(scene.Center("cancel", 700, 830), Assert.Single(scene.Adb.Taps));
    }
}
