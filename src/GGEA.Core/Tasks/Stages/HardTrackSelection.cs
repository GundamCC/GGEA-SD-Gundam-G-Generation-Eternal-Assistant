using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>一次观察只使用同帧的作品、详情和节点。切换时两处编号可能先后更新。</summary>
internal sealed record HardTrackSelection(int? WorkId, int? Title, HardTrackObservation Track, int HardCount,
    int Target, bool History = false, bool HasExpert = false)
{
    public bool Conflict => Title.HasValue && (Title < 1 || Title > HardCount ||
        Track.Selected.HasValue && Track.Selected != Title) ||
        (History || HasExpert) && Track.MultipleHalos ||
        History && Title.HasValue && Track.UnmappedHalo && !Track.NormalOnly;

    // EXPERT 紧邻末个 HARD。光圈未对应到 HARD 时，旧标题不能授权略过，仍可按实读节点切关。
    public int? Current => Conflict ? null : HasExpert ? Track.Selected : Title ?? Track.Selected;

    // 标题能补充选中编号，不能替代轨道上的 HARD 字样、对应数字和该节点自己的通关标记。
    public bool Matches => Current == Target && Track.PassedTarget.HasValue && !Track.Locked;

    public static HardTrackSelection ReadHistory(ScreenImage screen, HardStageEntry work, int target,
        IHardStageTrackReader reader, HistoryStageVision vision, OnnxTextRecognizer ocr, CancellationToken ct)
    {
        var id = vision.ReadTrackWorkId(screen, ct);
        if (id != work.Id) return new(id, null, HardTrackObservation.Unknown, work.HardCount, target, true);
        var track = reader.ReadHardTrack(screen, work, target, ct);
        var title = HistoryHardTitleRecognizer.Read(screen, ocr, ct);
        return new(id, title, track, work.HardCount, target, true);
    }

    public string Describe()
    {
        var missing = L.Text("未识别");
        // 第六列只是配置内部位置，诊断信息展示游戏里的难度和编号。
        string? Display(int? index) => HasExpert && index == HardStageEntry.ExpertIndex ? "EXPERT 1" : index?.ToString();
        var halo = Track.MultipleHalos ? L.Text("多个候选") : Track.UnmappedHalo ? L.Text("未对应 HARD 编号")
            : Display(Track.Selected) ?? L.Text("未检出");
        var number = Track.TargetVisible ? L.Text("已识别") : missing;
        var passed = Track.PassedTarget.HasValue ? L.Text("已确认") : L.Text("未确认");
        var detail = L.Format($"作品 {WorkId?.ToString() ?? missing}，标题 {Title?.ToString() ?? missing}，光圈 {halo}，目标编号{number}，通关标记{passed}，可见 HARD {Display(Track.First) ?? "?"}～{Display(Track.Last) ?? "?"}");
        return Conflict ? L.Format($"{detail}，选中信息冲突") : detail;
    }
}
