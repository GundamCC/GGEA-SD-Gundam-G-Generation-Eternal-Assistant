using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Device;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>用 EXPERT 诊断包核对准备页的发送边界，区分输入前拦截和输入后回执丢失。</summary>
public sealed class ProgressSortieSendTests
{
    private const string ExpertZip = "GGEA_TEST_EXPERT_PREPARATION_ZIP";

    private static byte[] ReadSource(string name)
    {
        var path = Environment.GetEnvironmentVariable(ExpertZip);
        // 未提供诊断包时用现有出击素材隔离测试发送逻辑，不依赖用户截图。
        if (string.IsNullOrWhiteSpace(path))
        {
            var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
            DismantleEntryTests.Paste(pixels, "resources/templates/stage/sortie/sortie.png", 1491, 927);
            if (name == "after-click.png")
                TestImageFactory.PasteColoredBlock(pixels, 1920, 100, 70, 1624, 955, 55, 120, 230);
            return ImageCodec.EncodePng(pixels, 1920, 1080);
        }
        using var zip = ZipFile.OpenRead(path);
        using var stream = (zip.GetEntry(name) ?? throw new InvalidDataException(name)).Open();
        using var png = new MemoryStream();
        stream.CopyTo(png);
        return png.ToArray();
    }

    // 设备层用原始分辨率读图和换算坐标。部队标记短暂被遮住时等待，按钮可用后仅发一条物理输入。
    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task ExpertSortie_RechecksTransientTeamAndUsesPhysicalCoordinates(int width)
    {
        var source = ReadSource("before-click.png");
        var before = TestImageFactory.DevicePng(source, width);
        var hidden = ImageCodec.DecodePng(source);
        TestImageFactory.PasteBlock(hidden.Bgra, 1920, 180, 36, 30, 648, 15);
        TestImageFactory.PasteColoredBlock(hidden.Bgra, 1920, 130, 22, 55, 695, 200, 20, 20);
        var covered = TestImageFactory.DevicePng(ImageCodec.EncodePng(hidden.Bgra, 1920, 1080), width);
        // 首帧确认编制，遮挡时等待，最后一帧恢复后直接下发，不再为已确认的按钮额外取图。
        var frames = new Queue<byte[]>([before, covered, before]);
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
        var matcher = new TemplateMatcher();
        using var automation = new AutomationService(new AutomationDevice(transport), matcher, log);
        var formation = new AutoFormationService(automation, matcher, log, AutoFormationTemplates.FromConfig(new()),
            (_, _) => Task.CompletedTask, maxPolls: 2);
        var battle = new AutoProgressBattleService(automation, formation, "not-used.png",
            (_, _, _, _) => Task.FromResult(SortieFlowResult.ProgressStageCompleted));
        var result = await battle.RunAsync("s", new()
        {
            EmptySlotAction = FormationIssueAction.ContinueSortie,
            TerrainAction = FormationIssueAction.ContinueSortie
        }, WorkStageKind.Expert, _ => { }, default, preparationAlreadyOpened: true);
        Assert.True(result.Completed, result.Message);
        Assert.Empty(frames);
        var point = new GameResolution(width, width * 9 / 16).ToDevice(1674, 993);
        var input = Assert.Single(inputs).Split(' ');
        Assert.Equal("-s s shell input tap", string.Join(" ", input[..^2]));
        Assert.InRange(int.Parse(input[^2]), point.X - 2, point.X + 2);
        Assert.InRange(int.Parse(input[^1]), point.Y - 2, point.Y + 2);
    }

    private sealed class Device(byte[] first) : FakeAdbService(first), INavigationTapGuard
    {
        public Queue<ScreenImage> Preflight { get; } = new();
        public List<int> Attempts { get; } = new();
        public bool FirstExpired { get; init; }

        public async Task<bool> TryTapNavigationAsync(string serial, int x, int y, long expiresAt,
            Func<ScreenImage, bool> pageStillVisible, CancellationToken ct)
        {
            Assert.InRange(expiresAt - Environment.TickCount64, 5001, 10000);
            Attempts.Add(ScreenshotCount);
            if (FirstExpired && Attempts.Count == 1) return false;
            if (!pageStillVisible(Preflight.Dequeue())) return false;
            await TapAsync(serial, x, y, ct);
            return true;
        }
    }

    public enum Outcome { Recovered, Covered, LostReceipt, NeverReady, ChangedTeam, Pressed, FirstReady, Expired }

