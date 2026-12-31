using System.Text.Json.Serialization;

namespace GGEA.App.Config;

/// <summary>
/// 作品 → 主要关卡画布坐标映射集合（维护文件 resources/stage_work_positions.json）。
/// 坐标均为“从画布最左端算起”的画布坐标，用于进入 MAIN STAGE 后直接滚动定位。
/// </summary>
public sealed class StageWorkPositionsData
{
    [JsonPropertyName("positions")]
    public List<StageWorkPosition> Positions { get; set; } = new();

    /// <summary>按作品 ID 查找位置；未配置返回 null。</summary>
    public StageWorkPosition? Find(int id)
        => Positions.FirstOrDefault(p => p.Id == id);
}

/// <summary>
/// 单个作品的位置：id 对应 hard_stages.json 中的作品 ID。
/// </summary>
public sealed class StageWorkPosition
{
    // 从新版本目录补入的坐标尚未写进用户文件，第一次编辑时允许追加。
    internal bool FromDefaults { get; set; }

    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>只有搜索起点时借用前置作品定位，不能反过来用该作品测量画布偏移。</summary>
    [JsonPropertyName("searchFromId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SearchFromId { get; set; }

    /// <summary>画布 X 坐标（相对最左端）。</summary>
    [JsonPropertyName("canvasX")]
    public int CanvasX { get; set; }

    /// <summary>画布 Y 坐标（屏幕纵坐标，画布不纵向滚动）。</summary>
    [JsonPropertyName("canvasY")]
    public int CanvasY { get; set; }

    /// <summary>是否已在真机上验证过（可选，仅作人工核对标记）。</summary>
    [JsonPropertyName("verified")]
    public bool Verified { get; set; }
}
