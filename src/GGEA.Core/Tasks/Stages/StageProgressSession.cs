using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>轨道推图的统一入口。页面适配器负责进入作品，共用读取器负责战后解锁、跟随当前选择和同关恢复。</summary>
internal sealed class StageProgressSession(string serial, StageProgressReader reader,
    Func<HardStageEntry, CancellationToken, Task> openTrack,
    Func<StageNodeRecognition, CancellationToken, Task<AutoProgressBattleResult>> battle,
    Func<CancellationToken, Task>? waitForTrack = null,
    Func<HardStageEntry, CancellationToken, Task<bool>>? restoreWork = null, bool reopenOnStaleSelection = false)
{
    public Task<AutoProgressResult> RunAsync(IReadOnlyList<HardStageEntry> works, Action<string> report, CancellationToken ct)
    {
        var runner = new AutoProgressRunner(async (work, token) =>
        {
            await openTrack(work, token);
            return await reader.ReadCurrentWorkForProgressAsync(serial, work, token);
        }, async (work, token) =>
        {
            if (waitForTrack is not null) await waitForTrack(token);
            return await reader.ReadAfterBattleAsync(serial, work, token);
        }, battle, (work, node, token) => reader.AdvanceAfterBattleAsync(serial, work, node, token),
            restoreWork, reopenOnStaleSelection);
        return runner.RunAsync(works, report, ct);
    }
}
