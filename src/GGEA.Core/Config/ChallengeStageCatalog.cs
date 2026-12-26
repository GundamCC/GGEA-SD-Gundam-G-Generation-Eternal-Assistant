using System.IO;
using System.Text.Json;
using GGEA.App.Localization;

namespace GGEA.App.Config;

/// <summary>主线挑战的作品顺序、关数和地图位置。仅名称与 Logo 按 ID 复用普通主线。</summary>
public sealed class ChallengeStageCatalog
{
    private sealed record Entry(int Id, int NormalCount, int HardCount, int CanvasX, int CanvasY, int? Hard1AfterNormal);
    private sealed record Catalog(Entry[] Stages);
    private readonly Entry[] _stages;

    private ChallengeStageCatalog(Entry[] stages) => _stages = stages;

    public static ChallengeStageCatalog Load() =>
        Parse(File.ReadAllText(ConfigService.ResolvePath("resources/challenge_stages.json")));

    // 缺失作品会影响相邻 Logo 的竞争判断，不能跳过坏条目继续导航。
    internal static ChallengeStageCatalog Parse(string json)
    {
        var stages = JsonSerializer.Deserialize<Catalog>(json, new JsonSerializerOptions
            { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })?.Stages;
        if (stages is not { Length: > 0 } || stages.Any(s => s is null || s.Id <= 0 ||
                s.NormalCount <= 0 || s.HardCount is < 1 or > 5 || s.CanvasX <= 0 || s.CanvasY is <= 0 or >= 1080 ||
                s.Hard1AfterNormal is int n && (n < 1 || n >= s.NormalCount || s.HardCount < 2)) ||
            stages.Select(s => s.Id).Distinct().Count() != stages.Length ||
            stages.Select(s => (s.CanvasX, s.CanvasY)).Distinct().Count() != stages.Length)
            throw new InvalidDataException(L.Text("主线挑战配置含无效或重复的作品、关数或地图位置。"));
        return new(stages);
    }

    public IReadOnlyList<HardStageEntry> CreateWorks(IReadOnlyList<HardStageEntry> main)
    {
        var byId = main.ToDictionary(work => work.Id);
        return _stages.Select(stage =>
        {
            if (!byId.TryGetValue(stage.Id, out var work) || string.IsNullOrWhiteSpace(work.Work) ||
                string.IsNullOrWhiteSpace(work.Screenshot))
                throw new InvalidDataException(L.Format($"主线挑战缺少作品 {stage.Id} 的名称或 Logo。"));
            return new HardStageEntry
            {
                Id = stage.Id, Work = work.Work, Screenshot = work.Screenshot,
                NormalCount = stage.NormalCount, HardCount = stage.HardCount, Hard1AfterNormal = stage.Hard1AfterNormal
            };
        }).ToArray();
    }

    internal StageWorkPositionsData CreatePositions() => new()
    {
        Positions = _stages.Select(s => new StageWorkPosition
            { Id = s.Id, CanvasX = s.CanvasX, CanvasY = s.CanvasY }).ToList()
    };
}
