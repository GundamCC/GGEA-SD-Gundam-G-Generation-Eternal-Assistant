using GGEA.App.Config;

namespace GGEA.App.Tasks;

/// <summary>
/// 作品关卡序列规划器。
/// 普通末关与同编号的 BOSS 共用序号，支线位于普通末关之后、HARD 之前。
/// 统一序号用于把识别到的当前节点与像素距离关联，禁止再假设固定五槽位。
/// </summary>
public static class WorkStageSequencePlanner
{
    /// <summary>部分挑战在普通关途中开放 HARD 1。按目录顺序比较进度，是否可出击仍以当前选中节点为准。</summary>
    internal static bool TryGetPosition(HardStageEntry work, WorkStageKind kind, int number, out WorkStagePosition? position)
    {
        // 是否存在节点与是否允许本轮出击分开。EXPERT 1 接在末个 HARD 后，不占用 HARD 5。
        if (kind == WorkStageKind.Expert)
        {
            position = work.HasExpert && number == 1 && work.HardCount > 0
                ? new(kind, 1, GetTotalCount(work.NormalStageLimit, work.SideStories, work.HardCount) + 1)
                : null;
            return position is not null;
        }
        if (work.ReadNormalFromTrack)
        {
            // 从轨道读取的 BOSS 与同编号普通关共享进度。HARD 只按实际难度编号排序。
            position = kind switch
            {
                WorkStageKind.Normal or WorkStageKind.Boss when number > 0 && number <= work.NormalStageLimit
                    => new(kind, number, number),
                WorkStageKind.Hard when number > 0 && number <= work.HardCount
                    => new(kind, number, work.NormalStageLimit + number),
                _ => null,
            };
            return position is not null;
        }
        if (!TryGetPosition(work.NormalCount, work.SideStories, work.HardCount, kind, number,
                out position, work.InferFinalBoss) || position is null) return false;
        if (work.Hard1AfterNormal is not int after) return true;
        if (kind == WorkStageKind.Hard && number == 1)
            position = position with { OverallIndex = after + 1 };
        else if (kind is WorkStageKind.Normal or WorkStageKind.Boss && number > after)
            position = position with { OverallIndex = number + 1 };
        return true;
    }

    /// <summary>返回作品内全部节点数。</summary>
    public static int GetTotalCount(int normalCount, int sideStories, int hardCount)
        => Math.Max(0, normalCount) + Math.Max(0, sideStories) + Math.Max(0, hardCount);

    /// <summary>根据类型和显示编号换算从左到右的一基序号。</summary>
    public static bool TryGetPosition(
        int normalCount,
        int sideStories,
        int hardCount,
        WorkStageKind kind,
        int number,
        out WorkStagePosition? position, bool inferFinalBoss = true)
    {
        position = null;
        if (normalCount < 1 || sideStories < 0 || (hardCount < 0 || hardCount == 0 && inferFinalBoss) || number < 1)
        {
            return false;
        }

        switch (kind)
        {
            case WorkStageKind.Normal when number < normalCount || (!inferFinalBoss && number == normalCount):
                position = new WorkStagePosition(kind, number, number);
                return true;
            case WorkStageKind.Boss when number == normalCount:
                position = new WorkStagePosition(kind, number, normalCount);
                return true;
            case WorkStageKind.SideStory when number <= sideStories:
                position = new WorkStagePosition(kind, number, normalCount + number);
                return true;
            case WorkStageKind.Hard when number <= hardCount:
                position = new WorkStagePosition(kind, number, normalCount + sideStories + number);
                return true;
            default:
                return false;
        }
    }
}
