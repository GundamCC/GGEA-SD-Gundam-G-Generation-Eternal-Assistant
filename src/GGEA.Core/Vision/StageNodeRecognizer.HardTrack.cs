using GGEA.App.Config;
using GGEA.App.Tasks;

namespace GGEA.App.Vision;

/// <summary>一张选关截图上的 HARD 编号范围与实际落点。未看清目标和确认未解锁必须分开。</summary>
internal sealed record HardTrackObservation(int? Selected, int? First, int? Last, Roi? PassedTarget, bool Locked)
{
    internal static readonly HardTrackObservation Unknown = new(null, null, null, null, false);
    // 可见范围内可能漏读中间编号。只记录实际命中的目标和光圈，不按相邻编号推算。
    public bool TargetVisible { get; init; }
    public bool MultipleHalos { get; init; }
    public bool UnmappedHalo { get; init; }
    // 历史作品可能仍停在普通关。只授权向右查看后续轨道，不能据此决定任何节点的坐标或通关状态。
    public bool NormalOnly { get; init; }
}

internal interface IHardStageTrackReader : IStageNodeRecognizer
{
    HardTrackObservation ReadHardTrack(ScreenImage screen, HardStageEntry work, int target, CancellationToken ct);
}

public sealed partial class StageNodeRecognizer
{
    internal Task SaveHardTrackFailureAsync(string serial, byte[] png, ScreenImage screen, object context) =>
        _evidence?.SaveAsync("stage-hard-track", new RecognitionFrame(serial, png, screen, []), context) ?? Task.CompletedTask;

    /// <summary>读主线或历史轨道上的实际编号。光圈只表示当前选择，不能据此推断最高已通关关卡。</summary>
    HardTrackObservation IHardStageTrackReader.ReadHardTrack(ScreenImage screen, HardStageEntry work, int target,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var unknown = HardTrackObservation.Unknown;
        var history = _layout == StageNodeLayout.History;
        if (screen.Width != 1920 || screen.Height != 1080 || !history && _layout != StageNodeLayout.Main) return unknown;
        var templates = LoadTemplates();
        var rings = FindSelectedHalos(screen, _layout.Nodes);
        var halo = SelectUniqueHalo(rings);
        int? first = null, last = null, selected = null;
        var normalVisible = false;
        Roi? previous = null, destination = null;
        foreach (var (number, digits) in VisibleNumbers(screen, ct))
        {
            if (number < 1 || number > work.HardCount && (!history || number > work.NormalCount)) continue;
            var kind = RecognizeKind(screen, CreateLabelRoi(digits.CenterX, digits.Y, screen), digits.CenterX, templates, ct);
            if (history && kind == WorkStageKind.Normal && number <= work.NormalCount) normalVisible = true;
            if (kind != WorkStageKind.Hard || number > work.HardCount) continue;
            // 相邻搜索窗可能读取同一字形。重复编号分属不同节点或同一节点读出不同编号时，放弃本帧。
            if (previous is { } prior && Math.Abs(digits.CenterX - prior.CenterX) <= 8)
            {
                if (last != number) return unknown;
                continue;
            }
            if (number <= last) return unknown;
            first ??= number;
            last = number;
            previous = digits;
            if (halo is { } ring && Math.Abs(ring.CenterX - digits.CenterX) <= 26) selected = number;
            if (number == target) destination = digits;
        }

        HardTrackObservation Result(Roi? passed, bool locked) => new(selected, first, last, passed, locked)
        {
            TargetVisible = destination.HasValue,
            MultipleHalos = rings.Count > 0 && halo is null,
            UnmappedHalo = halo.HasValue && !selected.HasValue,
            NormalOnly = first is null && normalVisible
        };

        if (destination is { } point)
        {
            // 通关标记约宽 168px，留出字形与台座的中心偏差，但不纳入相邻关卡的标记。
            var top = point.Y + point.Height;
            var state = RecognizeState(screen, new Roi(point.CenterX - 110, top, 220,
                _layout.Nodes.Y + _layout.Nodes.Height - top), WorkStageKind.Hard, templates);
            if (state is WorkStageNodeState.Completed or WorkStageNodeState.Cleared)
                return Result(point, false);
            if (state == WorkStageNodeState.Locked) return Result(null, true);
        }

        // 漏识别通关标记不能等同于未通关。唯一的 NEXT 指向未通关节点，历史普通关排在全部 HARD 之前。
        var next = RecognizeNext(screen, work, ct)?.Position;
        var locked = next is { Kind: WorkStageKind.Hard } && next.Number <= target ||
                     history && next is { Kind: WorkStageKind.Normal or WorkStageKind.Boss };
        return Result(null, locked);
    }
}
