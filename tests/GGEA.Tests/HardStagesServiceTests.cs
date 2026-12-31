using System.IO;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>
/// Hard 关卡数据加载测试：正常读取、非法条目过滤、文件缺失回退。
/// </summary>
public class HardStagesServiceTests
{
    [Fact]
    public void Load_ValidJson_ReadsEntries()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "hard_stages.json");
        File.WriteAllText(path, """
        {
          "hardStages": [
            { "id": 1, "work": "Mobile Suit Gundam", "normalCount": 14, "sideStories": 2, "hardCount": 3, "screenshot": "mobile_suit_gundam.png" },
            { "work": "Gundam SEED", "hardCount": 5, "screenshot": "seed.png" }
          ]
        }
        """);

        var data = new HardStagesService(new TestLog()).Load(path);

        Assert.Equal(2, data.HardStages.Count);
        Assert.Equal("Mobile Suit Gundam", data.HardStages[0].Work);
        Assert.Equal(3, data.HardStages[0].HardCount);
        Assert.Equal("mobile_suit_gundam.png", data.HardStages[0].Screenshot);
        Assert.Equal(1, data.HardStages[0].Id);
        Assert.Equal(14, data.HardStages[0].NormalCount);
        Assert.Equal(2, data.HardStages[0].SideStories);
    }

    [Fact]
    public void Load_InvalidHardCount_FiltersEntry()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "hard_stages.json");
        File.WriteAllText(path, """
        {
          "hardStages": [
            { "work": "Valid", "hardCount": 2, "screenshot": "valid.png" },
            { "work": "Invalid", "hardCount": 9, "screenshot": "invalid.png" }
          ]
        }
        """);

        var data = new HardStagesService(new TestLog()).Load(path);

        Assert.Single(data.HardStages);
        Assert.Equal("Valid", data.HardStages[0].Work);
    }

    [Fact]
    public void Load_MissingFile_ReturnsEmpty()
    {
        using var temp = new TempDirectory();
        var data = new HardStagesService(new TestLog()).Load(Path.Combine(temp.Path, "not-exists.json"));
        Assert.Empty(data.HardStages);
    }

    /// <summary>发布数据中的作品 ID 必须对应已核对的 Logo，且素材随构建输出分发。</summary>
    [Fact]
    public void Load_BundledCatalog_MapsAllWorksToExistingWebpLogos()
    {
        var resources = Path.Combine(AppContext.BaseDirectory, "resources", "common");
        var data = new HardStagesService(new TestLog()).Load(Path.Combine(resources, "hard_stages.json"));
        // 素材编号不是作品 ID 顺序：Hathaway、F91、Narrative 尤其不能按文件名排序关联。
        string[] seriesByWorkId =
        [
            "0010", "0810", "0950", "1100", "1250", "1500", "1620", "1440", "2000",
            "2100", "2190", "2300", "3000", "3100", "3300", "3700", "4000", "4300", "5010", "1750", "4200",
        ];

        Assert.Equal(seriesByWorkId.Length, data.HardStages.Count);
        var age = Assert.Single(data.HardStages, work => work.Id == 17);
        Assert.Equal((15, 4), (age.NormalCount, age.HardCount));
        Assert.Equal(data.HardStages.Count, data.HardStages.Select(work => work.Id).Distinct().Count());
        Assert.Equal(data.HardStages.Count, data.HardStages.Select(work => work.Screenshot).Distinct().Count());
        for (var index = 0; index < seriesByWorkId.Length; index++)
        {
            var work = Assert.Single(data.HardStages, entry => entry.Id == index + 1);
            Assert.Equal($"logo_l_series_{seriesByWorkId[index]}.webp", work.Screenshot);
            var path = Path.Combine(resources, "templates", "logo", work.Screenshot);
            Assert.True(File.Exists(path), $"作品 {work.Id} 的 Logo 未随构建输出分发: {work.Screenshot}");
            var bytes = File.ReadAllBytes(path);
            Assert.True(bytes.Length >= 12);
            Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
            Assert.Equal("WEBP", System.Text.Encoding.ASCII.GetString(bytes, 8, 4));
        }
    }

    /// <summary>旧方案保持原有 AP 消耗，用户选中新作品后只能略过实际存在的 HARD。</summary>
    [Fact]
    public void Reconguista_LegacyPlanKeepsNewHardStagesUnchecked()
    {
        var works = new HardStagesService(new TestLog()).Load(ConfigService.ResolvePath("resources/hard_stages.json")).HardStages;
        var items = works.Select(w => new ApConsumptionWorkItem { WorkId = w.Id, Work = w.Work, HardCount = w.HardCount }).ToList();
        ApConsumptionPlanner.ApplyProfile(new() { Works = [new() { WorkId = 20, HardStages = [3] }] }, items);
        Assert.Equal(20, Assert.Single(ApConsumptionPlanner.BuildExecutionPlan(items)).WorkId);
        var entry = Assert.Single(items, w => w.WorkId == 21);
        Assert.Equal("Reconguista in G", entry.Work);
        Assert.Equal(4, entry.HardCount);
        Assert.False(entry.HasSelectedStage);
        entry.Hard1 = entry.Hard2 = entry.Hard3 = entry.Hard4 = entry.Hard5 = true;
        var saved = ApConsumptionPlanner.CreateProfile("主线", items);
        Assert.Equal(Enumerable.Range(1, entry.HardCount), Assert.Single(saved.Works, w => w.WorkId == 21).HardStages);
    }

    /// <summary>从普通末关的通关状态继续，只有最后一个 HARD 出现通关标记后才完成作品。</summary>
    [Theory]
    [InlineData(WorkStageKind.Normal)]
    [InlineData(WorkStageKind.Boss)]
    public async Task Reconguista_ProgressesFromBossToFinalHard(WorkStageKind finalNormal)
    {
        var works = new HardStagesService(new TestLog()).Load(ConfigService.ResolvePath("resources/hard_stages.json")).HardStages;
        var work = Assert.Single(works, w => w.Id == 21);
        Assert.True(work.HasExpert);
        Assert.False(work.IncludeExpert);
        Assert.False(work.InferFinalBoss);
        Assert.Equal(16, work.NormalCount);
        Assert.False(WorkStageSequencePlanner.TryGetPosition(work, WorkStageKind.Boss, 15, out _));
        Assert.True(WorkStageSequencePlanner.TryGetPosition(work, WorkStageKind.Expert, 1, out var expert));
        Assert.Equal(21, expert!.OverallIndex);
        Assert.False(WorkStageSequencePlanner.TryGetPosition(work, WorkStageKind.Expert, 2, out _));
        Assert.False(WorkStageSequencePlanner.TryGetPosition(works[0], WorkStageKind.Expert, 1, out _));
        Assert.False(WorkStageSequencePlanner.TryGetPosition(work, WorkStageKind.Hard, 5, out _));
        Assert.False(WorkStageSequencePlanner.TryGetPosition(work, WorkStageKind.Normal, 0, out _));
        Assert.False(WorkStageSequencePlanner.TryGetPosition(work, WorkStageKind.Normal, 17, out _));
        Assert.Contains("HARD 4", new AutoProgressTarget(work, null).Summary);
        Assert.DoesNotContain("EXPERT", new AutoProgressTarget(work, null).Summary);
        Assert.Contains("EXPERT 1", new AutoProgressTarget(work.ForProgress(true), null).Summary);
        StageNodeRecognition Node(WorkStageKind kind, int number, WorkStageNodeState state)
        {
            Assert.True(WorkStageSequencePlanner.TryGetPosition(work, kind, number, out var position));
            return new(400, 800, kind, number, state, position, "主线");
        }
        var stages = new Queue<StageNodeRecognition>(Enumerable.Range(1, work.HardCount)
            .Select(n => Node(WorkStageKind.Hard, n, WorkStageNodeState.Incomplete)));
        stages.Enqueue(Node(WorkStageKind.Hard, work.HardCount, WorkStageNodeState.Completed));
        var runner = new AutoProgressRunner(
            (_, _) => Task.FromResult(Node(finalNormal, 16, WorkStageNodeState.Cleared)),
            (_, _) => Task.FromResult(stages.Dequeue()),
            (node, _) =>
            {
                Assert.Equal(WorkStageKind.Hard, node.Kind);
                return Task.FromResult(new AutoProgressBattleResult(true, "结算"));
            });
        var messages = new List<string>();
        var result = await runner.RunAsync([work], messages.Add, default);
        Assert.True(result.Completed, result.Message);
        Assert.Contains(messages, text => text.Contains("20/20"));
        Assert.Equal(work.HardCount, result.CompletedStages);
        Assert.Empty(stages);
    }

    /// <summary>测试用临时目录，自动清理。</summary>
    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ggea-tests-" + Guid.NewGuid().ToString("N"));

        public TempDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // 清理失败不影响测试结论
            }
        }
    }
}
