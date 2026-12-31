using System.IO;
using System.Text.Json;
using GGEA.App.Config;
using GGEA.App.Tasks;

namespace GGEA.Tests;

/// <summary>随包主线预设、保留用户文件的升级和关卡提示应使用同一份掉落数据。</summary>
public sealed class ApMainPresetTests : IDisposable
{
    private const string Special = "武装强化零件[特殊射击]";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ggea-ap-main-");
    private readonly ApConsumptionProfileService _service = new(new TestLog());
    private string FilePath => Path.Combine(_directory.FullName, "plans.json");
    private static ApConsumptionProfilesData Read(string path) =>
        JsonSerializer.Deserialize<ApConsumptionProfilesData>(File.ReadAllText(path))!;
    private static ApConsumptionProfilesData Bundled() =>
        Read(Path.Combine(AppContext.BaseDirectory, "config", "ap_consumption_profiles.json"));

    [Fact]
    public void BundledPlans_AndCellHints_CoverEveryHardDropExactlyOnceWithoutExpert()
    {
        // 按作品 ID 和 HARD 编号记录每关掉落，数字对应下列七类零件的一基下标。
        string[] parts = ["物理格斗", "光束格斗", "特殊格斗", "物理射击", "光束射击", "特殊射击", "觉醒"];
        string[] expected = ["145", "457", "275", "736", "3636", "5", "515", "36", "327", "412", "424",
            "6676", "365", "2", "252", "42517", "6565", "14141", "541", "343", "6565"];
        var data = Bundled();
        Assert.Equal("UC", data.LastSelectedProfile);
        Assert.All(data.Profiles.SelectMany(p => p.Works), w => Assert.False(w.Expert));
        var catalog = new HardStagesService(new TestLog()).Load(
            Path.Combine(AppContext.BaseDirectory, "resources", "common", "hard_stages.json")).HardStages;
        Assert.Equal(expected.Select(row => row.Length), catalog.OrderBy(w => w.Id).Select(w => w.HardCount));
        foreach (var plan in data.Profiles.Where(p => p.Name != "历史关卡"))
        {
            Assert.Equal(Enumerable.Range(1, expected.Length), plan.Works.Select(w => w.WorkId).Order());
            Assert.All(plan.Works, w => Assert.False(w.Expert || w.IsHistory));
        }
        var plans = data.Profiles.Where(p => p.Name.StartsWith("武装强化零件[", StringComparison.Ordinal)).ToArray();
        Assert.Equal(parts.Length, plans.Length);
        var drops = plans.SelectMany(p => p.Works.SelectMany(w => w.HardStages.Select(h => (w.WorkId, h, p.Name))))
            .ToDictionary(r => (r.WorkId, r.h), r => r.Name);
        Assert.Equal(66, drops.Count);
        foreach (var work in catalog)
        {
            for (var stage = 1; stage <= work.HardCount; stage++)
            {
                var part = parts[expected[work.Id - 1][stage - 1] - '1'];
                Assert.Equal($"武装强化零件[{part}]", drops[(work.Id, stage)]);
                Assert.Equal(part, ApConsumptionProfileService.HardPartName(work.Id, stage));
            }
        }
        Assert.Null(ApConsumptionProfileService.HardPartName(21, 5));
        int Count(string name) => data.Profiles.Single(p => p.Name == name).Works.Sum(w => w.HardStages.Count);
        Assert.Equal(66, Count("作品倒序"));
        Assert.Equal(29, Count("UC"));
        Assert.Equal(37, Count("独立世界"));
        Assert.Equal(10, Count("300AP方案"));
        Assert.Equal(20, Count("现有ult"));
    }

