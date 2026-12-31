using GGEA.App.Config;
using GGEA.App.Tasks;

namespace GGEA.App.Vision;

/// <summary>一张选关截图上的 HARD 编号范围与实际落点。未看清目标和确认未解锁必须分开。</summary>
internal sealed record HardTrackObservation(int? Selected, int? First, int? Last, Roi? PassedTarget, bool Locked)
{
    internal static readonly HardTrackObservation Unknown = new(null, null, null, null, false);
    // 可见范围内可能漏读中间编号。只记录实际命中的目标和光圈，不按相邻编号推算。
    public bool TargetVisible { get; init; }
    public WorkStageNodeState PassedState { get; init; }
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
            var kind = RecognizeKind(screen, CreateLabelRoi(digits.CenterX, digits.Y, screen), digits.CenterX, templates, ct,
                work.HasExpert && number == 1);
            if (history && kind == WorkStageKind.Normal && number <= work.NormalCount) normalVisible = true;
            if (kind is not (WorkStageKind.Hard or WorkStageKind.Expert) || number > work.HardCount) continue;
            var index = kind == WorkStageKind.Expert ? HardStageEntry.ExpertIndex : number;
            // 相邻搜索窗可能读取同一字形。重复编号分属不同节点或同一节点读出不同编号时，放弃本帧。
            if (previous is { } prior && Math.Abs(digits.CenterX - prior.CenterX) <= 8)
            {
                if (last != index) return unknown;
                continue;
            }
            // EXPERT 的数字重新从 1 开始。仅把末个 HARD 右邻、标签与编号齐全的节点映射到独立槽位。
            if (kind == WorkStageKind.Expert &&
                (last != work.HardCount || !IsRightNeighbor(previous, digits.CenterX))) continue;
            if (index <= last) return unknown;
            first ??= index;
            last = index;
            previous = digits;
            if (halo is { } ring && Math.Abs(ring.CenterX - digits.CenterX) <= 26) selected = index;
            if (index == target) destination = digits;
        }

        HardTrackObservation Result(Roi? passed, bool locked) => new(selected, first, last, passed, locked)
        {
            TargetVisible = destination.HasValue,
            MultipleHalos = rings.Count > 0 && halo is null,
            UnmappedHalo = halo.HasValue && !selected.HasValue,
            NormalOnly = first is null && normalVisible
        };

        var expert = work.HasExpert && target == HardStageEntry.ExpertIndex;
        if (destination is { } point)
        {
            // 通关标记约宽 168px，留出字形与台座的中心偏差，但不纳入相邻关卡的标记。
            var top = point.Y + point.Height;
            var state = RecognizeState(screen, new Roi(point.CenterX - 110, top, 220,
                _layout.Nodes.Y + _layout.Nodes.Height - top), expert ? WorkStageKind.Expert : WorkStageKind.Hard, templates);
            if (state is WorkStageNodeState.Completed or WorkStageNodeState.Cleared)
                return Result(point, false) with { PassedState = state };
            // 已解锁的 EX 即使没有 NEXT，也可能有自己的 NEW。明确未通关时只跳过该关，保留已选 HARD。
            if (state == WorkStageNodeState.Locked || expert && state == WorkStageNodeState.Incomplete)
                return Result(null, true);
        }
        else if (expert && last == work.HardCount && previous is { } hard && HasLockedRightNeighbor(screen, hard.CenterX, ct))
            return Result(null, true);

        // 漏识别通关标记不能等同于未通关。唯一的 NEXT 指向未通关节点，历史普通关排在全部 HARD 之前。
        var next = RecognizeNext(screen, work, ct)?.Position;
        var locked = next is { Kind: WorkStageKind.Hard } && next.Number <= target ||
                     expert && next is { Kind: WorkStageKind.Expert } ||
                     history && next is { Kind: WorkStageKind.Normal or WorkStageKind.Boss };
        return Result(null, locked);
    }

    // 用既有相邻槽的搜索范围验证实读位置。这一范围不能用于推算下一关的点击坐标。
    private static bool IsRightNeighbor(Roi? left, int rightX) =>
        left is { } prior && rightX - prior.CenterX is >= 120 and <= 260;

    /// <summary>末尾 EXPERT 也从 1 编号，须在同帧核对相邻关卡，不能只凭缺少 HARD 标签确认。</summary>
    private bool AmbiguousFirstNode(ScreenImage frame, HardStageEntry work, WorkStageKind kind, int? number,
        int centerX, CancellationToken ct)
    {
        if (!work.HasExpert || number != 1) return false;
        if (kind == WorkStageKind.Expert)
        {
            var lastHard = WorkStageSequencePlanner.GetTotalCount(work.NormalStageLimit, work.SideStories, work.HardCount);
            return !IsRightNeighbor(FindVisiblePosition(frame, work, lastHard, ct), centerX);
        }
        if (kind != WorkStageKind.Normal || HasLockedRightNeighbor(frame, centerX, ct)) return false;
        var second = FindVisiblePosition(frame, work, 2, ct);
        return second is null || second.Value.CenterX <= centerX + LabelCenterTolerancePx;
    }

    private bool HasLockedRightNeighbor(ScreenImage frame, int centerX, CancellationToken ct)
    {
        // 未解锁的后续关号是暗字，台座还会混入背景。只在右侧相邻一格查找独立的白锁字形。
        // 它只证明右侧还有节点，不用来选择关卡，也不参与当前节点的锁定判定。
        var track = _layout.Nodes;
        var left = centerX + 120;
        var right = new Roi(left, _layout.HaloTop - 60, Math.Min(140, track.X + track.Width - left), 180);
        return LoadTemplates().TryGetValue("hard_base_lock_glyph", out var glyph) && right.Width >= glyph.Width &&
            glyph.Texture.Value.Match(frame, right, .85, ct) is not null;
    }

    /// <summary>只用于推图完结判断。光圈已移到 EXPERT 时，原选中项与 AP 当前选择仍由各自的识别入口读取。</summary>
    internal StageNodeRecognition? RecognizeProgress(ScreenImage frame, HardStageEntry work, CancellationToken ct)
    {
        var selected = RecognizeSelected(frame, work, ct);
        if (!work.HasExpert) return selected;
        if (work.IncludeExpert && selected is { Kind: WorkStageKind.Hard, HasPassed: true } &&
            selected.Number == work.HardCount && HasLockedRightNeighbor(frame, selected.CenterX, ct))
            return selected with { NextExpertLocked = true };
        if (!work.IncludeExpert && selected?.Kind == WorkStageKind.Expert) selected = null;
        var finalKind = work.IncludeExpert ? WorkStageKind.Expert : WorkStageKind.Hard;
        var finalNumber = work.IncludeExpert ? 1 : work.HardCount;
        if (selected?.Position is not null &&
            (!selected.HasPassed || selected.Kind == finalKind && selected.Number == finalNumber))
            return selected;

        // 只接受本轮终点自己的字样、编号与 CLEAR / COMPLETE，不能从相邻节点推断。
        var track = ((IHardStageTrackReader)this).ReadHardTrack(frame, work,
            work.IncludeExpert ? HardStageEntry.ExpertIndex : work.HardCount, ct);
        if (track.PassedTarget is not { } digits ||
            !WorkStageSequencePlanner.TryGetPosition(work, finalKind, finalNumber, out var position))
            return selected;
        return new(digits.CenterX, digits.CenterY, finalKind, finalNumber,
            track.PassedState, position, $"已确认最终 {GetKindText(finalKind)} {finalNumber} 通关标记。", digits);
    }
}
