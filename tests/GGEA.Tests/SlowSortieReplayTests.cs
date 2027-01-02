using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Device;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>用准备页诊断包走真实设备适配层。只替换 ADB 传输，截图归一化和输入坐标换算都由产品完成。</summary>
public sealed class SlowSortieReplayTests
{
    private static string? Archive => Environment.GetEnvironmentVariable("GGEA_TEST_SLOW_SORTIE_ZIP");

    private static byte[] Read(string name, int width = 1920)
    {
        if (Archive is not { Length: > 0 } path)
        {
            var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
            if (name != "final.png")
                DismantleEntryTests.Paste(pixels, "resources/templates/stage/sortie/sortie.png", 1491, 927);
            if (name == "before-click.png")
                TestImageFactory.PasteBlock(pixels, 1920, 200, 220, 375, 290, 220);
            if (name == "final.png")
                TestImageFactory.PasteBlock(pixels, 1920, 200, 220, 690, 290, 200);
            return TestImageFactory.DevicePng(ImageCodec.EncodePng(pixels, 1920, 1080), width);
        }
        using var zip = ZipFile.OpenRead(path);
        using var stream = (zip.GetEntry(name) ?? throw new InvalidDataException(name)).Open();
        using var png = new MemoryStream();
        stream.CopyTo(png);
        return TestImageFactory.DevicePng(png.ToArray(), width);
    }

    [Theory]
    [InlineData(1280, 0)]
    [InlineData(1600, 1100)]
    [InlineData(1920, 2240)]
    [InlineData(2560, 3200)]
    [InlineData(2560, 5300)]
    public async Task SlowCapture_UsesSingleReadyFrameAndSendsOnce(int width, int delayMs)
    {
        var series = Read("before-click.png", width);
        var free = Read("after-click.png", width);
        var ready = Read("frame.png", width);
        var log = new TestLog();
        var taps = new List<(int X, int Y)>();
        var checking = false;
        var reads = 0;
        var transport = new AdbService("adb.exe", log)
        {
            DeviceBytesAsync = async (_, _, ct) =>
            {
                if (!checking) return taps.Count < 2 ? series : free;
                Assert.Equal(1, ++reads);
                // 诊断包回放在真实取图边界注入延迟。无附件的日常回归不等待数秒。
                if (!string.IsNullOrEmpty(Archive)) await Task.Delay(delayMs, ct);
                return ready;
            },
            DeviceTextAsync = (args, _, _) =>
            {
                if (args.Contains("tap")) taps.Add((int.Parse(args[^2]), int.Parse(args[^1])));
                return Task.FromResult("");
            }
        };
        var matcher = new TemplateMatcher();
        using var automation = new AutomationService(new AutomationDevice(transport), matcher, log);
        var service = new AutoFormationService(automation, matcher, log, AutoFormationTemplates.FromConfig(new()),
            (_, _) => Task.CompletedTask, maxPolls: 3);
        var observations = 0;
        var battle = new AutoProgressBattleService(automation, service, "not-used.png", (_, _, _, _) =>
            Task.FromResult(++observations == 1 ? SortieFlowResult.ProgressResumePreparation : SortieFlowResult.ProgressStageCompleted));
        var result = await battle.RunAsync("replay", new(), WorkStageKind.Normal, message =>
        {
            if (message.Contains("正在确认出击按钮")) checking = true;
        }, default, preparationAlreadyOpened: true);
        Assert.True(result.Completed, result.Message);
        Assert.Equal(2, observations);
        Assert.Equal(1, reads);
        var size = new GameResolution(width, width * 9 / 16);
        Assert.Equal(3, taps.Count);
        Assert.Equal(size.ToDevice(145, 445), taps[0]);
        Assert.Equal(size.ToDevice(145, 680), taps[1]);
        var (x, y) = size.ToDevice(1674, 993);
        Assert.InRange(taps[2].X, x - 2, x + 2);
        Assert.InRange(taps[2].Y, y - 2, y + 2);
    }

    public enum Change { Team, Home, MissingCost, LostReceipt, Cancelled, SlowRecognition, Relocated, PauseThenHome }

