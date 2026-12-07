using System.IO;
using System.Text.Json;

namespace GGEA.App.Config;

/// <summary>活动配置没有开放日期，以递增的活动编号确定最新活动。</summary>
internal sealed record LimitedEventDefinition(int Id, string Work, int NormalCount, int SideStories,
    int HardCount, int SpecialHardCount, string Screenshot, string? PosterLogo = null, string? Phase = null, string? DailyRewardSet = null,
    int[]? SpecialHardStages = null, string? SharedEntryLogo = null)
{
    internal static LimitedEventDefinition[] Load()
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(ConfigService.ResolvePath("resources/common/limited_time_event.json")));
        var events = json.RootElement.GetProperty("event").Deserialize<LimitedEventDefinition[]>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (events is null || events.Any(e => e is null || e.Id <= 0 || string.IsNullOrWhiteSpace(e.Work) ||
            string.IsNullOrWhiteSpace(e.Screenshot) || e.Screenshot.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') ||
            (e.PosterLogo is not null && (e.PosterLogo.Length == 0 || e.PosterLogo.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))) ||
            (e.SharedEntryLogo is { } entry && (entry.Length == 0 || entry.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') ||
                e.Phase is null || e.DailyRewardSet is null)) ||
            (e.DailyRewardSet is { } rewards && (rewards.Length == 0 || rewards.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))) ||
            e.Phase is not (null or "first" or "second") || e.NormalCount <= 0 || e.HardCount <= 0 || e.SideStories < 0 || e.SpecialHardCount < 0 ||
            (e.SpecialHardStages is { } stages && (stages.Length != e.SpecialHardCount ||
                stages.Any(n => n < 1 || n > (long)e.HardCount + e.SpecialHardCount) || stages.Distinct().Count() != stages.Length))) ||
            events.Select(e => e.Id).Distinct().Count() != events.Length)
            throw new InvalidDataException("限时活动配置无效。");
        return events.OrderByDescending(e => e.Id).ToArray();
    }

    // 旧目录只记录数量，默认特殊关排在末尾；显式编号则允许特殊关穿插在普通 HARD 之间。
    internal IEnumerable<int> SkippableHardStages() => SpecialHardStages is { } special
        ? Enumerable.Range(1, HardCount + SpecialHardCount).Except(special)
        : Enumerable.Range(1, HardCount);

    internal HardStageEntry CreateWork() => new() { Id = Id, Work = Work, InferFinalBoss = false,
        NormalCount = NormalCount, SideStories = SideStories, HardCount = HardCount + SpecialHardCount };
}
