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
    public void NewestFirst_MovesSavedReconguistaAheadOfCustomOrderAndHistory_OnLoadAndSave()
    {
        const string name = "作品倒序";
        var data = Bundled();
        var plan = data.Profiles.Single(p => p.Name == name);
        var g = plan.Works[0];
        Assert.Equal(21, g.WorkId);
        plan.Works.RemoveAt(0);
        (plan.Works[15], plan.Works[16]) = (plan.Works[16], plan.Works[15]);
        plan.Works.AddRange(Enumerable.Range(1, 10).Select(id => new ApConsumptionProfileWork { HistoryWorkId = id }));
        var tail = JsonSerializer.Serialize(plan.Works);
        plan.Works.Add(g);
        _service.Save(data, FilePath);
        var before = File.ReadAllText(FilePath);
        var loaded = _service.Load(FilePath).Profiles.Single(p => p.Name == name);
        Assert.Equal(before, File.ReadAllText(FilePath));
        Assert.Equal(21, loaded.Works[0].WorkId);
        Assert.Equal(tail, JsonSerializer.Serialize(loaded.Works.Skip(1)));
        Assert.Equal(66, loaded.Works.Sum(w => w.HardStages.Count));
        Assert.All(loaded.Works, w => Assert.False(w.Expert));

        // 另一个方案被选中时不顺带写回；覆盖同名方案时须在文件锁内校正新提交的工作项。
        _service.EditProfile(FilePath, "UC", latest => latest.LastSelectedProfile = "UC");
        Assert.Equal(21, Read(FilePath).Profiles.Single(p => p.Name == name).Works[^1].WorkId);
        g.HardStages = [2, 4];
        _service.EditProfile(FilePath, name, latest =>
        {
            ApConsumptionProfileService.CheckProfile(loaded, ApConsumptionProfileService.Find(latest, name));
            _service.Upsert(latest, plan);
        });
        var stored = Read(FilePath).Profiles.Single(p => p.Name == name);
        Assert.Equal(21, stored.Works[0].WorkId);
        Assert.Equal(new[] { 2, 4 }, stored.Works[0].HardStages);
        Assert.Equal(tail, JsonSerializer.Serialize(stored.Works.Skip(1)));
        Assert.Equal(JsonSerializer.Serialize(stored), JsonSerializer.Serialize(_service.Load(FilePath).Profiles.Single(p => p.Name == name)));
    }

    [Fact]
    public void NewestFirst_AddsNewMainWorksFromCatalog_InReverseReleaseOrder_WithoutExpert()
    {
        const string name = "作品倒序";
        var catalog = new HardStagesService(new TestLog()).Load(
            Path.Combine(AppContext.BaseDirectory, "resources", "common", "hard_stages.json")).HardStages;
        // 一次跨两次更新，按目录追加顺序处理，不按编号排序，也不与同号历史作品混淆。
        catalog.Add(new() { Id = 25, HardCount = 2, HasExpert = true });
        catalog.Add(new() { Id = 22, HardCount = 3, HasExpert = true });
        _service.MainWorks = catalog;
        var data = Bundled();
        var plan = data.Profiles.Single(p => p.Name == name);
        plan.Works.RemoveAll(w => w.WorkId == 21);
        plan.Works.Insert(1, new() { HistoryWorkId = 21, HardStages = [1] });
        var copy = new ApConsumptionProfile { Name = "作品倒序副本", Works = [.. plan.Works] };
        data.Profiles.Add(copy);
        _service.Save(data, FilePath);
        var loaded = _service.Load(FilePath);
        Assert.Equal(JsonSerializer.Serialize(copy), JsonSerializer.Serialize(loaded.Profiles.Single(p => p.Name == copy.Name)));
        var rows = catalog.Select(w => new ApConsumptionWorkItem
            { WorkId = w.Id, HardCount = w.HardCount, HasExpert = w.HasExpert }).ToList();
        rows.Add(new() { IsHistory = true, WorkId = 21, HardCount = 1 });
        ApConsumptionPlanner.ApplyProfile(loaded.Profiles.Single(p => p.Name == name), rows);
        var queue = ApConsumptionPlanner.BuildExecutionPlan(rows);
        Assert.Equal(new[] { 22, 25, 21, 20, 21, 7 }, queue.Take(6).Select(w => w.WorkId));
        Assert.True(queue[4].IsHistory);
        Assert.Equal(new[] { 3, 2, 1, 2, 1, 4, 3, 2, 1 }, queue.Take(3).SelectMany(w => w.SelectedStages.OrderDescending()));
        Assert.All(queue, w => Assert.False(w.Expert));
        _service.EditProfile(FilePath, name, latest => latest.Profiles.RemoveAll(p => p.Name == name));
        Assert.DoesNotContain(_service.Load(FilePath).Profiles, p => p.Name == name);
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
        // 直接写入旧格式，避免当前版本的保存逻辑提前修正旧方案。
        File.WriteAllText(FilePath, JsonSerializer.Serialize(data));
        CheckTargets(_service.Load(FilePath).Profiles.Single(p => p.Name == name));
        plan.Works.Single(w => w.WorkId == 17).HardStages = [2];
        plan.Works.Reverse();
        plan.Works.Add(new() { HistoryWorkId = 21, HardStages = [1, 2] });
        plan.Works.Add(new() { WorkId = 21, HardStages = [2], Expert = true });
        var copy = new ApConsumptionProfile { Name = "300AP方案副本", Works = [.. plan.Works] };
        data.Profiles.Add(copy);
        var original = JsonSerializer.Serialize(data);
        File.WriteAllText(FilePath, original);
        var loaded = _service.Load(FilePath);
        CheckTargets(loaded.Profiles.Single(p => p.Name == name));
        Assert.Equal(original, File.ReadAllText(FilePath));
        Assert.Equal(JsonSerializer.Serialize(copy), JsonSerializer.Serialize(loaded.Profiles.Single(p => p.Name == copy.Name)));

        // 切换同名方案会写回当前十关，不能连带清除副本中的 EX 或历史关卡。
        _service.EditProfile(FilePath, name, latest => latest.LastSelectedProfile = name);
        var saved = Read(FilePath);
        CheckTargets(saved.Profiles.Single(p => p.Name == name));
        Assert.Equal(JsonSerializer.Serialize(copy), JsonSerializer.Serialize(saved.Profiles.Single(p => p.Name == copy.Name)));
        _service.EditProfile(FilePath, name, latest => latest.Profiles.RemoveAll(p => p.Name == name));
        Assert.DoesNotContain(_service.Load(FilePath).Profiles, p => p.Name == name);
    }

    [Fact]
    public void Budget300_NewHardStagesDisplaceOldest_AndPartialWorkStartsWithHighestNumber()
    {
        const string name = "300AP方案";
        var catalog = new HardStagesService(new TestLog()).Load(
            Path.Combine(AppContext.BaseDirectory, "resources", "common", "hard_stages.json")).HardStages;
        _service.MainWorks = catalog;
        var data = Bundled();
        _service.Save(data, FilePath);
        var before = _service.Load(FilePath).Profiles.Single(p => p.Name == name);
        // 新作品两关，旧作品补一关。作品编号不能用作开放时间。
        catalog.Add(new() { Id = 25, HardCount = 2, HasExpert = true });
        catalog.Single(w => w.Id == 1).HardCount = 4;
        var updated = _service.Load(FilePath).Profiles.Single(p => p.Name == name);
        Assert.Empty(updated.Works.Single(w => w.WorkId == 7).HardStages);
        Assert.Equal(new[] { 4 }, updated.Works.Single(w => w.WorkId == 1).HardStages);
        Assert.Equal(new[] { 1, 2, 3 }, before.Works.Single(w => w.WorkId == 7).HardStages);

        // 再加一部，旧方案最后只剩 V 高达的 HARD 3、2。覆盖保存时故意传入乱序和 EX。
        catalog.Add(new() { Id = 22, HardCount = 1, HasExpert = true });
        var input = new ApConsumptionProfile
        {
            Name = name,
            Works = [new() { HistoryWorkId = 22, HardStages = [1] }, new() { WorkId = 21, Expert = true }]
        };
        _service.EditProfile(FilePath, name, latest => _service.Upsert(latest, input));
        var saved = Read(FilePath).Profiles.Single(p => p.Name == name);
        Assert.Equal(JsonSerializer.Serialize(saved), JsonSerializer.Serialize(_service.Load(FilePath).Profiles.Single(p => p.Name == name)));
        Assert.All(saved.Works, w => Assert.False(w.Expert || w.IsHistory));
        var rows = catalog.Select(w => new ApConsumptionWorkItem
            { WorkId = w.Id, HardCount = w.HardCount, HasExpert = w.HasExpert, Expert = w.HasExpert }).ToList();
        rows.Add(new() { IsHistory = true, WorkId = 22, HardCount = 1, Hard1 = true });
        ApConsumptionPlanner.ApplyProfile(saved, rows);
        var chain = new ApConsumptionTaskChain("test", ApConsumptionPlanner.BuildExecutionPlan(rows));
        var actual = new List<(int, int)>();
        while (chain.CurrentItem is { } work)
        {
            Assert.False(work.IsHistory || work.Expert);
            actual.AddRange(work.SelectedStages.OrderDescending().Select(stage => (work.WorkId, stage)));
            chain.MarkCurrentCompleted();
        }
        Assert.Equal(new[] { (22, 1), (25, 2), (25, 1), (1, 4), (21, 4), (21, 3), (21, 2), (21, 1), (20, 3), (20, 2) }, actual);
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