    [Theory]
    [InlineData(Change.Team)]
    [InlineData(Change.Home)]
    [InlineData(Change.MissingCost)]
    [InlineData(Change.LostReceipt)]
    [InlineData(Change.Cancelled)]
    [InlineData(Change.SlowRecognition)]
    [InlineData(Change.Relocated)]
    [InlineData(Change.PauseThenHome)]
    public async Task PreparedRoster_RejectsChangesAndNeverRetriesUncertainInput(Change change)
    {
        var roster = ImageCodec.DecodePng(Read("after-click.png"));
        var frame = Read(change switch
        {
            Change.Team => "before-click.png",
            Change.Home => "final.png",
            _ => "frame.png"
        });
        var edited = ImageCodec.DecodePng(frame);
        if (change == Change.MissingCost)
        {
            TestImageFactory.PasteBlock(edited.Bgra, 1920, 50, 50, 1587, 994, 20);
            frame = ImageCodec.EncodePng(edited.Bgra, 1920, 1080);
        }
        // 重新定位时标题已经消失，按钮只出现一次，必须使用本次坐标。
        TestImageFactory.PasteBlock(edited.Bgra, 1920, 700, 100, 0, 0, 20);
        for (var y = 916; y < 1070; y++)
        {
            var offset = (y * 1920 + 1475) * 4;
            Buffer.BlockCopy(edited.Bgra, offset, edited.Bgra, offset + 8 * 4, 390 * 4);
        }
        var next = change == Change.PauseThenHome ? Read("final.png") : ImageCodec.EncodePng(edited.Bgra, 1920, 1080);
        var log = new TestLog();
        using var cancel = new CancellationTokenSource();
        var reads = 0;
        var taps = new List<int>();
        var transport = new AdbService("adb.exe", log)
        {
            DeviceBytesAsync = (_, _, _) =>
            {
                if (change == Change.Cancelled) cancel.Cancel();
                reads++;
                return Task.FromResult(reads == 2 && change is Change.Relocated or Change.PauseThenHome ? next : frame);
            },
            DeviceTextAsync = (args, _, _) =>
            {
                if (args.Contains("tap"))
                {
                    taps.Add(int.Parse(args[^2]));
                    if (change == Change.LostReceipt) throw new IOException("回执丢失");
                }
                return Task.FromResult("");
            }
        };
        var device = new AutomationDevice(transport);
        if (change is Change.SlowRecognition or Change.Relocated or Change.PauseThenHome)
            device.ExecutionObserver = new FirstObservation(change, device.PauseGate);
        var matcher = new TemplateMatcher();
        using var automation = new AutomationService(device, matcher, log);
        var service = new AutoFormationService(automation, matcher, log, AutoFormationTemplates.FromConfig(new()),
            (_, _) => Task.CompletedTask, maxPolls: 2);
        Task<(ScreenImage? Frame, string Failure)> Run() =>
            service.TrySendSortieAsync("replay", new(), roster, _ => { }, cancel.Token);

        if (change == Change.LostReceipt) await Assert.ThrowsAsync<IOException>(Run);
        else if (change == Change.Cancelled) await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        else
        {
            var result = await Run();
            Assert.Equal(change is Change.SlowRecognition or Change.Relocated, result.Frame is not null);
            if (change == Change.Team) Assert.Contains("部队已变化", result.Failure);
            if (change == Change.MissingCost) Assert.Contains("消耗栏", result.Failure);
            if (change is Change.Home or Change.PauseThenHome) Assert.Contains("画面已变化", result.Failure);
            if (change == Change.PauseThenHome) Assert.Equal(2, reads);
        }
        if (change == Change.SlowRecognition)
        {
            Assert.Equal(1, reads);
            Assert.InRange(Assert.Single(taps), 1672, 1676);
        }
        else if (change == Change.Relocated)
        {
            Assert.Equal(2, reads);
            Assert.InRange(Assert.Single(taps), 1680, 1684);
        }
        else if (change == Change.LostReceipt)
        {
            Assert.Equal(1, reads);
            Assert.Single(taps);
        }
        else Assert.Empty(taps);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateButton_UsesOneStageBudgetAndKeepsLastObservation(bool appears)
    {
        var roster = ImageCodec.DecodePng(Read("after-click.png"));
        var covered = Read("final.png");
        var ready = Read("frame.png");
        long now = 0;
        var adb = new FakeAdbService(covered)
        {
            ReadActiveTick = () => now,
            ScreenshotProvider = () => appears && now > 20000 ? ready : covered
        };
        var matcher = new TemplateMatcher();
        var log = new TestLog();
        using var automation = new AutomationService(adb, matcher, log);
        var service = new AutoFormationService(automation, matcher, log, AutoFormationTemplates.FromConfig(new()),
            (ms, _) => { now += ms + 10000; return Task.CompletedTask; });
        var result = await service.TrySendSortieAsync("replay", new(), roster, _ => { }, default);
        if (appears)
        {
            Assert.NotNull(result.Frame);
            Assert.Equal(21000, now);
            Assert.Single(adb.Taps);
        }
        else
        {
            Assert.Empty(adb.Taps);
            Assert.Equal(4, adb.ScreenshotCount);
            Assert.Contains("检查超时", result.Failure);
            Assert.Contains("画面已变化", result.Failure);
        }
    }

    private sealed class FirstObservation(Change change, DevicePauseGate gate) : IAdbExecutionObserver
    {
        private int _count;
        public async Task<byte[]> OnScreenshotAsync(string serial, byte[] png, CancellationToken ct)
        {
            // 收图后卡顿 7.5 秒仍可直接发送，超过 10 秒则必须丢弃旧坐标，用新帧重新定位。
            if (++_count == 1)
            {
                if (change == Change.PauseThenHome)
                {
                    gate.Pause();
                    Assert.Equal("paused", gate.State);
                    gate.Resume();
                }
                else await Task.Delay(change == Change.SlowRecognition ? 7500 : 10100, ct);
            }
            return png;
        }
        public void OnInputCompleted(string serial) { }
    }
}
