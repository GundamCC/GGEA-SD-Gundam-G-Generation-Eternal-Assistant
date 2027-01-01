using GGEA.App.Tasks;

namespace GGEA.Tests;

public sealed partial class AutoProgressFlowTests
{
    /// <summary>G 复国 NORMAL 12 两次继续、掉落展示后直接播放片尾，没有故事按钮。</summary>
    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task SettlementWithoutStory_VerifiesSelectionImmediatelyAfterSkip(int width)
    {
        using var scene = new Scene(replayFrameMs: 1000);
        byte[] Frame(string name, int x, int y) =>
            ResolutionReplay.Png(scene.Frame((name, x, y)), width, width * 9 / 16);
        var first = Frame("continue", 1500, 930);
        // 单帧依次经过两个成绩页、掉落提示和剧情。选关入口出现时标题已消失。
        var frames = new[] { first, Frame("continue", 1500, 929), Frame("tap", 818, 940),
            Frame("menu", 1700, 10), Frame("skip", 1700, 380), scene.Frame(),
            Frame("button_sortie_preparations", 1494, 834) };
        scene.Adb.ScreenshotProvider = () => frames[scene.Adb.ScreenshotCount - 1];
        var result = await scene.Run(timeout: 7000);
        Assert.Equal(5, scene.Adb.Taps.Count);
        Assert.Equal(SortieFlowResult.ProgressVerifyStage, result);
        Assert.DoesNotContain(scene.Log.Entries, item => item.Message.Contains("连续 2 分钟"));
    }

    [Theory]
    [InlineData("opening")]
    [InlineData("missing-entry")]
    [InlineData("preparation")]
    [InlineData("boss")]
    public async Task SettlementWithoutStory_DoesNotAuthorizeUnconfirmedReturn(string scenario)
    {
        using var scene = new Scene(replayFrameMs: 1000);
        var opening = scenario == "opening";
        var final = scenario == "missing-entry" ? scene.Frame() : scene.Frame(("title", 200, 20));
        scene.Steps(opening ? scene.Frame(("skip", 1700, 380)) : scene.Frame(("continue", 1500, 930)),
            scene.Frame(("tap", 818, 940)), final);
        Assert.Equal(SortieFlowResult.ProgressTimeout, await scene.Run(timeout: 4000,
            requireSeriesCompleteClose: scenario == "boss",
            confirmPreparation: (_, _) => Task.FromResult(scenario == "preparation")));
        Assert.Equal(2, scene.Adb.Taps.Count);
    }

    [Fact]
    public async Task SettlementWithoutStory_LastNormalStillChecksDelayedOffer()
    {
        using var scene = new Scene(replayFrameMs: 3000);
        var stage = scene.Frame(("title", 200, 20));
        var frames = new[] { scene.Frame(("continue", 1500, 930)), scene.Frame(("tap", 818, 940)),
            stage, scene.DirectSeriesPopupFrame(), stage };
        scene.Adb.ScreenshotProvider = () => frames[scene.Adb.ScreenshotCount - 1];
        Assert.Equal(SortieFlowResult.ProgressStageCompleted,
            await scene.Run(timeout: 15000, waitForDelayedSeriesReward: true, detectHome: false));
        Assert.Equal(3, scene.Adb.Taps.Count);
        Assert.Equal(5, scene.Adb.ScreenshotCount);
    }
}
