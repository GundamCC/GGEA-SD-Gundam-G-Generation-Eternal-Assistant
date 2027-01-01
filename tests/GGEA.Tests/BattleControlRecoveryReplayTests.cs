using System.IO;
using GGEA.App.Device;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using Scene = GGEA.Tests.AutoProgressFlowTests.Scene;

namespace GGEA.Tests;

/// <summary>通过正式单关轮询回放战斗开关。用户局部截图只在本机读取，不随工程分发。</summary>
public sealed class BattleControlRecoveryReplayTests
{
    private const string AutoDirectory = "GGEA_TEST_AUTO_DIR";

    private sealed class ReplayTheoryAttribute : TheoryAttribute
    {
        public ReplayTheoryAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AutoDirectory)))
                Skip = $"本机回放需设置 {AutoDirectory}";
        }
    }

    private static byte[] AutoCrop(int index, int width)
    {
        var path = Path.Combine(Environment.GetEnvironmentVariable(AutoDirectory)!, $"auto-57624-{index}.png");
        var crop = ImageCodec.DecodePng(File.ReadAllBytes(path));
        Assert.Equal((120, 70), (crop.Width, crop.Height));
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 0);
        // 保持 AUTO 留证裁图原点，归一化后使用生产 ROI 与字形识别器。
        for (var y = 0; y < crop.Height; y++)
            Buffer.BlockCopy(crop.Bgra, y * crop.Width * 4, pixels, ((y + 15) * 1920 + 1448) * 4, crop.Width * 4);
        return TestImageFactory.ThroughResolution(ImageCodec.EncodePng(pixels, 1920, 1080), width);
    }

    // 用实际点击发生的帧验证顺序。故事和返回页仅提供结束条件，不能凭战斗已恢复就报告通关。
    private static async Task<List<(int Frame, int X, int Y)>> Replay(Scene scene, params (byte[] Image, int Seconds)[] frames)
    {
        var clock = new ManualProgressTime();
        var hits = new List<(int, int, int)>();
        var index = 0;
        var story = scene.Frame(("story", 1500, 930));
        var stage = scene.Frame(("title", 200, 20));
        scene.Adb.ScreenshotProvider = () =>
        {
            if (index >= frames.Length) return ++index == frames.Length + 1 ? story : stage;
            var (image, seconds) = frames[index++];
            clock.Advance(seconds);
            return image;
        };
        scene.Adb.TapFailure = (x, y) => { hits.Add((index, x, y)); return null; };
        Assert.Equal(SortieFlowResult.ProgressStageCompleted, await scene.Run(recoveryTime: clock, detectHome: false));
        var end = scene.Center("story", 1500, 930);
        Assert.Equal((frames.Length + 1, end.X, end.Y), hits.Last());
        hits.RemoveAt(hits.Count - 1);
        Assert.DoesNotContain(scene.Log.Entries, e => e.Message.Contains("连续 2 分钟"));
        return hits;
    }

    // 识别和物理输入之间游戏继续运行。设备预检独立于业务轮询，不允许为补点多取一张业务截图。
    private sealed class GuardedDevice() : FakeAdbService([]), INavigationTapGuard
    {
        public Queue<byte[]> BeforeInput { get; } = new();

        public async Task<bool> TryTapNavigationAsync(string serial, int x, int y, long expiresAt,
            Func<ScreenImage, bool> pageStillVisible, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!pageStillVisible(ImageCodec.DecodePng(BeforeInput.Dequeue()))) return false;
            await TapAsync(serial, x, y, ct);
            return true;
        }
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task ProgressInput_DialogEndsBeforeMenuOrControlTap_CancelsOnlyStaleActions(int width)
    {
        var device = new GuardedDevice();
        using var scene = new Scene(replayFrameMs: 500, device: device);
        byte[] Frame(string name, int x, int y) =>
            TestImageFactory.ThroughResolution(scene.Frame((name, x, y)), width);
        var menu = Frame("menu", 1603, 12);
        var on = Frame("speed_on", 1630, 14);
        var off = Frame("speed_off", 1630, 14);
        var close = Frame("auto_close", 1425, 10);
        var auto = Frame("auto_all", 1425, 10);
        var hidden = scene.Frame();
        // 前三次 MENU 在点击前已经切到开关或转场。第四次仅菜单外的背景变化，立即执行。
        var stillMenu = TestImageFactory.ThroughResolution(
            scene.Frame(("menu", 1603, 12), ("auto_all", 1425, 10)), width);
        foreach (var preflight in new[] { on, off, hidden, stillMenu, auto, hidden, close, menu, on, hidden, off })
            device.BeforeInput.Enqueue(preflight);
        var hits = await Replay(scene, (menu, 0), (menu, 1), (menu, 1), (menu, 1),
            (close, 1), (close, 1), (close, 1), (off, 1), (off, 1), (off, 1), (off, 1));

        Assert.Empty(device.BeforeInput);
        Assert.Equal(new[] { 4, 7, 11 }, hits.Select(hit => hit.Frame));
        Assert.InRange(hits[0].X, 1700, 1705);
        Assert.InRange(hits[0].Y, 47, 52);
        Assert.Equal((7, 1508, 50), hits[1]);
        Assert.Equal((11, 1712, 50), hits[2]);
    }

    [ReplayTheory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task ConfirmedBlueThenSustainedEnemy_CorrectsEachModeOnce(int width)
    {
        using var scene = new Scene(replayFrameMs: 500);
        var all = TestImageFactory.ThroughResolution(scene.Frame(("auto_all", 1425, 10), ("speed_on", 1630, 14)), width);
        var enemy = AutoCrop(1, width);
        var close = AutoCrop(2, width);
        // 红色冲突满五秒才纠正。点击后分别保留原红色、灰色截图，残帧都不能追加切换。
        var hits = await Replay(scene, (all, 0), (enemy, 1), (enemy, 4), (enemy, 1),
            (enemy, 5), (close, 1), (close, 5), (all, 1));
        Assert.Equal(new[] { (4, 1508, 50), (6, 1508, 50) }, hits);
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task SpeedOffHiddenAndStale_OnlyNewConfirmedCycleAuthorizesAnotherTap(int width)
    {
        using var scene = new Scene(replayFrameMs: 500);
        var on = TestImageFactory.ThroughResolution(scene.Frame(("speed_on", 1630, 14)), width);
        var off = TestImageFactory.ThroughResolution(scene.Frame(("speed_off", 1630, 14)), width);
        var hidden = scene.Frame();
        // 首次明确关闭立即开启。旧帧或动画结束时残留的灰色都不能重发。
        // 确认开启后，单帧灰色不能切换，隐藏前的观察时间也不能累计到下一段灰色中。
        var hits = await Replay(scene, (off, 0), (off, 5), (hidden, 2), (off, 6), (on, 1),
            (off, 1), (hidden, 2), (off, 6), (off, 4), (off, 1), (off, 5), (on, 1));
        Assert.Equal(new[] { (1, 1712, 50), (10, 1712, 50) }, hits);
        Assert.Equal(2, scene.Log.Entries.Count(e => e.Message.Contains("二倍速点击后复查：颜色确认已开启")));
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task AutoClosedAtEntry_ThenOnlySustainedGrayAfterBlueCanToggleAgain(int width)
    {
        using var scene = new Scene(replayFrameMs: 500);
        var all = TestImageFactory.ThroughResolution(scene.Frame(("auto_all", 1425, 10)), width);
        var close = TestImageFactory.ThroughResolution(scene.Frame(("auto_close", 1425, 10)), width);
        var enemy = TestImageFactory.ThroughResolution(scene.Frame(("auto_enemy", 1425, 10)), width);
        // 红转灰但尚未操作时，不能把两种模式的时间相加。失去字形时同样中断冲突。
        var hits = await Replay(scene, (close, 0), (close, 5), (all, 1), (enemy, 1), (close, 5),
            (scene.Frame(), 1), (close, 6), (close, 4), (close, 1), (close, 6), (all, 1));
        Assert.Equal(new[] { (1, 1508, 50), (9, 1508, 50) }, hits);
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task ConfirmedControls_TransientGrayAroundStoryOnlyClicksSkip(int width)
    {
        using var scene = new Scene(replayFrameMs: 500);
        var enabled = TestImageFactory.ThroughResolution(scene.Frame(("auto_all", 1425, 10), ("speed_on", 1630, 14)), width);
        var gray = TestImageFactory.ThroughResolution(scene.Frame(("auto_close", 1425, 10), ("speed_off", 1630, 14)), width);
        var skip = TestImageFactory.ThroughResolution(scene.Frame(("skip", 1603, 356)), width);
        // 按反馈的相对时间还原灰色、SKIP、按钮消失和再次变灰。剧情也必须独立切断前一次观察。
        var hits = await Replay(scene, (enabled, 0), (gray, 1), (skip, 4), (scene.Frame(), 3), (gray, 7),
            (enabled, 1), (gray, 5), (skip, 4), (gray, 1), (enabled, 1));
        Assert.Equal(new[] { 3, 8 }, hits.Select(hit => hit.Frame));
        Assert.All(hits, hit =>
        {
            Assert.InRange(hit.X, 1700, 1704);
            Assert.InRange(hit.Y, 389, 393);
        });
    }

    [Fact]
    public async Task StoryInput_RemembersEnabledModesVisibleOnlyOnTheInputFrame()
    {
        using var scene = new Scene(replayFrameMs: 500);
        var menu = scene.Frame(("menu", 1700, 10), ("auto_all", 1425, 10));
        var grayMenu = scene.Frame(("menu", 1700, 10), ("auto_close", 1425, 10));
        var skip = scene.Frame(("skip", 1603, 356), ("speed_on", 1630, 14));
        var gray = scene.Frame(("speed_off", 1630, 14), ("auto_close", 1425, 10));
        var hits = await Replay(scene, (menu, 0), (grayMenu, 1), (skip, 1), (gray, 1));
        var menuCenter = scene.Center("menu", 1700, 10);
        var skipCenter = scene.Center("skip", 1603, 356);
        Assert.Equal(new[] { (1, menuCenter.Item1, menuCenter.Item2), (3, skipCenter.Item1, skipCenter.Item2) }, hits);
    }

    [Fact]
    public async Task UncertainColor_InterruptsBothConflictsEvenWhenGlyphsRemain()
    {
        using var scene = new Scene(replayFrameMs: 500);
        var enabled = scene.Frame(("auto_all", 1425, 10), ("speed_on", 1630, 14));
        var gray = scene.Frame(("auto_close", 1425, 10), ("speed_off", 1630, 14));
        var frame = ImageCodec.DecodePng(gray);
        // 沿用两个识别器已有的异常颜色用例，保留真实字形。颜色不明与按钮消失都要中断计时。
        for (var y = 15; y < 85; y++)
        for (var x = 1448; x < 1796; x++)
        {
            var i = (y * frame.Width + x) * 4;
            var p = frame.Bgra;
            if (x < 1568)
            {
                p[i] = (byte)Math.Max(0, p[i] - 22);
                p[i + 1] = (byte)Math.Max(0, p[i + 1] - 22);
                p[i + 2] = (byte)Math.Min(255, p[i + 2] + 45);
            }
            else if (x >= 1630 && !(p[i] >= 200 && p[i + 1] >= 200 && p[i + 2] >= 90))
            {
                p[i] = 60;
                p[i + 1] = 60;
                p[i + 2] = 180;
            }
        }
        var uncertain = ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height);
        Assert.Empty(await Replay(scene, (enabled, 0), (gray, 1), (uncertain, 4), (gray, 1), (enabled, 1)));
        Assert.Contains(scene.Log.Entries, entry => entry.Message.Contains("AUTO 字形但状态证据不足"));
    }

    [Fact]
    public async Task RedLightOrTransientEnemyAfterBlue_NoBattleControlTap()
    {
        using var scene = new Scene(replayFrameMs: 500);
        var all = scene.Frame(("auto_all", 1425, 10), ("speed_on", 1630, 14));
        var red = scene.Frame(("auto_enemy", 1425, 10));
        var light = TestImageFactory.CreateBgra(1920, 1080, 0);
        TestImageFactory.PasteColoredBlock(light, 1920, 120, 70, 1448, 15, 216, 44, 42);
        var glow = ImageCodec.EncodePng(light, 1920, 1080);
        Assert.Empty(await Replay(scene, (all, 0), (red, 1), (glow, 8), (red, 1), (all, 1)));
    }
}
