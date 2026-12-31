using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed partial class SeriesClearReplayTests
{
    // 诊断包最后停在 HARD 1。补点后的主界面只使用现有主画面激活素材。
    private static byte[] ActiveHome(int width) => TestImageFactory.ThroughResolution(
        TestImageFactory.StageFrame(MainScreenDetector.DefaultOptions.ActivatedTemplatePath, 20, 978), width);

    private static MainScreenNavigator Navigator(FakeAdbService adb, TestLog log, GlobalScreenHandler global)
        => new(new MainScreenDetector(adb, new TemplateMatcher(), log, globalScreens: global), adb, log);

    [ReplayTheory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task FailureRecovery_DismissesSeriesClearAndRetriesOnlyTheConfirmedStageOnce(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var adb = new FakeAdbService(Read(zip, "recovery.png", width));
        var stage = Read(zip, "final.png", width);
        var home = ActiveHome(width);
        // 奖励只出现一帧。原选关页在补点后继续残留五秒，不能再点第三次。
        adb.EnqueueScreenshots(stage, stage, stage, stage, home, home);
        var clock = new ManualProgressTime();
        adb.BeforeScreenshotAsync = (frame, _) =>
        {
            if (frame == 3) clock.Advance(4);
            if (frame == 4) clock.Advance(1);
            if (frame == 5) clock.Advance(5);
            return Task.CompletedTask;
        };
        var inputFrames = new List<int>();
        adb.TapFailure = (_, _) => { inputFrames.Add(adb.ScreenshotCount); return null; };
        var log = new TestLog();
        using var global = new GlobalScreenHandler(adb, log, null, null, clock, textOcr: TapToNextOcrSamples.SharedOcr);
        var navigator = Navigator(adb, log, global);

        Assert.True(await navigator.RecoverAfterFailureAsync("test", 15000, 0, 165, 1032, default, 1));
        Assert.Equal(new[] { 1, 2, 4, 6 }, inputFrames);
        Assert.InRange(adb.Taps[0].X, 958, 961);
        Assert.InRange(adb.Taps[0].Y, 955, 959);
        foreach (var tap in adb.Taps.Skip(1).Take(2))
        {
            Assert.InRange(tap.X, 152, 158);
            Assert.InRange(tap.Y, 1025, 1029);
        }
        Assert.Equal((165, 1032), adb.Taps[3]);
        Assert.Equal(7, adb.ScreenshotCount);
    }

    [ReplayTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HomeWait_ReadOnlyOrMissingPageIdentity_NeverClicksThroughAnOverlay(bool readOnly)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var reward = Read(zip, "recovery.png", 1920);
        var home = ActiveHome(1920);
        if (!readOnly)
        {
            // 仅保留完整底部提示，普通 TAP TO NEXT 不授权主动回主页关闭未知演出。
            var frame = ImageCodec.DecodePng(reward);
            TestImageFactory.PasteBlock(frame.Bgra, 1920, 1920, 880, 0, 0, 20);
            reward = ImageCodec.EncodePng(frame.Bgra, 1920, 1080);
        }
        var adb = new FakeAdbService(reward);
        var log = new TestLog();
        using var global = new GlobalScreenHandler(adb, log, textOcr: TapToNextOcrSamples.SharedOcr);
        var navigator = Navigator(adb, log, global);
        Assert.NotNull(await global.TapToNext.RecognizeAsync(reward));
        if (readOnly)
        {
            adb.EnqueueScreenshots(Read(zip, "final.png", 1920), home);
            Assert.True(await navigator.WaitForMainScreenAsync("test", 15000, 1));
            Assert.Empty(adb.Taps);
        }
        else
        {
            adb.EnqueueScreenshots(home, home);
            Assert.True(await navigator.RecoverAfterFailureAsync("test", 15000, 0, 165, 1032, default, 1));
            Assert.Equal((165, 1032), Assert.Single(adb.Taps));
        }
    }

    [ReplayTheory]
    [InlineData(1920)]
    public async Task FailureRecovery_FadedStageWithInactiveHome_DoesNotRetry(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var stage = Read(zip, "final.png", width);
        var frame = ImageCodec.DecodePng(stage);
        // 主画面底栏还在，选关标题及返回箭头已经消失，不能只因冷却到期就补点。
        TestImageFactory.PasteBlock(frame.Bgra, 1920, 1920, 100, 0, 0, 20);
        var faded = ImageCodec.EncodePng(frame.Bgra, 1920, 1080);
        var home = ActiveHome(width);
        var adb = new FakeAdbService(stage);
        adb.EnqueueScreenshots(faded, home, home);
        var clock = new ManualProgressTime();
        adb.BeforeScreenshotAsync = (index, _) =>
        {
            if (index == 2) clock.Advance(5);
            return Task.CompletedTask;
        };
        var log = new TestLog();
        using var global = new GlobalScreenHandler(adb, log, null, null, clock, textOcr: TapToNextOcrSamples.SharedOcr);
        var navigator = Navigator(adb, log, global);

        Assert.True(await navigator.RecoverAfterFailureAsync("test", 15000, 0, 165, 1032, default, 1));
        Assert.Equal(new[] { (155, 1027), (165, 1032) }, adb.Taps);
    }
}