    [Fact]
    public void Budget300_UpgradesThePreviousTenToLatestHardStagesWithoutExpert()
    {
        const string name = "300AP方案";
        var data = Bundled();
        var plan = data.Profiles.Single(p => p.Name == name);
        var expected = new[] { (21, 4), (21, 3), (21, 2), (21, 1), (20, 3), (20, 2), (20, 1), (7, 3), (7, 2), (7, 1) };
        void CheckTargets(ApConsumptionProfile profile)
        {
            var rows = new HardStagesService(new TestLog()).Load(
                Path.Combine(AppContext.BaseDirectory, "resources", "common", "hard_stages.json")).HardStages
                .Select(w => new ApConsumptionWorkItem { WorkId = w.Id, HardCount = w.HardCount, HasExpert = w.HasExpert }).ToList();
            ApConsumptionPlanner.ApplyProfile(profile, rows);
            var queue = ApConsumptionPlanner.BuildExecutionPlan(rows);
            Assert.Equal(expected, queue.SelectMany(w => w.SelectedStages.OrderDescending().Select(s => (w.WorkId, s))));
            Assert.All(queue, w => Assert.False(w.Expert));
        }
        CheckTargets(plan);
        // 上一版在 V 和 F91 之后还选择了 NT 两关、闪光的哈萨维一关、AGE 一关。
        plan.Works.RemoveAll(w => w.WorkId == 21);
        plan.Works.Single(w => w.WorkId == 8).HardStages = [1, 2];
        plan.Works.Single(w => w.WorkId == 6).HardStages = [1];
        plan.Works.Single(w => w.WorkId == 17).HardStages = [1];
        _service.Save(data, FilePath);
        CheckTargets(_service.Load(FilePath).Profiles.Single(p => p.Name == name));
        plan.Works.Single(w => w.WorkId == 17).HardStages = [2];
        _service.Save(data, FilePath);
        var custom = _service.Load(FilePath).Profiles.Single(p => p.Name == name);
        Assert.Equal(JsonSerializer.Serialize(plan), JsonSerializer.Serialize(custom));
    }

    // 上一版的两个实际预设，分别包含 19、20 个作品。保留其他方案已被用户删除的状态。
    private void WritePreviousPlans()
    {
        var data = Bundled();
        data.Profiles.RemoveAll(p => p.Name != Special && p.Name != "UC");
        var special = data.Profiles.Single(p => p.Name == Special);
        special.Works.RemoveAll(w => w.WorkId >= 20);
        special.Works.Single(w => w.WorkId == 12).HardStages = [2, 4];
        data.Profiles.Single(p => p.Name == "UC").Works.RemoveAll(w => w.WorkId == 21);
        _service.Save(data, FilePath);
    }

    [Fact]
    public void Upgrade_OnlyWritesTheEditedPreset_AndDoesNotRestoreDeletedPlans()
    {
        WritePreviousPlans();
        var original = File.ReadAllText(FilePath);
        var loaded = _service.Load(FilePath);
        Assert.Equal(original, File.ReadAllText(FilePath));
        Assert.Equal("UC", loaded.LastSelectedProfile);
        Assert.Equal(2, loaded.Profiles.Count);
        var bundled = Bundled();
        foreach (var plan in loaded.Profiles)
            Assert.Equal(JsonSerializer.Serialize(bundled.Profiles.Single(p => p.Name == plan.Name)), JsonSerializer.Serialize(plan));
        var before = loaded.Profiles.Single(p => p.Name == Special);
        _service.EditProfile(FilePath, Special, data =>
        {
            ApConsumptionProfileService.CheckProfile(before, ApConsumptionProfileService.Find(data, Special));
            data.LastSelectedProfile = Special;
        });
        var disk = Read(FilePath);
        Assert.Equal(Special, disk.LastSelectedProfile);
        Assert.Equal(20, disk.Profiles.Single(p => p.Name == "UC").Works.Count);
        Assert.Equal(21, disk.Profiles.Single(p => p.Name == Special).Works.Count);
        Assert.DoesNotContain("\"expert\"", File.ReadAllText(FilePath));
        _service.EditProfile(FilePath, Special, data => data.Profiles.RemoveAll(p => p.Name == Special));
        Assert.Equal("UC", Assert.Single(_service.Load(FilePath).Profiles).Name);
    }

    [Fact]
    public void Upgrade_PreservesCustomOrderSelectionAndExpert_AndDetectsConcurrentEdits()
    {
        WritePreviousPlans();
        var previous = ApConsumptionProfileService.Find(_service.Load(FilePath), Special);
        var edited = Read(FilePath);
        var special = edited.Profiles.Single(p => p.Name == Special);
        special.Works.Reverse();
        edited.Profiles.Single(p => p.Name == "UC").Works[0].HardStages.Remove(1);
        _service.Save(edited, FilePath);
        Assert.Equal(JsonSerializer.Serialize(edited), JsonSerializer.Serialize(_service.Load(FilePath)));
        Assert.Throws<IOException>(() => _service.EditProfile(FilePath, Special, latest =>
            ApConsumptionProfileService.CheckProfile(previous, ApConsumptionProfileService.Find(latest, Special))));
        special.Works.Add(new() { WorkId = 21, Expert = true });
        _service.Save(edited, FilePath);
        Assert.Equal(JsonSerializer.Serialize(edited), JsonSerializer.Serialize(_service.Load(FilePath)));
        Assert.Contains("\"expert\": true", File.ReadAllText(FilePath));
        Assert.Equal("特殊射击", ApConsumptionProfileService.HardPartName(21, 1));
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
