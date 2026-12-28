using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;

namespace GGEA.App.Vision;

/// <summary>在共享节点算法外增加历史作品的同帧身份边界，缩小后的 Logo 也须通过全目录竞争复核。</summary>
public sealed class HistoryStageNodeRecognizer(AutomationService automation, StageNodeRecognizer nodes,
    HistoryProgressNavigator navigation) : IStageNodeRecognizer, IStageNextNodeRecognizer
{
    /// <summary>每张用于节点决策的截图先验证作品和页面，两帧编号、状态与位置一致才返回。</summary>
    public Task<StageNodeRecognition?> RecognizeSelectedAsync(string serial, HardStageEntry work, CancellationToken ct = default) =>
        PageObservation.ReadAsync(() => ReadSelectedAsync(serial, work, ct), ct);

    private async Task<StageNodeRecognition?> ReadSelectedAsync(string serial, HardStageEntry work, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + GameTiming.ShortRecognitionTimeoutMs;
        var previous = await Read();
        if (previous is { NextTrackUnlocked: true }) return previous;
        StageNodeRecognition? stopEvidence = null;
        // 编号动画或背景叠色可能使单帧失败；有限采样寻找相邻两帧，不因第一帧缺号直接丢弃完成状态。
        while (true)
        {
            var finalConfirmation = !await GameTiming.WaitForNextObservationAsync(deadline,
                previous is not null ? GameTiming.ConfirmationIntervalMs : GameTiming.RecognitionIntervalMs, ct);
            if (finalConfirmation)
            {
                if (previous is null) break;
                await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
            }
            var next = await Read();
            if (next is { NextTrackUnlocked: true }) return next;
            if (ConfirmObservation(previous, next) is { } stable)
            {
                if (stable.Position is not null) return stable;
                stopEvidence = stable;
            }
            if (finalConfirmation) break;
            previous = next;
        }
        return stopEvidence;

        async Task<StageNodeRecognition?> Read()
        {
            var screen = await automation.CaptureScreenAsync(serial, ct);
            return await Task.Run(() =>
            {
                if (work.Track != HistoryTrack.Default)
                {
                    // 战后第一帧可能还是上锁的 NORMAL，解锁可发生在之后的任一次取图。
                    if (navigation.HasUnlockedNextTrack(screen, work, ct)) return StageNodeRecognition.AnotherUnlocked;
                    return nodes.RecognizeSelected(screen, work, ct);
                }
                var selected = nodes.RecognizeSelected(screen, work, ct);
                if (selected?.Position is not null) navigation.RequireTrackIdentity(screen, ct);
                else navigation.Require(screen, HistoryPageKind.StageNodes, ct);
                return selected;
            }, ct);
        }
    }

    /// <summary>可信编号与禁止出击状态分开确认；缺号不能把两帧已通过/锁定降级成允许重打。</summary>
    internal static StageNodeRecognition? ConfirmObservation(StageNodeRecognition? first, StageNodeRecognition? next)
    {
        if (first is null || next is null || first.State != next.State ||
            Math.Abs(first.CenterX - next.CenterX) > 8) return null;
        if (first.Position is not null && first.Position == next.Position &&
            first.NumberRegion is Roi a && next.NumberRegion is Roi b &&
            Math.Abs(a.CenterX - b.CenterX) <= 8 && Math.Abs(a.CenterY - b.CenterY) <= 12) return next;
        // 只保留禁止重复出击的证据，不能用单帧编号宣告最终关已完成。
        return Math.Abs(first.CenterY - next.CenterY) <= 12 && (next.HasPassed || next.State == WorkStageNodeState.Locked)
            ? next with { Kind = WorkStageKind.Unknown, Number = null, Position = null, NumberRegion = null }
            : null;
    }

    /// <summary>NEXT 授权仍来自当前作品的完整标记与编号，其他页面即使外观相似也不能使用。</summary>
    public StageNextNodeRecognition? RecognizeNext(ScreenImage screen, HardStageEntry work, CancellationToken ct = default)
        => ObserveNext(screen, work, ct).Next;

    // 等待 NEXT 时也可能换页。让调用方立即接管新页签，不让相同的关号授权旧页点击。
    internal (StageNextNodeRecognition? Next, bool Unlocked) ObserveNext(ScreenImage screen, HardStageEntry work, CancellationToken ct)
    {
        if (navigation.HasUnlockedNextTrack(screen, work, ct)) return (null, true);
        var next = nodes.RecognizeNext(screen, work, ct);
        if (next is null) return (null, false);
        // 等待 NEXT 时游戏可能已经自动换关。用同帧光圈、编号和台座判断是否还需要点击。
        var selected = nodes.RecognizeSelected(screen, work, ct);
        // ANOTHER 缺弧、两个台座同时亮起或编号不清时，不能把未知选择当成尚未选中 NEXT。
        if (work.Track == HistoryTrack.Another && selected?.Position is null) return (null, false);
        if (selected?.Position != next.Position) return (next, false);
        return (selected.HasPassed || selected.State == WorkStageNodeState.Locked ? null : next with { AlreadySelected = true }, false);
    }
}
