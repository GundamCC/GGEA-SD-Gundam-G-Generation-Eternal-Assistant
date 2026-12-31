using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using GGEA.App.Logging;

namespace GGEA.App.Config;

/// <summary>AP 消耗配置文件的根对象，保存多个命名方案及最后选择项。</summary>
public sealed class ApConsumptionProfilesData
{
    [JsonPropertyName("lastSelectedProfile")]
    public string LastSelectedProfile { get; set; } = string.Empty;

    [JsonPropertyName("profiles")]
    public List<ApConsumptionProfile> Profiles { get; set; } = new();

    // 升级前没有这一方案，与用户主动删除后的空位要分开处理。
    [JsonPropertyName("historyPresetRemoved")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HistoryPresetRemoved { get; set; }
}

/// <summary>一个可命名的 AP 消耗方案，作品列表顺序就是执行顺序。</summary>
public sealed class ApConsumptionProfile
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("works")]
    public List<ApConsumptionProfileWork> Works { get; set; } = new();
}

/// <summary>方案中的作品及已勾选 Hard 关卡编号。</summary>
public sealed class ApConsumptionProfileWork
{
    // 历史作品独立存储。旧方案的 workId 始终表示主线，旧客户端也不会把历史编号当成主线执行。
    [JsonPropertyName("workId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int WorkId { get; set; }

    [JsonPropertyName("historyWorkId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? HistoryWorkId { get; set; }

    [JsonIgnore] public bool IsHistory => HistoryWorkId.HasValue;
    [JsonIgnore] public int CatalogId => HistoryWorkId ?? WorkId;

    [JsonPropertyName("hardStages")]
    public List<int> HardStages { get; set; } = new();

    // HARD 全选与 EXPERT 各自保存，升级旧方案时不授予额外的略过权限。
    [JsonPropertyName("expert")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Expert { get; set; }
}

/// <summary>读取、更新和保存 AP 消耗命名配置。</summary>
public sealed class ApConsumptionProfileService
{
    internal const string HistoryPresetName = "历史关卡";
    private const string NewestFirstName = "作品倒序";
    private const string Budget300Name = "300AP方案";
    internal IReadOnlyList<HardStageEntry>? MainWorks { private get; set; }
    internal IReadOnlyList<HardStageEntry> HistoryWorks { private get; set; } = [];
    private readonly IGgeaLog _log;

    public ApConsumptionProfileService(IGgeaLog log)
    {
        _log = log;
    }

    // 1.6.4.1 随包主线预设快照。每项是作品 ID，冒号后为已勾选 HARD，未勾选作品也参与顺序核对。
    // 旧客户端没有预设标志，仅凭名称或部分选中关卡不能区分用户另存的方案。
    private static readonly Dictionary<string, string> OriginalMainPresets = new(StringComparer.Ordinal)
    {
        ["武装强化零件[物理格斗]"] = "1:1 10:2 12:1 19:3 18:3,5 16:4 7:2 2 3 4 5 6 8 9 11 13 14 15 17",
        ["武装强化零件[光束格斗]"] = "3:1 14:1 10:3 11:2 15:3 9:2 16:2 1 12 19 18 7 2 4 5 6 8 13 17",
        ["武装强化零件[特殊格斗]"] = "20:1,3 13:1 4:2 5:1,3 8:1 3 14 10 11 15 9 16 1 12 19 18 7 2 6 17",
        ["武装强化零件[物理射击]"] = "1:2 2:1 10:1 11:1,3 19:2 18:2,4 20:2 13 4 5 8 3 14 15 9 16 12 7 6 17",
        ["武装强化零件[光束射击]"] = "1:3 2:2 3:3 13:3 15:2 16:3 6:1 17:2,4 7:1,3 10 14 11 9 12 19 18 4 5 8",
        ["武装强化零件[特殊射击]"] = "13:2 12:2,4 4:3 5:2,4 8:2 17:1,3 3 14 10 11 15 9 16 1 19 18 7 2 6",
        ["武装强化零件[觉醒]"] = "2:3 3:2 9:3 12:3 16:5 4:1 1 13 15 6 17 7 10 14 11 19 18 5 8",
        ["UC"] = "20:1,2,3 7:1,2,3 8:1,2 6:1 17 5:1,2,3,4 4:1,2,3 16 9 18 12 19 15 11 3:1,2,3 14 10 13 2:1,2,3 1:1,2,3",
        ["独立世界"] = "20 7 8 6 17:1,2,3,4 5 4 16:1,2,3,4,5 9:1,2,3 18:1,2,3,4,5 12:1,2,3,4 19:1,2,3 15:1,2,3 11:1,2,3 3 14:1 10:1,2,3 13:1,2,3 2 1",
        ["角色需求的俘获机体"] = "20:1 7:1,2,3 8:1 6:1 17:1,3 5:2,4 4:1,2,3 16:1 9:1,3 18:1,4 12:1,3 19:1,2 15:1 11:3 3:1,2,3 14 10:1,3 13:2,3 2:1,2,3 1:1,2,3",
        ["现有ult"] = "1:1,2,3 2:1,2,3 3:1,2,3 13:1,2,3 15 16:1,2,3,4,5 6 17 7 10:1,2,3 14 11 9 12 19 18 4 5 8 20",
    };

    private static readonly IReadOnlyList<ApConsumptionProfile> BundledPresets = ReadBundledPresets();
    private static readonly IReadOnlyList<ApConsumptionProfileWork> BundledNewestFirst =
        BundledPresets.FirstOrDefault(p => p.Name == NewestFirstName)?.Works ?? [];

    private static IReadOnlyList<ApConsumptionProfile> ReadBundledPresets()
    {
        using var source = typeof(ApConsumptionProfileService).Assembly.GetManifestResourceStream("GGEA.ApConsumptionPresets.json");
        return source is null ? [] : JsonSerializer.Deserialize<ApConsumptionProfilesData>(source)?.Profiles ?? [];
    }

    /// <summary>主线 HARD 格的掉落提示始终使用随包数据，不随玩家编辑、删除或更名而改变。</summary>
    internal static string? HardPartName(int workId, int hardStage)
    {
        const string prefix = "武装强化零件[";
        var preset = BundledPresets.FirstOrDefault(p => p.Name.StartsWith(prefix, StringComparison.Ordinal) &&
            p.Works.Any(w => w.WorkId == workId && w.HardStages.Contains(hardStage)));
        return preset?.Name[prefix.Length..^1];
    }

    // 窗口使用实际主线目录，独立读取配置时以随包的完整 HARD 列表为准。
    private IEnumerable<(int Id, int Count)> MainCatalog() =>
        MainWorks?.Where(w => w.HardCount is >= 1 and <= 5).DistinctBy(w => w.Id).Select(w => (w.Id, w.HardCount))
        ?? BundledNewestFirst.Reverse().Select(w => (w.WorkId, w.HardStages.Count));

    /// <summary>从 G 复国起，按主线目录的追加顺序逐个置顶。旧作品的开放顺序不等于编号顺序。</summary>
    private void UpgradeNewestFirst(ApConsumptionProfile saved)
    {
        const int reconguistaId = 21;
        foreach (var (id, count) in MainCatalog().Where(w => w.Id >= reconguistaId))
        {
            // 旧版保存时可能已将新作追加在历史作品之后。移动原项，保留手选关卡，新增项只选 HARD。
            var index = saved.Works.FindIndex(w => !w.IsHistory && w.WorkId == id);
            var work = index >= 0 ? saved.Works[index] : new ApConsumptionProfileWork
            {
                WorkId = id,
                HardStages = Enumerable.Range(1, count).ToList()
            };
            if (index >= 0) saved.Works.RemoveAt(index);
            saved.Works.Insert(0, work);
        }
    }

    /// <summary>每关按 10 AP × 3 次预算。按关取最新十个，最后一部作品可能只选末尾几关。</summary>
    private void RefreshBudget300(ApConsumptionProfile saved)
    {
        // 旧作按随包开放次序（如 V、F91、NT），不能由作品编号或用户拖动后的顺序推断。
        // 目录热更新时，新作品和旧作追加的 HARD 可能还没有写入随包列表。
        var catalog = MainCatalog().ToArray();
        var releaseOrder = BundledNewestFirst.SelectMany(w =>
                w.HardStages.OrderDescending().Select(stage => (w.WorkId, stage)))
            .Select((key, rank) => (key, rank)).ToDictionary(x => x.key, x => x.rank);
        // 新关统一排在已知关卡前，稳定排序保留目录倒序和同作大号优先的次序。
        var targets = catalog.Reverse().SelectMany(w =>
                Enumerable.Range(1, w.Count).Reverse().Select(stage => (w.Id, Stage: stage)))
            .OrderBy(x => releaseOrder.GetValueOrDefault(x, -1))
            .Take(10).GroupBy(x => x.Id).ToArray();

        // 从主线重新生成，旧方案曾勾选的历史关卡、EX 和已滚出十关的 HARD 均不进入队列。
        saved.Works = [
            .. targets.Select(group => new ApConsumptionProfileWork
            {
                WorkId = group.Key,
                HardStages = group.Select(x => x.Stage).Order().ToList()
            }),
            .. catalog.Select(w => w.Id).Except(targets.Select(group => group.Key))
                .Select(id => new ApConsumptionProfileWork { WorkId = id })
        ];
    }

    private bool ApplyAutomaticPreset(ApConsumptionProfile profile)
    {
        if (profile.Name == NewestFirstName) UpgradeNewestFirst(profile);
        else if (string.Equals(profile.Name, Budget300Name, StringComparison.OrdinalIgnoreCase)) RefreshBudget300(profile);
        else return false;
        return true;
    }

    /// <summary>两个自动方案跟随主线目录，其余预设只替换完全匹配的旧内置方案。</summary>
    private void UpgradeMainPresets(ApConsumptionProfilesData data, string? onlyName)
    {
        foreach (var saved in data.Profiles)
        {
            if (string.IsNullOrEmpty(saved.Name) ||
                (onlyName is not null && !string.Equals(saved.Name, onlyName, StringComparison.OrdinalIgnoreCase)) ||
                saved.Works is null || saved.Works.Any(w => w is null || w.HardStages is null) ||
                data.Profiles.Count(p => string.Equals(p.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) != 1)
                continue;
            if (ApplyAutomaticPreset(saved)) continue;
            if (!OriginalMainPresets.TryGetValue(saved.Name, out var original) ||
                saved.Works.Count is not (19 or 20) || saved.Works.Any(w => w.IsHistory || w.Expert))
                continue;
            var snapshot = string.Join(" ", saved.Works.Select(w => w.HardStages.Count == 0
                ? w.WorkId.ToString() : $"{w.WorkId}:{string.Join(",", w.HardStages)}"));
            if (snapshot != original || BundledPresets.FirstOrDefault(p => p.Name == saved.Name) is not { } preset)
                continue;
            saved.Works = preset.Works.Select(w => new ApConsumptionProfileWork
            {
                WorkId = w.WorkId,
                HardStages = [.. w.HardStages]
            }).ToList();
        }
    }

    /// <summary>加载时只在内存中更新预设，落盘时只处理用户当前操作的方案。</summary>
    private ApConsumptionProfilesData WithPresets(ApConsumptionProfilesData data, string? onlyName = null)
    {
        UpgradeMainPresets(data, onlyName);
        if (onlyName is not null && onlyName != HistoryPresetName) return data;
        if (data.HistoryPresetRemoved || HistoryWorks.Count == 0 || Find(data, HistoryPresetName) is not null)
            return data;

        var works = HistoryWorks.Where(work => work.HardCount is >= 1 and <= 5)
            .Select(work => new ApConsumptionProfileWork
            {
                HistoryWorkId = work.Id,
                HardStages = Enumerable.Range(1, work.HardCount).ToList()
            }).ToList();
        if (works.Count == 0) return data;
        // 旧文件可能引用一个已不存在的同名方案，不能因此自动启用新预设。
        if (data.LastSelectedProfile == HistoryPresetName) data.LastSelectedProfile = string.Empty;
        data.Profiles.Add(new ApConsumptionProfile { Name = HistoryPresetName, Works = works });
        return data;
    }

    /// <summary>加载方案和可用的历史预设，损坏的文件仍保留原有回退行为。</summary>
    public ApConsumptionProfilesData Load(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return WithPresets(new());
            }

            string json;
            using (var file = new SharedConfigFile(path)) json = file.Read();
            var data = JsonSerializer.Deserialize<ApConsumptionProfilesData>(json);
            return data is null ? new() : WithPresets(data);
        }
        catch (Exception ex)
        {
            _log.Warn($"读取 AP 消耗配置失败，使用空方案列表: {ex.Message}");
            return new ApConsumptionProfilesData();
        }
    }

    /// <summary>按名称覆盖或追加方案，并将其设为最后选择项。</summary>
    public void Upsert(ApConsumptionProfilesData data, ApConsumptionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(profile);
        // 覆盖保存时传进来的是编辑区刚生成的新对象，落盘前和重新加载时使用同一顺序。
        ApplyAutomaticPreset(profile);
        var index = data.Profiles.FindIndex(item =>
            string.Equals(item.Name, profile.Name, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            data.Profiles[index] = profile;
        }
        else
        {
            data.Profiles.Add(profile);
        }

        data.LastSelectedProfile = profile.Name;
    }

    /// <summary>文件锁内重新核对所操作的预设，避免覆盖其他窗口已保存的更改或恢复已删除的方案。</summary>
    internal ApConsumptionProfilesData EditProfile(string path, string name, Action<ApConsumptionProfilesData> change)
    {
        var result = Edit(path, data =>
        {
            WithPresets(data, name);
            change(data);
            if (name == HistoryPresetName) data.HistoryPresetRemoved = Find(data, name) is null;
        });
        return WithPresets(result);
    }

    // 操作以方案名称为单位，在文件锁内读取最新列表。切换选中项不会改写方案内容。
    internal ApConsumptionProfilesData Edit(string path, Action<ApConsumptionProfilesData> change)
    {
        using var file = new SharedConfigFile(path);
        var data = file.Exists ? JsonSerializer.Deserialize<ApConsumptionProfilesData>(file.Read())
            ?? throw new InvalidDataException("AP 配置为空。") : new ApConsumptionProfilesData();
        change(data);
        file.Write(JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        return data;
    }

    internal static ApConsumptionProfile? Find(ApConsumptionProfilesData data, string name)
        => data.Profiles.FirstOrDefault(profile => string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase));

    internal static void CheckProfile(ApConsumptionProfile? original, ApConsumptionProfile? current)
    {
        if (JsonSerializer.Serialize(original) != JsonSerializer.Serialize(current))
            throw new IOException(GGEA.App.Localization.L.Text("此设置已被其他窗口修改，请重新打开后再保存。"));
    }

    /// <summary>以缩进 JSON 保存全部方案，目录不存在时自动创建。</summary>
    public void Save(ApConsumptionProfilesData data, string path)
    {
        UpgradeMainPresets(data, Budget300Name);
        var options = new JsonSerializerOptions { WriteIndented = true };
        using var file = new SharedConfigFile(path);
        file.Write(JsonSerializer.Serialize(data, options));
        _log.Info($"AP 消耗配置已保存: {path}");
    }
}
