using System.IO;
using GGEA.App.Automation;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

/// <summary>以实机裁剪的相邻机体提供位移参照；只有最终授权的画面和坐标能传回委托。</summary>
public sealed class RoadmapLandingTests
{
    private static readonly string Template = Path.Combine(AppContext.BaseDirectory,
        "resources/common/templates/develop/dev_unit/ogk_g0070u00100.png");

    private static byte[] Frame(int anchorY, int? targetX = null, int width = 1920, int height = 1080)
    {
        using var screen = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(20));
        void Place(string file, int x, int y)
        {
            using var crop = Cv2.ImRead(Path.Combine(AppContext.BaseDirectory, "Fixtures/Roadmap", file));
            using var at = screen[new Rect(x, y, crop.Width, crop.Height)];
            crop.CopyTo(at);
        }
        Place("before.png", 1100, anchorY);
        if (targetX is int x) Place("mumu_small.png", x, 360);
        return ResolutionReplay.Png(screen.ToBytes(".png"), width, height);
    }

    private static async Task CheckLandingAsync(byte[] entry, params byte[][] afterDrag)
    {
        var adb = new FakeAdbService(entry);
        var frames = new Queue<byte[]>(afterDrag);
        adb.ScreenshotProvider = () => adb.Swipes.Count == 0 ? entry : frames.Dequeue();
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        var saved = new List<byte[]>();
        var actual = await new DevelopService(auto, log, fixedUnitScales: true)
            .FindOnRoadmapCoreAsync("replay", Template, "", 1, 100, .86, "", .84, default,
                preferLeftEdge: false, requestMap: null, onMatchedFrame: saved.Add, settleDraggedSelection: true);
        Assert.Single(adb.Swipes);
        Assert.Empty(adb.Taps);
        Assert.Empty(frames);
        Assert.Equal(afterDrag[^1], Assert.Single(saved));
        var expected = new RoadmapUnitRecognizer().Match(afterDrag[^1], new RoadmapUnitTemplate(File.ReadAllBytes(Template)),
            .86, new Roi(360, 240, 1520, 700), fixedScales: true);
        Assert.NotNull(expected);
        Assert.NotNull(actual);
        Assert.Equal(expected.Region, actual.Region);
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task IntermittentHitOnStationaryCanvasUsesLatestCoordinates(int width, int height)
    {
        byte[] At(int? x) => Frame(420, x, width, height);
        // 命中、漏识、再命中。4px 偏差留在既有容差内，不能回传第一帧的落点。
        await CheckLandingAsync(Frame(260, null, width, height), At(620), At(null), At(624));
    }

    [Fact]
    public async Task OnlyVisibleOnceAfterStationaryPostDragFrameIsEnough() =>
        await CheckLandingAsync(Frame(260), Frame(420), Frame(420, 620));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MotionOrChangedPositionAcrossMissRequiresNewLanding(bool canvasMoved)
    {
        // 参照滑动时，即使同一位置出现机体也不能点。参照静止但目标换了位置同样重新测距。
        var final = Frame(500, 810);
        await CheckLandingAsync(Frame(260), Frame(340, canvasMoved ? 620 : 520),
            Frame(canvasMoved ? 340 : 500), Frame(500, 620), final, final);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LostOrAbsentTargetNeverAuthorizesAnOldFrame(bool transient)
    {
        using var stop = new CancellationTokenSource();
        var entry = Frame(260);
        var missing = Frame(420);
        var first = transient ? Frame(420, 620) : missing;
        int reads = 0;
        var adb = new FakeAdbService(entry);
        adb.ScreenshotProvider = () =>
        {
            if (adb.Swipes.Count == 0) return entry;
            if (++reads > 3) stop.Cancel();
            return reads == 1 ? first : missing;
        };
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        var saved = new List<byte[]>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DevelopService(auto, log, fixedUnitScales: true)
                .FindOnRoadmapCoreAsync("replay", Template, "", 3, 100, .86, "", .84, stop.Token,
                    preferLeftEdge: false, requestMap: null, onMatchedFrame: saved.Add, settleDraggedSelection: true));
        Assert.Empty(adb.Taps);
        Assert.Empty(saved);
    }
}
