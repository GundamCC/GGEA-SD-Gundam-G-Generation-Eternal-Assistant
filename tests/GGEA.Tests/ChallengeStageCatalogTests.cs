using System.IO;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed class ChallengeStageCatalogTests
{
    private static IReadOnlyList<HardStageEntry> LoadMain() =>
        new HardStagesService(new TestLog()).Load(ConfigService.ResolvePath("resources/hard_stages.json")).HardStages;

    [Fact]
    public void CatalogCoversAllChallengeNodesWithoutChangingMainStages()
    {
        var main = LoadMain();
        var catalog = ChallengeStageCatalog.Load();
        var works = catalog.CreateWorks(main);
        Assert.Equal(new[] { (1, 13, 3), (2, 15, 3), (13, 17, 3), (10, 16, 3), (3, 18, 3), (16, 23, 5), (4, 5, 3) },
            works.Select(w => (w.Id, w.NormalCount, w.HardCount)));
        var positions = catalog.CreatePositions();
        Assert.Equal(works.Select(w => w.Id), positions.Positions.Select(p => p.Id));
        // 挑战地图只排列已开放的作品，00 的 Logo 另有横向偏移，不能沿用普通主线的列号和偏移。
        Assert.Contains(positions.Positions, p => p is { Id: 16, CanvasX: 3532, CanvasY: 833 });
        Assert.Contains(positions.Positions, p => p is { Id: 4, CanvasX: 3907, CanvasY: 533 });
        Assert.Equal(24, main.Single(w => w.Id == 16).NormalCount);
        Assert.All(main, w => Assert.Null(w.Hard1AfterNormal));
        foreach (var work in works)
        {
            var source = main.Single(w => w.Id == work.Id);
            Assert.NotSame(source, work);
            Assert.Equal(source.Screenshot, work.Screenshot);
            var indices = new List<int>();
            for (int n = 1; n <= work.NormalCount; n++)
                indices.Add(Position(work, n == work.NormalCount ? WorkStageKind.Boss : WorkStageKind.Normal, n).OverallIndex);
            for (int n = 1; n <= work.HardCount; n++)
                indices.Add(Position(work, WorkStageKind.Hard, n).OverallIndex);
            Assert.Equal(Enumerable.Range(1, work.NormalCount + work.HardCount), indices.Order());
            Assert.Equal(indices.Count, indices[^1]);
        }
        Assert.Throws<InvalidDataException>(() => catalog.CreateWorks(main.Where(w => w.Id != 1).ToArray()));
    }

    [Fact]
    public async Task EarlyHardOneCanAdvanceToNormalEleven()
    {
        var work = ChallengeStageCatalog.Load().CreateWorks(LoadMain()).Single(w => w.Id == 16);
        var first = Position(work, WorkStageKind.Hard, 1);
        var next = Position(work, WorkStageKind.Normal, 11);
        Assert.Equal(11, first.OverallIndex);
        Assert.Equal(12, next.OverallIndex);
        var runner = new AutoProgressRunner(
            (_, _) => Task.FromResult(new StageNodeRecognition(400, 800, first.Kind, 1, WorkStageNodeState.Cleared, first, "HARD 1")),
            (_, _) => Task.FromResult(new StageNodeRecognition(600, 800, next.Kind, 11, WorkStageNodeState.Incomplete, next, "NORMAL 11")),
            (node, _) =>
            {
                Assert.Equal(next, node.Position);
                return Task.FromResult(new AutoProgressBattleResult(false, "已进入 NORMAL 11"));
            });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        Assert.Equal("已进入 NORMAL 11", (await runner.RunAsync([work], _ => { }, timeout.Token)).Message);
    }

    [Fact]
    public void RejectsMalformedMapsInsteadOfFallingBackToMain()
    {
        const string item = """{"id":1,"normalCount":13,"hardCount":3,"canvasX":782,"canvasY":533}""";
        foreach (var stages in new[] { "", item + "," + item, item.Replace("533", "1080"), item.Replace("13", "0"),
                     item.Replace("782", "-1"), item.Replace("}", ""","hard1AfterNormal":13}""") })
            Assert.Throws<InvalidDataException>(() => ChallengeStageCatalog.Parse("""{"stages":[""" + stages + "]}"));
    }

    private static WorkStagePosition Position(HardStageEntry work, WorkStageKind kind, int number)
    {
        Assert.True(WorkStageSequencePlanner.TryGetPosition(work, kind, number, out var result));
        return Assert.IsType<WorkStagePosition>(result);
    }
}
