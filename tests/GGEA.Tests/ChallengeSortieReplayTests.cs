using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Device;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed partial class AutoProgressFlowTests
{
    private const string SortieRoot = "resources/templates/stage/sortie/";

    private static AutoFormationService ChallengeFormation(Scene scene) =>
        new(scene.Automation, new TemplateMatcher(), scene.Log, AutoFormationTemplates.FromConfig(new AppConfig()) with
        {
            Challenge = true, Sortie = ConfigService.ResolvePath(SortieRoot + "button_sortie.png")
        }, (_, _) => Task.CompletedTask);

    // 本地诊断包不随源码分发。无包时用原按钮和独立的战力区亮块，始终测试真实的提交与恢复链。
    private static byte[] PreparationFrame(string name, int width)
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_CHALLENGE_PREPARATION_ZIP");
        if (!string.IsNullOrWhiteSpace(path))
        {
            using var zip = ZipFile.OpenRead(path);
            using var stream = (zip.GetEntry(name) ?? throw new InvalidDataException(name)).Open();
            using var png = new MemoryStream();
            stream.CopyTo(png);
            return TestImageFactory.ThroughResolution(png.ToArray(), width);
        }
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        TestImageFactory.PasteBlock(pixels, 1920, 60, 25, 1630, 777, 255);
        TestImageFactory.PasteBlock(pixels, 1920, 60, 25, 1720, 841, 255);
        if (name != "after-click.png")
            DismantleEntryTests.Paste(pixels, SortieRoot + "button_sortie.png", 1492, 927);
        DismantleEntryTests.Paste(pixels, SortieRoot + "button_auto-form.png", 1148, 973);
        if (name != "before-click.png") TestImageFactory.PasteBlock(pixels, 1920, 40, 40, 422, 115, 217);
        return TestImageFactory.ThroughResolution(ImageCodec.EncodePng(pixels, 1920, 1080), width);
    }

    /// <summary>ZZ 普通挑战出击后的按压闪光不可点。切页预算后按钮只可用一帧，持续滞留也不再提交。</summary>
    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task ChallengeSortie_OnlyFirstObservationCanRetryAndNeverCreditsPreparation(int width)
    {
        using var scene = new Scene(challenge: true);
        var formation = ChallengeFormation(scene);
        var clock = new ManualProgressTime();
        var entry = scene.Frame(("button_sortie_preparations", 1494, 834));
        var before = PreparationFrame("before-click.png", width);
        var flash = PreparationFrame("after-click.png", width);
        var ready = PreparationFrame("frame.png", width);
        var stuck = PreparationFrame("recovery.png", width);
        var calls = 0;
        var reads = 0;
        var tapFrames = new List<int>();
        scene.Adb.TapFailure = (_, _) => { tapFrames.Add(reads); return null; };
        scene.Adb.ScreenshotProvider = () =>
        {
            if (scene.Adb.Taps.Count == 0) return entry;
            if (calls == 0) return before;
            // 首次识别冷启动可能超过 20 秒。按取帧时刻决定是否放行，不能在耗时计算后点旧帧。
            clock.Advance(width == 1920 ? 38 : 11);
            return ++reads switch { 1 => flash, 2 => ready, _ => stuck };
        };
        var battle = new AutoProgressBattleService(scene.Automation, formation,
            ConfigService.ResolvePath(SortieRoot + "button_sortie_preparations.png"),
            (_, _, _, _, initial, ct) =>
            {
                Assert.Equal(++calls == 1, initial is not null);
                return scene.Run(recoveryTime: clock, confirmPreparation: formation.IsPreparationPageAsync,
                    initialPreparation: initial, ct: ct);
            });
        var result = await battle.RunAsync("test", new(), WorkStageKind.Normal, _ => { }, default);
        Assert.False(result.Completed);
        Assert.Contains("出击准备页", result.Message);
        Assert.DoesNotContain("ProgressResumePreparation", result.Message);
        Assert.Equal(4, calls);
        Assert.Single(scene.Log.Entries, e => e.Message.Contains("补点一次"));
        // 默认策略会检查两支系列部队。出击只有首次和按压光消退后的那一帧，后续观察不重发。
        Assert.Equal(new[] { 0, 0, 0, 0, 2 }, tapFrames);
        Assert.Equal(new[] { scene.Center("button_sortie_preparations", 1494, 834), (145, 445), (145, 680) },
            scene.Adb.Taps.Take(3));
        Assert.All(scene.Adb.Taps.Skip(3), tap =>
        {
            Assert.InRange(tap.X, 1672, 1676);
            Assert.InRange(tap.Y, 988, 992);
        });
    }

    /// <summary>仅在补点成功后模拟后续剧情和返回。期间转场、换队或退回同一张冻结画面都禁止再出击。</summary>
    [Theory]
    [InlineData("ready", 1)]
    [InlineData("changed", 0)]
    [InlineData("transition", 0)]
    [InlineData("frozen", 0)]
    [InlineData("download", 0)]
    [InlineData("missing", 0)]
    [InlineData("ordinary", 0)]
    public async Task ChallengeSortie_SingleFrameOrInterruptedPreparation(string path, int expected)
    {
        using var scene = new Scene(challenge: path != "ordinary");
        var formation = ChallengeFormation(scene);
        var clock = new ManualProgressTime();
        var before = PreparationFrame("before-click.png", 1920);
        var current = PreparationFrame("final.png", 1920);
        var changed = ImageCodec.DecodePng(current);
        TestImageFactory.PasteBlock(changed.Bgra, 1920, 120, 130, 380, 310, 240);
        var first = path switch
        {
            "changed" => ImageCodec.EncodePng(changed.Bgra, 1920, 1080),
            "transition" => scene.Frame(),
            "download" => scene.Frame(("download_hint", 800, 100)),
            _ => before
        };
        var frames = new Queue<byte[]>([first, path switch
        {
            "frozen" => before,
            "missing" => PreparationFrame("after-click.png", 1920),
            _ => current
        }]);
        var story = scene.Frame(("story", 1500, 930));
        var returned = scene.Frame(("title", 200, 20));
        scene.Adb.ScreenshotProvider = () =>
        {
            clock.Advance(11);
            if (frames.TryDequeue(out var frame)) return frame;
            return expected == 0 ? current : scene.Adb.Taps.Count == 1 ? story : returned;
        };
        var result = await scene.Run(recoveryTime: clock, initialPreparation: ImageCodec.DecodePng(before),
            confirmPreparation: formation.IsPreparationPageAsync);
        Assert.Equal(expected == 1 ? SortieFlowResult.ProgressStageCompleted : SortieFlowResult.ProgressResumePreparation, result);
        Assert.Equal(expected, scene.Adb.Taps.Count(t => Math.Abs(t.X - 1674) <= 2 && Math.Abs(t.Y - 990) <= 2));
        Assert.Equal(expected * 2, scene.Adb.Taps.Count);
    }

    /// <summary>使用生产设备层和内存传输核对物理坐标。预检仅撤销切页或价格变化，不依赖第二次按钮命中。</summary>
    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task ChallengeSortie_DeviceVetoesNewCostWithoutRequiringLabelTwice(int width)
    {
        var original = ImageCodec.DecodePng(PreparationFrame("before-click.png", width));
        var current = ImageCodec.DecodePng(PreparationFrame("frame.png", width));
        var candidate = Assert.IsType<ChallengeSortieRetry>(ChallengeSortieRetry.Create(original, default));
        var hit = Assert.IsType<TemplateMatchResult>(candidate.Locate(current, default));
        var height = width * 9 / 16;
        byte[] Raw(ScreenImage frame) => ResolutionReplay.DevicePng(ImageCodec.EncodePng(frame.Bgra, 1920, 1080), width, height);
        var paid = ImageCodec.DecodePng(PreparationFrame("frame.png", 1920));
        DismantleEntryTests.Paste(paid.Bgra, SortieRoot + "sortie.png", 1491, 924);
        Assert.False(candidate.CanContinue(ResolutionReplay.Screen(ImageCodec.EncodePng(paid.Bgra, 1920, 1080), width, height), default));
        var changedPower = ImageCodec.DecodePng(PreparationFrame("frame.png", 1920));
        TestImageFactory.PasteBlock(changedPower.Bgra, 1920, 5, 19, 1749, 840, 120);
        Assert.False(candidate.CanContinue(ResolutionReplay.Screen(ImageCodec.EncodePng(changedPower.Bgra, 1920, 1080), width, height), default));
        current = ImageCodec.DecodePng(PreparationFrame("frame.png", 1920));
        TestImageFactory.PasteBlock(current.Bgra, 1920, 72, 40, hit.CenterX - 36, hit.CenterY - 20, 120);
        var frames = new Queue<byte[]>([Raw(paid), Raw(current)]);
        var inputs = new List<string>();
        var log = new TestLog();
        var transport = new AdbService("adb.exe", log)
        {
            DeviceBytesAsync = (_, _, _) => Task.FromResult(frames.Dequeue()),
            DeviceTextAsync = (args, _, _) =>
            {
                if (args.Contains("input")) inputs.Add(string.Join(" ", args));
                return Task.FromResult("");
            }
        };
        using var automation = new AutomationService(new AutomationDevice(transport), new TemplateMatcher(), log);
        Assert.False(await candidate.TryTapAsync(automation, "s", hit, Environment.TickCount64 + 5000, default));
        Assert.Empty(inputs);
        Assert.True(await candidate.TryTapAsync(automation, "s", hit, Environment.TickCount64 + 5000, default));
        var point = new GameResolution(width, height).ToDevice(hit.CenterX, hit.CenterY);
        Assert.Equal($"-s s shell input tap {point.X} {point.Y}", Assert.Single(inputs));
        Assert.Empty(frames);
    }
}
