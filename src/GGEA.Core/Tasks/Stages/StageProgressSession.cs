using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>轨道推图的统一入口。页面适配器负责进入作品，共用读取器负责战后解锁、跟随当前选择和同关恢复。</summary>
internal sealed class StageProgressSession(string serial, StageProgressReader reader,
    Func<HardStageEntry, CancellationToken, Task> openTrack,
    Func<StageNodeRecognition, CancellationToken, Task<AutoProgressBattleResult>> battle,
    Func<CancellationToken, Task>? waitForTrack = null,
    Func<HardStageEntry, CancellationToken, Task<bool>>? restoreWork = null)
{
    public Task<AutoProgressResult> RunAsync(IReadOnlyList<HardStageEntry> works, Action<string> report, CancellationToken ct)
    {
        StageNodeRecognition? settled = null;
        HardStageEntry? activeWork = null;
        var returningFromBattle = false;
        var runner = new AutoProgressRunner(async (work, token) =>
        {
            if (activeWork != work) settled = null;
            activeWork = work;
            await openTrack(work, token);
            returningFromBattle = false;
            return await reader.ReadCurrentWorkForProgressAsync(serial, work, token);
        }, async (work, token) =>
        {
            // 战后首次返回才重新确认页面与页签。原地等待仍由读取器逐帧核对所属作品与节点。
            if (returningFromBattle && waitForTrack is not null) await waitForTrack(token);
            returningFromBattle = false;
            return await reader.ReadAfterBattleAsync(serial, work, token, settled);
        }, async (node, token) =>
        {
            var result = await battle(node, token);
            returningFromBattle = true;
            if (result.Completed) settled = node;
            return result;
        }, restoreWork)
        {
            ActiveTickCount = () => reader.ActiveTickCount,
            ProgressTimeoutMs = reader.ProgressTimeoutMs
        };
        return runner.RunAsync(works, report, ct);
    }
}
