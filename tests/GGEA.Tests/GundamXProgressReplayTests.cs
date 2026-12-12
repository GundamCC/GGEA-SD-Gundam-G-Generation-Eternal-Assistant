using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed partial class AutoProgressFlowTests
{
    [Fact]
    public async Task GundamX_ReturnToUnclearedSix_PreparesAndSortiesAgainWithoutCreditingClear()
    {
        using var scene = new Scene();
        var directory = Path.Combine(AppContext.BaseDirectory, "Fixtures/StageNodes");
        var screen = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(directory, "normal6-gundamx-entry.png")));
        var track = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(directory, "normal6-gundamx.png")));
        for (var y = 0; y < track.Height; y++)
            Buffer.BlockCopy(track.Bgra, y * track.Width * 4, screen.Bgra, (400 + y) * 1920 * 4, track.Width * 4);
        var selection = ImageCodec.EncodePng(screen.Bgra, 1920, 1080);
        var preparation = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Sortie/farm-unexpected-preparation-ldplayer.png"));
        var resultPage = scene.Frame(("again", 1200, 920), ("select", 1600, 920));
        var end = scene.Frame(("failed", 100, 20));
        var displayed = selection;
        var entries = 0;
        var sorties = 0;
        var returns = 0;
        scene.Adb.ScreenshotProvider = () => displayed;
        scene.Adb.TapFailure = (x, y) =>
        {
            if (displayed == selection)
            {
                Assert.InRange(x, 1480, 1910);
                Assert.InRange(y, 800, 970);
                entries++;
                displayed = preparation;
            }
            else if (displayed == preparation && x > 1400)
            {
                sorties++;
                displayed = sorties == 1 ? resultPage : end;
            }
            else if (displayed == resultPage)
            {
                Assert.Equal(scene.Center("select", 1600, 920), (x, y));
                returns++;
                displayed = selection;
            }
            return null;
        };

        using var numbers = new OnnxStageNumberRecognizer(TapToNextOcrSamples.SharedOcr);
        using var nodes = new StageNodeRecognizer(scene.Adb, new TemplateMatcher(), scene.Log,
            ConfigService.ResolvePath(new AppConfig().StageNodeTemplateDirectory), (_, _) => Task.CompletedTask, numbers);
        var reader = new StageProgressReader(scene.Automation, nodes, scene.Log, new(), (_, _) => Task.CompletedTask);
        var opens = 0;
        var work = new HardStageEntry { Work = "After War Gundam X", NormalCount = 18, HardCount = 4 };
        var session = new StageProgressSession("test", reader, (_, _) => { opens++; return Task.CompletedTask; },
            (node, _) =>
            {
                Assert.Equal(new WorkStagePosition(WorkStageKind.Normal, 6, 6), node.Position);
                Assert.Equal(WorkStageNodeState.Incomplete, node.State);
                return scene.RunWatchBattle(true, node.Kind);
            });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var result = await session.RunAsync([work], _ => { }, timeout.Token);
        Assert.Equal((1, 2, 2, 1), (opens, entries, sorties, returns));
        Assert.Equal(0, result.CompletedStages);
        Assert.Equal(0, result.CompletedWorks);
        Assert.False(result.Completed);
        Assert.Contains(nameof(SortieFlowResult.FailureDetected), result.Message);
        Assert.Empty(scene.Adb.Swipes);
    }
}
