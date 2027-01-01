using System.IO;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>通过主线目标的正式配置入口，回放 EXPERT 1 的最后一次出击确认。</summary>
public sealed class MainExpertAttemptTests
{
    private static readonly HardStageEntry Work = new HardStageEntry
        { Id = 21, NormalCount = 16, HardCount = 4, InferFinalBoss = false, HasExpert = true }.ForProgress(true);
    private static readonly StageNodeRecognition Expert = new(790, 728, WorkStageKind.Expert, 1,
        WorkStageNodeState.Incomplete, new(WorkStageKind.Expert, 1, 21), "EXPERT");

    [Fact]
    public void OnlySelectedAndVerifiedMainExpertEnablesConfirmation()
    {
        var defaults = AutoProgressFlowTemplates.FromDefaults();
        var target = new AutoProgressTarget(Work, null);
        var active = target.ForMainStage(defaults, Expert);
        Assert.True(active.MainExpertAttempt);
        Assert.Equal(EventStagesService.PathFor("sortie_attempt_cost"), active.EventAttemptHint);
        Assert.Same(defaults, (target with { IsChallenge = true }).ForMainStage(defaults, Expert));
        Assert.Same(defaults, new AutoProgressTarget(Work.ForProgress(false), null).ForMainStage(defaults, Expert));
        Assert.Same(defaults, new AutoProgressTarget(null, null, Work).ForMainStage(defaults, Expert));
        Assert.Same(defaults, target.ForMainStage(defaults, Expert with { State = WorkStageNodeState.Locked }));
        Assert.Same(defaults, target.ForMainStage(defaults, Expert with { State = WorkStageNodeState.Cleared }));
        Assert.Same(defaults, target.ForMainStage(defaults, Expert with { Position = null }));
        Assert.Same(defaults, target.ForMainStage(defaults, Expert with
            { Kind = WorkStageKind.Hard, Number = 4, Position = new(WorkStageKind.Hard, 4, 20) }));
        Assert.False(defaults.MainExpertAttempt);
        Assert.Null(defaults.EventAttemptHint);
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task OneVisibleConfirmationAndLingeringFramesSubmitOnlyOnce(int width)
    {
        var source = Environment.GetEnvironmentVariable("GGEA_TEST_EXPERT_ATTEMPT_PNG");
        var png = File.ReadAllBytes(string.IsNullOrWhiteSpace(source)
            ? Path.Combine(AppContext.BaseDirectory, "Fixtures/Sortie/event-sortie-attempt-confirm.png") : source);
        var frame = ResolutionReplay.Screen(png, width, width * 9 / 16);
        var templates = new AutoProgressTarget(Work, null).ForMainStage(AutoProgressFlowTemplates.FromDefaults(), Expert);
        using var scene = new AutoProgressFlowTests.Scene(eventAttempts: true);
        var dialog = new SortieFlowService.EventAttemptDialog(templates.EventAttemptHint);
        var blank = ImageCodec.DecodePng(scene.Frame());
        Assert.False(await scene.Flow.HandleEventAttemptAsync("test", blank, dialog, default));
        Assert.True(await scene.Flow.HandleEventAttemptAsync("test", frame, dialog, default));
        var tap = Assert.Single(scene.Adb.Taps);
        Assert.InRange(tap.X, 1135, 1162);
        Assert.InRange(tap.Y, 836, 860);
        Assert.True(await scene.Flow.HandleEventAttemptAsync("test", frame, dialog, default));
        Assert.False(await scene.Flow.HandleEventAttemptAsync("test", blank, dialog, default));
        Assert.False(await scene.Flow.HandleEventAttemptAsync("test", frame, dialog, default));
        Assert.Single(scene.Adb.Taps);
    }
}
