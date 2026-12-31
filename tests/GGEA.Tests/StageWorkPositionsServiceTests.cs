using System.IO;
using GGEA.App.Config;

namespace GGEA.Tests;

/// <summary>
/// 作品画布位置配置加载测试：正常读取、非法条目过滤、文件缺失回退。
/// </summary>
public class StageWorkPositionsServiceTests
{
    [Fact]
    public void Load_ValidJson_ReadsPositions()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "stage_work_positions.json");
        File.WriteAllText(path, """
        {
          "positions": [
            { "id": 1, "canvasX": 734, "canvasY": 445, "verified": true },
            { "id": 2, "canvasX": 1365, "canvasY": 439 }
          ]
        }
        """);

        var data = new StageWorkPositionsService(new TestLog()).Load(path);

        Assert.Equal(2, data.Positions.Count);
        Assert.Equal(734, data.Positions[0].CanvasX);
        Assert.Equal(445, data.Positions[0].CanvasY);
        Assert.True(data.Positions[0].Verified);
        var found = data.Find(2);
        Assert.NotNull(found);
        Assert.Equal(1365, found!.CanvasX);
        Assert.Null(data.Find(99));
    }

    [Fact]
    public void Load_InvalidPosition_FiltersEntry()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "stage_work_positions.json");
        File.WriteAllText(path, """
        {
          "positions": [
            { "id": 1, "canvasX": 734, "canvasY": 445 },
            { "id": 0, "canvasX": 0, "canvasY": 0 },
            { "id": 3, "canvasX": 0, "canvasY": 445 }
          ]
        }
        """);

        var data = new StageWorkPositionsService(new TestLog()).Load(path);

        Assert.Single(data.Positions);
        Assert.Equal(1, data.Positions[0].Id);
    }

    [Fact]
    public void Load_MissingFile_ReturnsEmpty()
    {
        using var temp = new TempDirectory();
        var data = new StageWorkPositionsService(new TestLog()).Load(Path.Combine(temp.Path, "not-exists.json"));
        Assert.Empty(data.Positions);
    }

    [Fact]
    public void Reconguista_InPlaceUpgradeUsesCalibratedVictoryAsSearchOrigin()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "resources", "common", "stage_work_positions.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string old = """{"positions":[{"id":20,"canvasX":8200,"canvasY":539,"verified":true}]}""";
        File.WriteAllText(path, old);
        var data = new StageWorkPositionsService(new TestLog()).Load(path, new ResourceResolver(temp.Path, "zh-CN"));
        Assert.Equal(2, data.Positions.Count);
        Assert.True(data.Find(20)!.Verified);
        Assert.True(data.Find(21) is { SearchFromId: 20, CanvasX: 8200, CanvasY: 539, Verified: false });
        Assert.Equal(old, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("resources/stage_work_positions.json", false)]
    [InlineData("resources/common/stage_work_positions.json", false)]
    [InlineData("resources/common/stage_work_positions.json", true)]
    public void OlderInstallation_AddsNewWorksWithoutOverwritingCalibrations(string relative, bool inPlace)
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string old = """{"positions":[{"id":1,"canvasX":740,"canvasY":444},{"id":19,"canvasX":3580,"canvasY":832}]}""";
        File.WriteAllText(path, old);
        var resources = new ResourceResolver(temp.Path, "zh-CN", inPlace ? temp.Path : AppContext.BaseDirectory);
        var service = new StageWorkPositionsService(new TestLog());
        var original = service.Load(resources.Resolve("resources/stage_work_positions.json"), resources);
        Assert.Equal(old, File.ReadAllText(path));
        Assert.Null(original.Find(2));
        Assert.Equal(3580, original.Find(19)!.CanvasX);
        Assert.NotNull(original.Find(20));
        var added = Assert.IsType<StageWorkPosition>(original.Find(21));
        Assert.Equal(20, added.SearchFromId);
        Assert.Equal(original.Find(20)!.CanvasX, added.CanvasX);

        // 读取不会改写用户文件。两窗口对新增坐标的同轴冲突仍须拦截。
        Assert.Null(service.Load(path).Find(21));
        StageWorkPositionsData Edit(int x) => new() { Positions = [new() { Id = 21, CanvasX = x, CanvasY = added.CanvasY }] };
        service.SaveEdits(original, Edit(added.CanvasX + 1), path);
        Assert.Throws<IOException>(() => service.SaveEdits(original, Edit(added.CanvasX + 2), path));
        var saved = service.Load(path, resources);
        Assert.Equal(740, saved.Find(1)!.CanvasX);
        Assert.NotNull(saved.Find(20));
        Assert.Equal(added.CanvasX + 1, saved.Find(21)!.CanvasX);
        Assert.Null(saved.Find(21)!.SearchFromId);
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
