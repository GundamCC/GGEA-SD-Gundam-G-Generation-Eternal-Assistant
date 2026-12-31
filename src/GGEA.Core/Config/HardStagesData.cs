using System.Text.Json.Serialization;

namespace GGEA.App.Config;

/// <summary>仅推图会话使用。普通历史作品没有页签，双页签作品内的编号各自从 1 开始。</summary>
internal enum HistoryTrack { Default, Normal, Another }

/// <summary>
/// Hard 关卡数据集合（维护文件 resources/hard_stages.json）。
/// </summary>
public sealed class HardStagesData
{
    [JsonPropertyName("hardStages")]
    public List<HardStageEntry> HardStages { get; set; } = new();
}

/// <summary>
/// 单个作品条目：
/// id = 作品 ID，work = 作品名，normalCount = 普通关卡数量（最后一关为 BOSS），
/// sideStories = 支线关卡数量，hardCount = Hard 关卡数量（1~5），
/// screenshot = 该作品的识别素材文件名，相对于 resources/templates/logo；
/// 可登记 PNG 截图或 WebP Logo，实际解码与匹配支持由识别器负责。
/// </summary>
public sealed class HardStageEntry
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("work")]
    public string Work { get; set; } = "";

    /// <summary>主线按编号推定末关 BOSS；故事事件使用画面上的实际类型。</summary>
    [JsonPropertyName("inferFinalBoss")]
    public bool InferFinalBoss { get; init; } = true;

    /// <summary>挑战地图上提前开放的 HARD 1，仅用于排序，不改变普通主线的配置与编号。</summary>
    [JsonIgnore]
    internal int? Hard1AfterNormal { get; init; }

    [JsonPropertyName("normalCount")]
    public int NormalCount { get; set; }

    /// <summary>普通关资料不完整时，只接受数据中已有的编号范围。上限不等同于 BOSS 编号。</summary>
    [JsonPropertyName("normalNumberLimit")]
    public int? NormalNumberLimit { get; set; }

    // 兼容旧目录只记录普通关识别上限的情况，不推算点击位置。
    internal bool ReadNormalFromTrack => NormalCount == 0 && NormalNumberLimit.HasValue;
    internal int NormalStageLimit => ReadNormalFromTrack ? NormalNumberLimit!.Value : NormalCount;

    /// <summary>系列完成后在 HARD 末尾另开 EXPERT。关卡存在与是否选择它分开记录。</summary>
    [JsonPropertyName("hasExpert")]
    public bool HasExpert { get; set; }

    // 轨道上 HARD 只占 1～5，EXPERT 1 独用第六列。保存方案时使用独立开关。
    internal const int ExpertIndex = 6;
    internal static string StageLabel(int index) => index == ExpertIndex ? "EXPERT 1" : $"HARD {index}";
    [JsonIgnore]
    internal bool IncludeExpert { get; init; }

    /// <summary>冻结新加入队列的终点，不改变主线目录或 AP 方案。</summary>
    internal HardStageEntry ForProgress(bool includeExpert) => new()
    {
        Id = Id, Work = Work, Screenshot = Screenshot, NormalCount = NormalCount,
        NormalNumberLimit = NormalNumberLimit, SideStories = SideStories, HardCount = HardCount,
        InferFinalBoss = InferFinalBoss, HasExpert = HasExpert, IncludeExpert = HasExpert && includeExpert
    };

    /// <summary>位于 NORMAL/BOSS 与 HARD 之间的 SIDE STORY 关卡数量。</summary>
    [JsonPropertyName("sideStories")]
    public int SideStories { get; set; }

    [JsonPropertyName("anotherCount")]
    public int AnotherCount { get; set; }

    [JsonIgnore]
    internal HistoryTrack Track { get; init; }

    // 独立页签内关号从一重新开始，按页签内的末关确认完成。
    internal HardStageEntry ForHistoryTab(bool another) => new()
    {
        Id = Id, Work = Work, Screenshot = Screenshot, InferFinalBoss = false,
        Track = another ? HistoryTrack.Another : HistoryTrack.Normal,
        NormalCount = another ? AnotherCount : NormalCount
    };

    [JsonPropertyName("hardCount")]
    public int HardCount { get; set; }

    [JsonPropertyName("screenshot")]
    public string Screenshot { get; set; } = "";
}
