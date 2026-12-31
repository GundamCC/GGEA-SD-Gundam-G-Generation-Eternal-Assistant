using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>G 复国首次选关先出现过渡画面，随后才发放初始部队。原始截图仅从本机诊断包读取。</summary>
public sealed class InitialSquadReplayTests
{
    private const string ReplayVariable = "GGEA_TEST_INITIAL_SQUAD_ZIP";

    private sealed class ReplayTheoryAttribute : TheoryAttribute
    {
        public ReplayTheoryAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ReplayVariable)))
                Skip = $"本机回放需设置 {ReplayVariable}";
        }
    }

    private static byte[] Read(ZipArchive zip, string name, int width)
    {
        using var stream = (zip.GetEntry(name) ?? throw new InvalidDataException(name)).Open();
        using var png = new MemoryStream();
        stream.CopyTo(png);
        return TestImageFactory.ThroughResolution(png.ToArray(), width);
    }

    // 诊断包止于弹窗。弹窗消失后的轨道和主页用既有实机裁片、主页素材补齐。
    private static byte[] Frame(int width, string path, int x, int y)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        DismantleEntryTests.Paste(pixels, path, x, y);
        return TestImageFactory.ThroughResolution(ImageCodec.EncodePng(pixels, 1920, 1080), width);
    }

    private static List<int> ObserveTaps(FakeAdbService adb)
    {
        var frames = new List<int>();
        adb.TapFailure = (_, _) => { frames.Add(adb.ScreenshotCount); return null; };
        return frames;
    }

    private static void AssertContinue((int X, int Y) tap)
    {
        Assert.InRange(tap.X, 958, 961);
        Assert.InRange(tap.Y, 955, 959);
    }

    // 无本地诊断包时也保留真实的奖励提示、残留旧帧和取消边界。
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RewardDuringNodeOrNextRead_StaleFrameNeverRepeatsTap(bool duringNext, bool expire)
    {
        var passed = Frame(1920, "Fixtures/StageNodes/normal19-complete-next-boss20.png", 0, 400);
        var reward = Frame(1920, "Fixtures/Sortie/series-first-units-tap-mumu5556.png", 0, 880);
        var adb = new FakeAdbService(passed);
        if (duringNext) adb.EnqueueScreenshots(passed, passed, passed);
        adb.EnqueueScreenshots(reward, reward);
        var taps = ObserveTaps(adb);
        using var cancel = new CancellationTokenSource();
        var rewardIndex = duringNext ? 5 : 2;
        if (expire) adb.ReadActiveTick = () => adb.ScreenshotCount > rewardIndex ? 100_000 : 0;
        adb.BeforeScreenshotAsync = (index, _) =>
        {
            if (index == rewardIndex + 2) cancel.Cancel();
            return Task.CompletedTask;
        };
        var log = new TestLog();
        var matcher = new TemplateMatcher();
        var ocr = TapToNextOcrSamples.SharedOcr;
        using var automation = new AutomationService(adb, matcher, log, textOcr: ocr);
        using var numbers = new OnnxStageNumberRecognizer(ocr);
        using var nodes = new StageNodeRecognizer(adb, matcher, log,
            Path.Combine(AppContext.BaseDirectory, "resources/common/templates/stage/node_states"),
            (_, _) => Task.CompletedTask, numbers);
        var stage = new StageService(automation, new FakeStageWorkRecognizer(), log,
            new StageNavigationOptions { TitlePollIntervalMs = 1 }, nodeRecognizer: nodes);
        var work = new HardStageEntry { Id = 20, NormalCount = 20, HardCount = 3 };
        Task ReadStage() => stage.ReadCurrentWorkForProgressAsync("test", work, cancel.Token);
        if (expire)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(ReadStage);
            Assert.Contains("等待关卡奖励关闭超时", error.Message);
            Assert.Equal(rewardIndex + 1, adb.ScreenshotCount);
        }
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(ReadStage);
        Assert.Equal(rewardIndex, Assert.Single(taps));
        AssertContinue(Assert.Single(adb.Taps));
    }

    [ReplayTheory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task DelayedReward_InterruptsNodeReadAndResetsConfirmation(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var adb = new FakeAdbService(Read(zip, "after-click.png", width));
        var old = Frame(width, "Fixtures/StageNodes/normal9-mumu5556.png", 0, 600);
        var fresh = Frame(width, "Fixtures/StageNodes/normal11-mumu5558.png", 0, 600);
        // 提示只有一帧。前后各一次 9 不能拼成稳定的关卡证据，需连续读到新的 11。
        adb.EnqueueScreenshots(old, Read(zip, "frame.png", width), old, fresh, fresh);
        var taps = ObserveTaps(adb);
        var log = new TestLog();
        var matcher = new TemplateMatcher();
        var ocr = TapToNextOcrSamples.SharedOcr;
        using var automation = new AutomationService(adb, matcher, log, textOcr: ocr);
        using var numbers = new OnnxStageNumberRecognizer(ocr);
        using var nodes = new StageNodeRecognizer(adb, matcher, log,
            Path.Combine(AppContext.BaseDirectory, "resources/common/templates/stage/node_states"),
            (_, _) => Task.CompletedTask, numbers);
        var stage = new StageService(automation, new FakeStageWorkRecognizer(), log,
            new StageNavigationOptions { TitlePollIntervalMs = 1 }, nodeRecognizer: nodes);
        var work = new HardStageEntry { Id = 21, Work = "Reconguista in G", NormalNumberLimit = 16, HardCount = 4, HasExpert = true };

        var selected = await stage.ReadCurrentWorkForProgressAsync("test", work, default);

        Assert.Equal(3, Assert.Single(taps));
        AssertContinue(Assert.Single(adb.Taps));
        Assert.Empty(adb.Swipes);
        Assert.Equal(new WorkStagePosition(WorkStageKind.Normal, 11, 11), selected.Position);
        Assert.Equal(WorkStageNodeState.Incomplete, selected.State);
        Assert.False(stage.Context.IsReliable);
    }

    [ReplayTheory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task FailureRecovery_DismissesOnceAndConfirmsHomeOnNewFrame(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var adb = new FakeAdbService(Read(zip, "recovery.png", width));
        var home = Frame(width, MainScreenDetector.DefaultOptions.ActivatedTemplatePath, 20, 978);
        // 恢复开始和超时帧显示相同奖励，点击后残留的遮罩不能触发第二次输入。
        adb.EnqueueScreenshots(Read(zip, "final.png", width), home, home);
        var taps = ObserveTaps(adb);
        var log = new TestLog();
        using var global = new GlobalScreenHandler(adb, log, textOcr: TapToNextOcrSamples.SharedOcr);
        var navigator = new MainScreenNavigator(new MainScreenDetector(adb, new TemplateMatcher(), log,
            globalScreens: global), adb, log);

        Assert.True(await navigator.RecoverAfterFailureAsync("test", 15000, 0, 165, 1032, default, 1));
        Assert.Equal(new[] { 1, 3 }, taps);
        AssertContinue(adb.Taps[0]);
        Assert.Equal((165, 1032), adb.Taps[1]);
        Assert.Equal(4, adb.ScreenshotCount);
    }

    [ReplayTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadOnlyWaitOrUnrelatedPrompt_DoesNotDismiss(bool readOnly)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var reward = Read(zip, "frame.png", 1920);
        if (!readOnly)
        {
            // 完整保留下方的真实继续提示，去掉奖励内容。通用提示不能在回主页时授权点击。
            var frame = ImageCodec.DecodePng(reward);
            TestImageFactory.PasteBlock(frame.Bgra, 1920, 1920, 540, 0, 270, 20);
            reward = ImageCodec.EncodePng(frame.Bgra, 1920, 1080);
        }
        var adb = new FakeAdbService(reward);
        var home = Frame(1920, MainScreenDetector.DefaultOptions.ActivatedTemplatePath, 20, 978);
        adb.EnqueueScreenshots(home, home);
        var log = new TestLog();
        using var global = new GlobalScreenHandler(adb, log, textOcr: TapToNextOcrSamples.SharedOcr);
        Assert.NotNull(await global.TapToNext.RecognizeAsync(reward));
        var navigator = new MainScreenNavigator(new MainScreenDetector(adb, new TemplateMatcher(), log,
            globalScreens: global), adb, log);
        if (readOnly)
        {
            Assert.True(await navigator.WaitForMainScreenAsync("test", 15000, 1));
            Assert.Empty(adb.Taps);
        }
        else
        {
            Assert.True(await navigator.RecoverAfterFailureAsync("test", 15000, 0, 165, 1032, default, 1));
            Assert.Equal((165, 1032), Assert.Single(adb.Taps));
        }
    }
}
