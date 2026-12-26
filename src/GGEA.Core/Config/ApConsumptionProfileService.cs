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
}

/// <summary>读取、更新和保存 AP 消耗命名配置。</summary>
public sealed class ApConsumptionProfileService
{
    internal const string HistoryPresetName = "历史关卡";
    internal IReadOnlyList<HardStageEntry> HistoryWorks { private get; set; } = [];
    private readonly IGgeaLog _log;

    public ApConsumptionProfileService(IGgeaLog log)
    {
        _log = log;
    }

    /// <summary>在线更新会保留用户方案文件，旧配置只在内存中补齐预设，不改变当前选择。</summary>
    private ApConsumptionProfilesData WithHistoryPreset(ApConsumptionProfilesData data)
    {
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
                return WithHistoryPreset(new());
            }

            string json;
            using (var file = new SharedConfigFile(path)) json = file.Read();
            var data = JsonSerializer.Deserialize<ApConsumptionProfilesData>(json);
            return data is null ? new() : WithHistoryPreset(data);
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

    /// <summary>只有用户操作历史预设本身时才落盘。文件锁内重新检查同名方案和删除记录。</summary>
    internal ApConsumptionProfilesData EditProfile(string path, string name, Action<ApConsumptionProfilesData> change)
    {
        var result = Edit(path, data =>
        {
            if (name == HistoryPresetName) WithHistoryPreset(data);
            change(data);
            if (name == HistoryPresetName) data.HistoryPresetRemoved = Find(data, name) is null;
        });
        return WithHistoryPreset(result);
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
        var options = new JsonSerializerOptions { WriteIndented = true };
        using var file = new SharedConfigFile(path);
        file.Write(JsonSerializer.Serialize(data, options));
        _log.Info($"AP 消耗配置已保存: {path}");
    }
}
