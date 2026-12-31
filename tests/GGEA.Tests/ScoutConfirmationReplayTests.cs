using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>招募入口点击后仍在同一角色页面。诊断包仅用于本机回放，不保存玩家画面。</summary>
public sealed class ScoutConfirmationReplayTests
{
    private const string ReplayVariable = "GGEA_TEST_SCOUT_CONFIRM_ZIP";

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

    private static byte[] Frame(int width, params (string Path, int X, int Y)[] assets)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        foreach (var (path, x, y) in assets) DismantleEntryTests.Paste(pixels, path, x, y);
        return TestImageFactory.ThroughResolution(ImageCodec.EncodePng(pixels, 1920, 1080), width);
    }

    private static async Task<ScoutResult> Run(FakeAdbService adb, int timeoutMs, Action<int> onRound)
    {
        string PathOf(string path) => ConfigService.ResolvePath(path);
        var templates = new ScoutTemplates(PathOf(ScoutService.TitleTemplate), PathOf(ScoutService.ButtonTemplate),
            PathOf(ScoutService.ExecuteHintTemplate), PathOf(ScoutService.ExecuteTemplate), PathOf(ScoutService.NextTemplate),
            PathOf(ScoutService.NoCharactersTemplate), PathOf(ScoutService.ClosedButtonTemplate));
        var log = new TestLog();
        var layout = new UiLayoutService(log).Load(PathOf("resources/ui_layout/develop.json"));
        using var automation = new AutomationService(adb, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
        // 用既有测试时钟推进等待，仍由招募服务自己的超时和取消令牌终止观察。
        long elapsed = 0;
        adb.ReadActiveTick = () => elapsed;
        Task Delay(int ms, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            elapsed += ms;
            return Task.CompletedTask;
        }
        adb.TapFailure = (_, _) =>
        {
            if (adb.Taps.Count == 2) Assert.True(elapsed >= GameTiming.RecognitionIntervalMs);
            return null;
        };
        return await new ScoutService(automation, Delay, timeoutMs)
            .RunAsync("test", templates, layout, (count, _) => onRound(count));
    }

    private static void AssertEntrance((int X, int Y) tap)
    {
        Assert.InRange(tap.X, 1674, 1680);
        Assert.InRange(tap.Y, 892, 898);
    }

    [ReplayTheory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task SameScoutPageUntilTimeout_ReopensOnlyOnceWithoutExecuting(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var adb = new FakeAdbService(Read(zip, "before-click.png", width));
        adb.EnqueueScreenshots(Read(zip, "after-click.png", width), Read(zip, "frame.png", width),
            Read(zip, "final.png", width));
        await Assert.ThrowsAsync<TimeoutException>(() => Run(adb, 3000, count => Assert.Equal(0, count)));
        Assert.Equal(2, adb.Taps.Count);
        Assert.All(adb.Taps, AssertEntrance);
        Assert.True(adb.ScreenshotCount >= 3);
    }

    [ReplayTheory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task ConfirmationAppearingOnceAfterRetry_ExecutesAndCompletesExactlyOneRound(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var before = Read(zip, "before-click.png", width);
        var after = Read(zip, "after-click.png", width);
        var failure = Read(zip, "frame.png", width);
        // 诊断包未出现弹窗。后续沿用招募循环测试里的确认、结果和空列表素材。
        var confirm = Frame(width, (ScoutService.ExecuteHintTemplate, 441, 273), (ScoutService.ExecuteTemplate, 967, 787));
        var next = Frame(width, (ScoutService.NextTemplate, 807, 999));
        var empty = Frame(width, (ScoutService.TitleTemplate, 218, 16), (ScoutService.NoCharactersTemplate, 63, 119));
        int reads = 0, confirmations = 0, completed = 0;
        var adb = new FakeAdbService(before);
        adb.ScreenshotProvider = () => adb.Taps.Count switch
        {
            0 => before,
            1 => ++reads == 1 ? after : failure,
            2 => ++confirmations == 1 ? confirm : failure,
            3 => next,
            _ => empty
        };
        Assert.Equal(ScoutResult.NoCharacters, await Run(adb, 5000, count => completed = count));
        Assert.Equal(1, confirmations);
        Assert.Equal(1, completed);
        Assert.Equal(4, adb.Taps.Count);
        Assert.All(adb.Taps.Take(2), AssertEntrance);
        Assert.InRange(adb.Taps[2].X, 1146, 1150);
        Assert.InRange(adb.Taps[2].Y, 847, 851);
        Assert.InRange(adb.Taps[3].Y, 1024, 1030);
    }

    [ReplayTheory]
    [InlineData("hint")]
    [InlineData("execute")]
    [InlineData("selection")]
    [InlineData("price")]
    [InlineData("balance")]
    public async Task PartialConfirmationOrChangedDetails_NeitherReopensNorExecutes(string mode)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var adb = new FakeAdbService(Read(zip, "before-click.png", 1920));
        var page = ImageCodec.DecodePng(Read(zip, "frame.png", 1920));
        // 始终保留标题和亮态按钮。分别遮掉费用、持有 CAPITAL 或当前角色，不能沿用上次截图的授权。
        if (mode == "hint") DismantleEntryTests.Paste(page.Bgra, ScoutService.ExecuteHintTemplate, 441, 273);
        else if (mode == "execute") DismantleEntryTests.Paste(page.Bgra, ScoutService.ExecuteTemplate, 967, 787);
        else if (mode == "price") TestImageFactory.PasteBlock(page.Bgra, 1920, 104, 69, 1355, 856, 20);
        else if (mode == "balance") TestImageFactory.PasteBlock(page.Bgra, 1920, 295, 56, 1615, 29, 20);
        else
        {
            TestImageFactory.PasteBlock(page.Bgra, 1920, 200, 350, 60, 120, 20);
            TestImageFactory.PasteBlock(page.Bgra, 1920, 950, 720, 880, 80, 20);
        }
        adb.EnqueueScreenshots(ImageCodec.EncodePng(page.Bgra, 1920, 1080));
        Task TryRun() => Run(adb, 2000, count => Assert.Equal(0, count));
        if (mode is "hint" or "execute")
            await Assert.ThrowsAsync<TimeoutException>(TryRun);
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(TryRun);
            Assert.Contains("无法核对原角色、招募费用或余额", error.Message);
        }
        AssertEntrance(Assert.Single(adb.Taps));
    }
}
