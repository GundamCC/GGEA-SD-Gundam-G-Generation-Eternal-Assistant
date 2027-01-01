using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Device;
using GGEA.App.Tasks;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>回放主线推图点击关卡后仍停在主页的诊断包。只用现有模板补入包内没有的成功页。</summary>
public sealed class StageMenuEntryReplayTests
{
    private const string ReplayVariable = "GGEA_TEST_STAGE_MENU_ZIP";
    private static readonly (int X, int Y) Entry = (1002, 1035);
    private static readonly (int X, int Y) Home = (165, 1032);

    private sealed class ReplayTheoryAttribute : TheoryAttribute
    {
        public ReplayTheoryAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ReplayVariable)))
                Skip = $"本机回放需设置 {ReplayVariable}";
        }
    }

    private static byte[] ReadFrame(ZipArchive zip, string name, int width)
    {
        using var stream = (zip.GetEntry(name) ?? throw new InvalidDataException(name)).Open();
        using var png = new MemoryStream();
        stream.CopyTo(png);
        return TestImageFactory.ThroughResolution(png.ToArray(), width);
    }

    // 模拟生产设备在点击下发前取得的新帧。拒绝过期或已切页的点击后，必须重新取证。
    private sealed class GuardedDevice(byte[] first) : FakeAdbService(first), INavigationTapGuard
    {
        public Queue<byte[]> Preflight { get; } = new();
        public async Task<bool> TryTapNavigationAsync(string serial, int x, int y, long expiresAt,
            Func<ScreenImage, bool> pageStillVisible, CancellationToken ct)
        {
            Assert.InRange(expiresAt - Environment.TickCount64, 1, GameTiming.RecognitionIntervalMs);
            if (!pageStillVisible(ImageCodec.DecodePng(Preflight.Dequeue()))) return false;
            await TapAsync(serial, x, y, ct);
            return true;
        }
    }

    [ReplayTheory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task NavigationPreflight_RejectsCoveredButtonAndLatePageChange(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        var home = ReadFrame(zip, "before-click.png", width);
        var covered = ImageCodec.DecodePng(home);
        TestImageFactory.PasteBlock(covered.Bgra, 1920, 220, 90, 892, 990, 20);
        var menu = TestImageFactory.ThroughResolution(TestImageFactory.CreateStageMenuPng(), width);
        var adb = new GuardedDevice(home);
        adb.ReadActiveTick = () => adb.ScreenshotCount * 5500L;
        adb.Preflight.Enqueue(ImageCodec.EncodePng(covered.Bgra, 1920, 1080)); // 首次操作撤销
        adb.Preflight.Enqueue(home);
        adb.Preflight.Enqueue(menu); // 补点前已经切页
        adb.EnqueueScreenshots(ReadFrame(zip, "frame.png", width), menu);
        var log = new TestLog();
        using var automation = new AutomationService(adb, new TemplateMatcher(), log, textOcr: TapToNextOcrSamples.SharedOcr);
        var main = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/main.json"));
        var service = new StageMenuEntryService(automation, log, pollIntervalMs: 1);
        var result = await service.OpenFromHomeAsync("replay", main, 0);
        Assert.True(result.Success, result.Message);
        Assert.Empty(adb.Preflight);
        Assert.Equal(Entry, Assert.Single(adb.Taps));
    }

    public enum Outcome { Immediate, Loading, Retry, Recovered, Timeout, CancelAfterHome, HomeFailed, LogoFailed }

    [ReplayTheory]
    [InlineData(1280, Outcome.Recovered)]
    [InlineData(1600, Outcome.Recovered)]
    [InlineData(1920, Outcome.Recovered)]
    [InlineData(2560, Outcome.Recovered)]
    [InlineData(1920, Outcome.Immediate)]
    [InlineData(1920, Outcome.Loading)]
    [InlineData(1920, Outcome.Retry)]
    [InlineData(1920, Outcome.Timeout)]
    [InlineData(1920, Outcome.CancelAfterHome)]
    [InlineData(1920, Outcome.HomeFailed)]
    [InlineData(1920, Outcome.LogoFailed)]
    public async Task OpenWorkTrack_RechecksHomeAndResumesOnlyTheRequestedWork(int width, Outcome outcome)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReplayVariable)!);
        byte[] Read(string name) => ReadFrame(zip, name, width);

        var frames = new Queue<byte[]>();
        var stuck = Read("frame.png");
        var menu = TestImageFactory.ThroughResolution(TestImageFactory.CreateStageMenuPng(), width);
        var adb = new FakeAdbService(stuck) { ScreenshotProvider = () => frames.TryDequeue(out var next) ? next : stuck };
        // 保留生产的 20 秒时限。首帧仍在主页只过了 3 秒，不能提前补点。
        adb.ReadActiveTick = () => adb.ScreenshotCount * 3000L;
        var entries = new List<long>();
        adb.TapFailure = (x, y) =>
        {
            if ((x, y) != Entry) return null;
            entries.Add(adb.ActiveTickCount);
            if (entries.Count == 1 && outcome is not (Outcome.Immediate or Outcome.LogoFailed))
            {
                frames.Enqueue(Read("before-click.png"));
                // 延迟切页时，超过补点时间也不能在另一页按旧坐标操作。
                frames.Enqueue(outcome == Outcome.Loading ? TestImageFactory.StageFrame() : Read("after-click.png"));
            }
            if ((entries.Count, outcome) is (1, Outcome.Immediate or Outcome.Loading or Outcome.LogoFailed)
                or (2, Outcome.Retry) or (3, Outcome.Recovered))
                frames.Enqueue(menu); // 标题只出现一帧。
            else if (entries.Count == 2)
                frames.Enqueue(Read("first-failure.png"));
            return null;
        };

        var log = new TestLog();
        var matcher = new TemplateMatcher();
        using var automation = new AutomationService(adb, matcher, log, textOcr: TapToNextOcrSamples.SharedOcr);
        var layouts = new UiLayoutService(log);
        var main = layouts.Load(ConfigService.ResolvePath("resources/ui_layout/main.json"));
        var stage = layouts.Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        var positions = new StageWorkPositionsService(log).Load(ConfigService.ResolvePath("resources/stage_work_positions.json"));
        var works = new HardStagesService(log).Load(ConfigService.ResolvePath("resources/hard_stages.json")).HardStages;
        var target = works.Single(w => w.Work == "Reconguista in G").ForProgress(false);
        var logos = new Logos(outcome == Outcome.LogoFailed);
        var service = new StageService(automation, new FakeStageWorkRecognizer(), log, new() { PageSettleMs = 0 },
            nodeRecognizer: new FakeStageNodeRecognizer(), logoNavigator: logos,
            menuEntry: new StageMenuEntryService(automation, log, pollIntervalMs: 1));
        service.Context.SetWorkStageList("replay", StageMapMode.Main, target.Id, hardIndex: 2);
        using var stop = new CancellationTokenSource();
        var recoveries = 0;
        async Task RecoverHome(CancellationToken ct)
        {
            Assert.Equal(1, ++recoveries);
            Assert.Equal(new[] { Entry, Entry }, adb.Taps);
            Assert.InRange(adb.ActiveTickCount, 20_000L, 23_000L);
            if (outcome == Outcome.HomeFailed) throw new TimeoutException("未确认返回主界面。");
            frames.Enqueue(Read("recovery.png"));
            frames.Enqueue(Read("final.png"));
            var detector = new MainScreenDetector(adb, matcher, log, globalScreens: automation.GlobalScreens);
            var home = new MainScreenNavigator(detector, adb, log);
            Assert.True(await home.RecoverAfterFailureAsync("replay", 10000, 0, Home.X, Home.Y, ct, pollIntervalMs: 1));
            if (outcome == Outcome.CancelAfterHome) stop.Cancel();
        }

        Task Open() => service.OpenWorkTrackAsync("replay", main, stage, positions, works, target, stop.Token, RecoverHome);
        (int, int)[] expected = outcome switch
        {
            Outcome.Immediate or Outcome.Loading or Outcome.LogoFailed => [Entry, (430, 770)],
            Outcome.Retry => [Entry, Entry, (430, 770)],
            Outcome.Recovered => [Entry, Entry, Home, Entry, (430, 770)],
            Outcome.Timeout => [Entry, Entry, Home, Entry],
            Outcome.CancelAfterHome => [Entry, Entry, Home],
            Outcome.HomeFailed => [Entry, Entry],
            _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
        };
        if (outcome == Outcome.HomeFailed)
        {
            await Assert.ThrowsAsync<TimeoutException>(Open);
            Assert.Empty(logos.Requests);
        }
        else if (outcome == Outcome.LogoFailed)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(Open);
            Assert.Equal("未找到作品", error.Message);
            Assert.Same(target, Assert.Single(logos.Requests));
            Assert.Equal(0, recoveries);
        }
        else if (outcome == Outcome.Timeout)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(Open);
            Assert.True(adb.ActiveTickCount - entries.Last() >= GameTiming.RecognitionTimeoutMs);
            Assert.Empty(logos.Requests);
        }
        else if (outcome == Outcome.CancelAfterHome)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Open);
            Assert.Empty(logos.Requests);
        }
        else
        {
            await Open();
            Assert.Same(target, Assert.Single(logos.Requests));
        }
        Assert.Equal(expected, adb.Taps);
        if (entries.Count > 1) Assert.InRange(entries[1] - entries[0], 5000L, 19_999L);
        Assert.Empty(adb.Swipes);
        Assert.False(service.Context.IsReliable);
    }

    private sealed class Logos(bool fail) : IWorkLogoNavigator
    {
        public List<HardStageEntry> Requests { get; } = [];

        public Task<WorkLogoNavigationResult> OpenAsync(string serial, UiLayout mainLayout, UiLayout stageLayout,
            StageWorkPositionsData positions, IReadOnlyList<HardStageEntry> works, HardStageEntry target, CancellationToken ct)
        {
            Requests.Add(target);
            var result = fail ? StageNavigationResult.Fail(StageNavigationFailure.InitialLocationFailed, "未找到作品")
                : StageNavigationResult.Ok("已确认作品");
            return Task.FromResult(new WorkLogoNavigationResult(result, null));
        }
    }
}
