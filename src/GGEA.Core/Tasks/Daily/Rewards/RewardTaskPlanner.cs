using GGEA.App.Localization;

namespace GGEA.App.Tasks;

/// <summary>奖励执行计划生成器：过滤未勾选奖励并严格保持列表顺序。</summary>
public static class RewardTaskPlanner
{
    /// <summary>生成独立快照，避免执行期间用户修改勾选状态影响当前任务。</summary>
    public static IReadOnlyList<RewardTaskItem> BuildExecutionPlan(
        IEnumerable<RewardTaskItem> orderedItems)
    {
        ArgumentNullException.ThrowIfNull(orderedItems);
        return orderedItems.Where(item => item.IsChecked).ToList();
    }

    /// <summary>每日队列已确认首项的入口。切换子任务前重看主页，避免在残留弹窗上点击导航坐标。</summary>
    internal static async Task<bool> ExecuteAsync(IReadOnlyList<RewardTaskItem> plan,
        Func<RewardTaskItem, Task<bool>> claim, Func<Task<bool>> confirmHome,
        List<string> failed, CancellationToken ct)
    {
        var success = plan.Count > 0;
        for (var i = 0; i < plan.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (i > 0 && !await confirmHome())
            {
                failed.Add($"{plan[i].Name}：{L.Text("未确认返回主界面。")}");
                return false;
            }
            ct.ThrowIfCancellationRequested();
            if (await claim(plan[i])) continue;
            failed.Add(plan[i].Name);
            success = false;
        }
        return success;
    }
}
