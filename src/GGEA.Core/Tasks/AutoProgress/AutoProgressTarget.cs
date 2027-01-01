using GGEA.App.Localization;
using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>队列项冻结类别与目标。挑战与主线按各自的关数推进，按模式分别去重。</summary>
public sealed record AutoProgressTarget(HardStageEntry? MainWork, FierceEnemyUnit? Enemy, HardStageEntry? HistoryWork = null, bool AttackHistoryBoss = true)
{
    internal LimitedEventDefinition? Activity { get; init; }
    public bool IsChallenge { get; init; }

    /// <summary>仅给本次核实的主线关卡附加弹窗权限，不能带入其他难度、作品或后续任务。</summary>
    internal AutoProgressFlowTemplates ForMainStage(AutoProgressFlowTemplates defaults, StageNodeRecognition node)
    {
        if (WaitForDelayedSeriesReward(node)) return defaults with { WaitForDelayedSeriesReward = true };
        if (!IsChallenge && Activity is null && HistoryWork is null && Enemy is null &&
            MainWork is { HasExpert: true, IncludeExpert: true } work &&
            node is { Kind: WorkStageKind.Expert, Number: 1, State: WorkStageNodeState.Incomplete, Position: not null } &&
            WorkStageSequencePlanner.TryGetPosition(work, node.Kind, 1, out var expected) && node.Position == expected)
        {
            // 与活动共用同一条「将消耗 1 次可出击次数」提示和蓝色出击按钮。
            var hint = EventStagesService.PathFor("sortie_attempt_cost");
            return defaults with { MainExpertAttempt = true, EventAttemptHint = System.IO.File.Exists(hint) ? hint : null };
        }
        return defaults;
    }

    // 部分主线末关仍显示 NORMAL。用本轮确认的实际节点区分末关，不把它改成 BOSS，
    // 也不能把未知编号的上限、历史或挑战轨道当作系列完成依据。
    internal bool WaitForDelayedSeriesReward(StageNodeRecognition node) =>
        !IsChallenge && MainWork is { InferFinalBoss: false, NormalCount: > 0 } work &&
        node is { Kind: WorkStageKind.Normal, State: WorkStageNodeState.Incomplete, Position: not null } &&
        node.Number == work.NormalCount &&
        WorkStageSequencePlanner.TryGetPosition(work, node.Kind, work.NormalCount, out var expected) &&
        node.Position == expected;

    public string Key => IsChallenge && MainWork is { } challenge ? $"challenge:{challenge.Id}"
        : Activity is { } activity ? $"event:{activity.Id}" : HistoryWork is { AnotherCount: > 0 } split
        ? L.Format($"历史 · NORMAL {split.NormalCount} 关 → ANOTHER {split.AnotherCount} 关") : HistoryWork is { } history ? $"history:{history.Id}" : MainWork is { } work ? $"main:{work.Id}" : $"enemy:{Enemy!.Id}";
    public string Work => Activity?.Work ?? HistoryWork?.Work ?? MainWork?.Work ?? Enemy!.Name;
    public string Summary => IsChallenge && MainWork is { } challenge ? L.Format($"主线挑战 · 推进至 HARD {challenge.HardCount}")
        : Activity is not null ? L.Text("限时活动 · 事件关卡推图") : HistoryWork is { } history
        ? AttackHistoryBoss ? L.Format($"历史 · 关卡至 HARD {history.HardCount} → BOSS 六关 → 双 100% 复核")
            : L.Format($"历史 · 仅关卡至 HARD {history.HardCount} → 关卡 100% 复核")
        : MainWork is { HasExpert: true, IncludeExpert: true } expert
        ? L.Format($"主线 · 普通 {expert.NormalCount} 关 · HARD {expert.HardCount} 关 · EXPERT 1 关")
        : MainWork is { ReadNormalFromTrack: true } observed
        ? L.Format($"主线 · 按当前进度推进至 HARD {observed.HardCount}")
        : MainWork is { InferFinalBoss: false } normal
        ? L.Format($"主线 · 普通 {normal.NormalCount} 关 · HARD {normal.HardCount} 关")
        : MainWork is { } work
        ? L.Format($"主线 · 普通（含 BOSS）{work.NormalCount} 关 · 支线 {work.SideStories} 关 · HARD {work.HardCount} 关")
        : L.Text("强敌来袭 · NORMAL → HARD → EXPERT · 跳过 CLEAR / COMPLETE");
}