    [Theory]
    [InlineData(1280, Outcome.Recovered)]
    [InlineData(1600, Outcome.Recovered)]
    [InlineData(1920, Outcome.Recovered)]
    [InlineData(2560, Outcome.Recovered)]
    [InlineData(1920, Outcome.Covered)]
    [InlineData(1920, Outcome.LostReceipt)]
    [InlineData(1920, Outcome.NeverReady)]
    [InlineData(1920, Outcome.ChangedTeam)]
    [InlineData(1920, Outcome.Pressed)]
    [InlineData(1920, Outcome.FirstReady)]
    [InlineData(1920, Outcome.Expired)]
    public async Task ExpertSortie_OnlyRelocatesBeforeDispatch(int width, Outcome outcome)
    {
        byte[] Read(string name) => TestImageFactory.ThroughResolution(ReadSource(name), width);

        var before = Read("before-click.png");
        var adb = new Device(before) { FirstExpired = outcome == Outcome.Expired };
        var covered = ImageCodec.DecodePng(before);
        // 遮罩保留字形和轮廓，灰度模板仍可能命中，但不得在变暗的按钮上下发输入。
        for (var y = 915; y < 1070; y++)
        for (var x = 1470; x < 1870; x++)
        for (var c = 0; c < 3; c++)
            covered.Bgra[(y * 1920 + x) * 4 + c] /= 2;
        if (outcome is not (Outcome.FirstReady or Outcome.Expired))
            adb.Preflight.Enqueue(outcome == Outcome.Pressed ? ImageCodec.DecodePng(Read("after-click.png")) : covered);
        var fresh = ImageCodec.DecodePng(Read("frame.png"));
        TestImageFactory.PasteBlock(fresh.Bgra, 1920, 700, 100, 0, 0, 20);
        // 过期后按钮横移，验证实际点击使用新坐标，不只是又拍了一张图。
        var shift = outcome == Outcome.Expired ? 8 : 0;
        if (shift != 0)
            for (var y = 916; y < 1070; y++)
            {
                var offset = (y * 1920 + 1475) * 4;
                Buffer.BlockCopy(fresh.Bgra, offset, fresh.Bgra, offset + shift * 4, 390 * 4);
            }
        if (outcome == Outcome.ChangedTeam)
            TestImageFactory.PasteBlock(fresh.Bgra, 1920, 224, 240, 365, 280, 240);
        var singleHit = ImageCodec.EncodePng(fresh.Bgra, 1920, 1080);
        // 重新定位只有一帧能读到出击文字。借用设备预检帧只能否决不安全的落点，不能要求再命中字形。
        TestImageFactory.PasteColoredBlock(fresh.Bgra, 1920, 100, 42, 1624 + shift, 950, r: 250, g: 126, b: 12);
        adb.Preflight.Enqueue(outcome == Outcome.Covered ? covered : fresh);
        var obscured = ImageCodec.EncodePng(covered.Bgra, 1920, 1080);
        var readsAfterVeto = 0;
        adb.ScreenshotProvider = () =>
        {
            // 首帧用于编制检查，其后按钮始终变暗时，连设备发送前预检也不应进入。
            if (outcome == Outcome.NeverReady) return adb.ScreenshotCount == 1 ? before : obscured;
            if (adb.Attempts.Count == 0) return before;
            return ++readsAfterVeto == 1 ? singleHit : obscured;
        };
        if (outcome == Outcome.LostReceipt) adb.TapFailure = (_, _) => new IOException("输入后回执丢失");

        var log = new TestLog();
        var matcher = new TemplateMatcher();
        using var automation = new AutomationService(adb, matcher, log);
        var formation = new AutoFormationService(automation, matcher, log, AutoFormationTemplates.FromConfig(new()),
            (_, _) => Task.CompletedTask, maxPolls: 3);
        var observations = 0;
        var battle = new AutoProgressBattleService(automation, formation, "not-used.png", (_, _, _, _) =>
            Task.FromResult(++observations == 1
                ? SortieFlowResult.ProgressResumePreparation : SortieFlowResult.ProgressStageCompleted));
        Task<AutoProgressBattleResult> Run() => battle.RunAsync("replay", new()
        {
            EmptySlotAction = FormationIssueAction.ContinueSortie,
            TerrainAction = FormationIssueAction.ContinueSortie
        }, WorkStageKind.Expert, _ => { }, default, preparationAlreadyOpened: true);

        var completed = outcome is Outcome.Recovered or Outcome.FirstReady or Outcome.Pressed or Outcome.Expired;
        if (outcome == Outcome.LostReceipt) await Assert.ThrowsAsync<IOException>(Run);
        else Assert.Equal(completed, (await Run()).Completed);
        Assert.Equal(completed ? 2 : 0, observations);
        Assert.Equal(outcome switch
        {
            Outcome.NeverReady => 0,
            Outcome.FirstReady or Outcome.ChangedTeam => 1,
            _ => 2
        }, adb.Attempts.Count);
        if (adb.Attempts.Count == 2)
            Assert.Equal(adb.Attempts[0] + 1, adb.Attempts[1]);
        if (outcome is Outcome.Covered or Outcome.NeverReady or Outcome.ChangedTeam) Assert.Empty(adb.Taps);
        else
        {
            var tap = Assert.Single(adb.Taps);
            Assert.InRange(tap.X, 1672 + shift, 1676 + shift);
            Assert.InRange(tap.Y, 991, 995);
        }
    }
}
