using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;

namespace GGEA.Tests;

public class LimitedDailyRunnerTests
{
    [Theory]
    [InlineData("ok", true, "Stages stages boss claim medals")]
    [InlineData("stages", false, "Stages stages recover Boss boss claim medals")]
    [InlineData("boss", false, "Stages stages boss recover Story claim medals")]
    [InlineData("normal", false, "Stages stages boss recover Story claim medals")]
    [InlineData("claim", false, "Stages stages boss claim recover Supply medals")]
    [InlineData("medals", false, "Stages stages boss claim medals recover")]
    [InlineData("blocked", false, "Stages stages recover")]
    public async Task OnlyUntouchedActionsResumeAfterConfirmedHome(string failure, bool expected, string trace)
    {
        var actions = new List<string>();
        bool claimStarted = false;
        Task Record(string step)
        {
            actions.Add(step);
            if (step == failure || failure == "blocked" && step == "stages") throw new TimeoutException(step);
            return Task.CompletedTask;
        }
        Task Claim()
        {
            claimStarted = true;
            return Record("claim");
        }
        var result = await LimitedDailyRunner.RunAsync(new(true, true, true, FierceEnemyDifficulty.HARD), default,
            (destination, initial) =>
            {
                Assert.Equal(actions.Count == 0, initial);
                return Record(destination.ToString());
            },
            async afterHard =>
            {
                await Record("stages");
                await afterHard!(default);
                if (failure == "normal") throw new TimeoutException("normal");
                await Claim();
            },
            _ => Record("boss"), () => claimStarted, Claim, () => Record("medals"),
            _ => { actions.Add("recover"); return Task.FromResult(failure != "blocked"); });
        Assert.Equal(expected, result);
        Assert.Equal(trace, string.Join(" ", actions));
    }

    [Fact]
    public async Task RewardOnlyFailureCanResumeBossWithoutTouchingStages()
    {
        var actions = new List<string>();
        var result = await LimitedDailyRunner.RunAsync(new(false, true, true, FierceEnemyDifficulty.HARD, MissionRewards: true), default,
            (destination, _) => { actions.Add(destination.ToString()); return Task.CompletedTask; },
            _ => throw new Exception("stages not selected"),
            back => { Assert.True(back); actions.Add("boss"); return Task.CompletedTask; },
            () => false, () => throw new InvalidOperationException("claim"),
            () => { actions.Add("medals"); return Task.CompletedTask; },
            _ => { actions.Add("recover"); return Task.FromResult(true); });
        Assert.False(result);
        Assert.Equal("Story recover Boss boss medals", string.Join(" ", actions));
    }

    [Fact]
    public async Task CancellationAndConnectionErrorsNeverNavigateForRecovery()
    {
        foreach (Exception error in new Exception[] { new ConnectionErrorException(), new OperationCanceledException() })
        {
            var raised = await Record.ExceptionAsync(() => LimitedDailyRunner.RunAsync(
                new(true, true, true, FierceEnemyDifficulty.HARD), default, (_, _) => Task.CompletedTask,
                _ => throw error, _ => throw new Exception(), () => false, () => throw new Exception(),
                () => throw new Exception(), _ => throw new Exception()));
            Assert.Same(error, raised);
        }
    }
}
