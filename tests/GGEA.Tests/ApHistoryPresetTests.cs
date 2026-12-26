using System.IO;
using System.Text.Json;
using GGEA.App.Config;

namespace GGEA.Tests;

/// <summary>完整包与保留用户配置的升级安装都能选择同一份历史 HARD 方案。</summary>
public sealed class ApHistoryPresetTests : IDisposable
{
    private const string Name = "历史关卡";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ggea-ap-history-preset-");
    private string FilePath => Path.Combine(_directory.FullName, "plans.json");
    private readonly ApConsumptionProfileService _service = new(new TestLog())
    {
        HistoryWorks = [new() { Id = 7, HardCount = 3 }, new() { Id = 2, HardCount = 0 }, new() { Id = 4, HardCount = 1 }]
    };

    [Fact]
    public void BundledPlan_AndUpgrade_ContainOnlyHistoryHardStagesInCatalogOrder()
    {
        // 直接读取随包文件，不能让运行时补齐行为掩盖打包遗漏。
        var bundled = new ApConsumptionProfileService(new TestLog()).Load(
            Path.Combine(AppContext.BaseDirectory, "config", "ap_consumption_profiles.json"));
        var preset = Assert.Single(bundled.Profiles, p => p.Name == Name);
        Assert.Equal("UC", bundled.LastSelectedProfile);
        var catalog = HistoryStageCatalog.Load(
            Path.Combine(AppContext.BaseDirectory, "resources", "common", "history_stages.json"));
        var expected = catalog.Works.Where(work => work.HardCount > 0).ToArray();
        Assert.Equal(expected.Select(w => w.Id), preset.Works.Select(w => w.CatalogId));
        foreach (var (work, saved) in expected.Zip(preset.Works))
        {
            Assert.Equal(0, saved.WorkId);
            Assert.Equal(work.Id, saved.HistoryWorkId);
            Assert.Equal(Enumerable.Range(1, work.HardCount), saved.HardStages);
        }
        _service.HistoryWorks = catalog.Works;
        var fromUpgrade = Assert.Single(_service.Load(FilePath).Profiles);
        Assert.Equal(JsonSerializer.Serialize(preset), JsonSerializer.Serialize(fromUpgrade));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void Upgrade_OnlyPersistsWhenSelected_AndKeepsOtherPlans()
    {
        const string original = """{"lastSelectedProfile":"A","profiles":[{"name":"A","works":[{"workId":7,"hardStages":[2]}]}]}""";
        File.WriteAllText(FilePath, original);
        var data = _service.Load(FilePath);
        Assert.Equal(original, File.ReadAllText(FilePath));
        Assert.Equal("A", data.LastSelectedProfile);
        var preset = Assert.Single(data.Profiles, p => p.Name == Name);
        Assert.Equal(new[] { 7, 4 }, preset.Works.Select(w => w.CatalogId));
        Assert.Equal(new[] { 1, 2, 3 }, preset.Works[0].HardStages);
        Assert.Equal(new[] { 1 }, preset.Works[1].HardStages);

        var other = _service.EditProfile(FilePath, "B", saved => _service.Upsert(saved, new() { Name = "B" }));
        Assert.Equal(3, other.Profiles.Count);
        var disk = new ApConsumptionProfileService(new TestLog());
        Assert.Equal(new[] { "A", "B" }, disk.Load(FilePath).Profiles.Select(p => p.Name));
        _service.EditProfile(FilePath, Name, saved =>
        {
            ApConsumptionProfileService.CheckProfile(preset, ApConsumptionProfileService.Find(saved, Name));
            saved.LastSelectedProfile = Name;
        });
        var restored = disk.Load(FilePath);
        Assert.Equal(Name, restored.LastSelectedProfile);
        Assert.Equal(new[] { "A", "B", Name }, restored.Profiles.Select(p => p.Name));
        Assert.Equal(7, Assert.Single(restored.Profiles[0].Works).WorkId);
        Assert.Equal(3, _service.Load(FilePath).Profiles.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeletingPresetOrOlderSameNamePlan_DoesNotRecreateItOnReload(bool custom)
    {
        if (custom)
            File.WriteAllText(FilePath, """{"profiles":[{"name":"历史关卡","works":[{"workId":1,"hardStages":[2]}]}]}""");
        var before = Assert.Single(_service.Load(FilePath).Profiles);
        Assert.Equal(!custom, before.Works[0].IsHistory);
        _service.EditProfile(FilePath, Name, saved => saved.Profiles.RemoveAll(p => p.Name == Name));
        Assert.Empty(_service.Load(FilePath).Profiles);
        // 另一个窗口仍拿着删除前的快照，不能静默恢复。
        Assert.Throws<IOException>(() => _service.EditProfile(FilePath, Name, saved =>
            ApConsumptionProfileService.CheckProfile(before, ApConsumptionProfileService.Find(saved, Name))));
        Assert.Empty(_service.Load(FilePath).Profiles);
        _service.EditProfile(FilePath, Name, saved => _service.Upsert(saved, new() { Name = Name }));
        Assert.Empty(Assert.Single(_service.Load(FilePath).Profiles).Works);
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
