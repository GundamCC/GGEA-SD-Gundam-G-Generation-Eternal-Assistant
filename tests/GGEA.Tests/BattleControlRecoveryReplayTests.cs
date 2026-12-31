using System.IO;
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
        // 保持 SaveAutoToggleEvidence 裁图原点，归一化后使用生产 ROI 与字形识别器。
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
        var hits = await Replay(scene, (on, 0), (off, 1), (hidden, 2), (off, 6), (off, 5),
            (on, 1), (off, 1), (hidden, 2), (on, 2));
        Assert.Equal(new[] { (2, 1712, 50), (7, 1712, 50) }, hits);
        Assert.Equal(2, scene.Log.Entries.Count(e => e.Message.Contains("二倍速点击后复查：颜色确认已开启")));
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
