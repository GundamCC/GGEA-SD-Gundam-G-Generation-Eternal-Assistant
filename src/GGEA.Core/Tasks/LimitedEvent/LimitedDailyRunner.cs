using GGEA.App.Config;
using GGEA.App.Localization;
using Destination = GGEA.App.Tasks.EventStagesService.Destination;

namespace GGEA.App.Tasks;

internal static class LimitedDailyRunner
{
    internal static async Task<bool> RunAsync(LimitedEventDailySettings choice, CancellationToken ct,
        Func<Destination, bool, Task> navigate, Func<Func<CancellationToken, Task>?, Task> runStages,
        Func<bool, Task> runBoss, Func<bool> claimStarted, Func<Task> claim, Func<Task> medals,
        Func<string, Task<bool>> recover)
    {
        bool succeeded = true, needsEntry = true, bossStarted = false;
        var bossName = L.Text("BOSS 战斗");
        var claimName = L.Text("领取限时活动使命奖励");
        var stageName = L.Text("限时活动每日使命");

        async Task<bool> Run(Destination destination, Func<Task> action, Func<string> name)
        {
            ct.ThrowIfCancellationRequested();
            // 共用入口失败交给外层队列处理，避免每个子项重复尝试同一个失效入口。
            if (needsEntry)
            {
                await navigate(destination, succeeded);
                needsEntry = false;
            }
            try
            {
                ct.ThrowIfCancellationRequested();
                await action();
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
                ct.ThrowIfCancellationRequested();
                succeeded = false;
                needsEntry = true;
                return await recover($"{name()} · {ex.Message}");
            }
        }

        // 正常路径沿用关卡内穿插 BOSS、领取使命的顺序。先记录已进入的子项，即使回执丢失也不重放。
        async Task AfterHard(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            bossStarted = true;
            stageName = bossName;
            await runBoss(true);
            stageName = L.Text("限时活动每日使命");
        }

        if (choice.Stages)
        {
            if (!await Run(Destination.Stages, () => runStages(choice.Boss ? AfterHard : null),
                    () => claimStarted() ? claimName : stageName)) return false;
            if (!succeeded && choice.Boss && !bossStarted &&
                !await Run(Destination.Boss, () => runBoss(choice.ClaimRewards || choice.Medals), () => bossName)) return false;
        }
        if (choice.ClaimRewards && (!choice.Stages || !succeeded && !claimStarted()) &&
            !await Run(Destination.Story, claim, () => claimName)) return false;
        if (!choice.Stages && choice.Boss &&
            !await Run(Destination.Boss, () => runBoss(choice.Medals), () => bossName)) return false;
        if (choice.Medals && !await Run(Destination.Supply, medals, () => L.Text("奖章机体补给"))) return false;
        return succeeded;
    }
}
