using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed partial class AutoProgressFlowTests
{
    /// <summary>主线目录里没有 BOSS 的末关仍是 NORMAL，是否继续打 EXPERT 不改变这一点。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LastNormal_DelayedRewardOnlyAppliesToVerifiedUnclearedMainFinal(bool includeExpert)
    {
        var work = new HardStagesService(new TestLog()).Load(ConfigService.ResolvePath("resources/hard_stages.json"))
            .HardStages.Single(w => w.Id == 21).ForProgress(includeExpert);
        var target = new AutoProgressTarget(work, null);
        var node = new StageNodeRecognition(789, 668, WorkStageKind.Normal, 16, WorkStageNodeState.Incomplete,
            new WorkStagePosition(WorkStageKind.Normal, 16, 16), "");
        Assert.True(target.WaitForDelayedSeriesReward(node));
        Assert.False(target.WaitForDelayedSeriesReward(node with { State = WorkStageNodeState.Cleared }));
        Assert.False(target.WaitForDelayedSeriesReward(node with { Position = null }));
        Assert.False(target.WaitForDelayedSeriesReward(node with { Number = 15, Position = new(WorkStageKind.Normal, 15, 15) }));
        Assert.False(target.WaitForDelayedSeriesReward(node with { Kind = WorkStageKind.Hard, Number = 1,
            Position = new(WorkStageKind.Hard, 1, 17) }));
        Assert.False((target with { IsChallenge = true }).WaitForDelayedSeriesReward(node));
        Assert.False(new AutoProgressTarget(null, null, work).WaitForDelayedSeriesReward(node));
    }

    /// <summary>没有奖励包时也能交回新的选关画面。等待期内的旧画面不能作为到期后的通关依据。</summary>
    [Theory]
    [InlineData(true, SortieFlowResult.ProgressStageCompleted)]
    [InlineData(false, SortieFlowResult.ProgressTimeout)]
    public async Task LastNormal_DelayedRewardAbsent_RequiresFreshStage(bool returns, SortieFlowResult expected)
    {
        using var scene = new Scene(replayFrameMs: 3000);
        var story = scene.Frame(("story", 1500, 930));
        var stage = scene.Frame(("title", 200, 20));
        var transition = scene.Frame();
        var ready = scene.Frame(("button_sortie_preparations", 1494, 834));
        scene.Adb.ScreenshotProvider = () => scene.Adb.ScreenshotCount switch
        {
            1 => story,
            2 => stage,
            3 => transition,
            _ => returns ? ready : transition
        };
        Assert.Equal(expected, await scene.Run(timeout: 15000, waitForDelayedSeriesReward: true));
        Assert.Equal(returns ? 4 : 5, scene.Adb.ScreenshotCount);
        Assert.Equal(scene.Center("story", 1500, 930), Assert.Single(scene.Adb.Taps));
    }
}
