using GGEA.App.Tasks;

namespace GGEA.Tests;

/// <summary>奖励页勾选与执行顺序测试。</summary>
public class RewardTaskItemTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task NextRewardRequiresHomeAndKeepsEarlierFailure(bool firstOk, bool home)
    {
        var mail = new RewardTaskItem { Kind = RewardTaskKind.MailReward, Name = "邮件" };
        var mission = new RewardTaskItem { Kind = RewardTaskKind.MissionReward, Name = "使命" };
        var calls = new List<string>();
        var failed = new List<string>();
        var ok = await RewardTaskPlanner.ExecuteAsync([mail, mission],
            item => { calls.Add(item.Name); return Task.FromResult(item != mail || firstOk); },
            () => { calls.Add("主页"); return Task.FromResult(home); }, failed, default);

        Assert.Equal(firstOk && home, ok);
        Assert.Equal(home ? new[] { "邮件", "主页", "使命" } : new[] { "邮件", "主页" }, calls);
        Assert.Equal(!firstOk, failed.Contains(mail.Name));
        Assert.Equal(!home, failed.Any(name => name.StartsWith(mission.Name)));
    }

    /// <summary>执行计划过滤未勾选奖励，同时保持列表先后顺序。</summary>
    [Fact]
    public void BuildExecutionPlan_FiltersUncheckedAndPreservesOrder()
    {
        var mail = new RewardTaskItem
        {
            Kind = RewardTaskKind.MailReward,
            Name = "领取邮件奖励",
            IsChecked = true,
        };
        var mission = new RewardTaskItem
        {
            Kind = RewardTaskKind.MissionReward,
            Name = "领取每日使命奖励",
            IsChecked = false,
        };

        var plan = RewardTaskPlanner.BuildExecutionPlan(new[] { mail, mission });

        Assert.Equal(new[] { RewardTaskKind.MailReward }, plan.Select(item => item.Kind));
    }

    /// <summary>全部未勾选时执行计划为空，调用方应提示用户。</summary>
    [Fact]
    public void BuildExecutionPlan_EmptyWhenNothingChecked()
    {
        var plan = RewardTaskPlanner.BuildExecutionPlan(new[]
        {
            new RewardTaskItem { Kind = RewardTaskKind.MissionReward, Name = "使命奖励", IsChecked = false },
        });

        Assert.Empty(plan);
    }

    /// <summary>只有使命奖励显示问号帮助标记。</summary>
    [Fact]
    public void HasHelp_OnlyTrueForMissionReward()
    {
        Assert.True(new RewardTaskItem { Kind = RewardTaskKind.MissionReward }.HasHelp);
        Assert.False(new RewardTaskItem { Kind = RewardTaskKind.MailReward }.HasHelp);
    }
}
