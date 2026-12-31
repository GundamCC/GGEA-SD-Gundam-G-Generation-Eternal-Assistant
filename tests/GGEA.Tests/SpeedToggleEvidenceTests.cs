using System.IO;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using Scene = GGEA.Tests.AutoProgressFlowTests.Scene;

namespace GGEA.Tests;

public sealed class SpeedToggleEvidenceTests
{
    [Fact]
    public async Task Progress_SavesOnlyTheAuthorizingSpeedRegionBeforeInputAndRotatesSixSlots()
    {
        using var scene = new Scene(replayFrameMs: 500);
        var clock = new ManualProgressTime();
        var directory = Path.Combine(ConfigService.UserDirectory, "logs", "speed");
        var prefix = $"speed-{Environment.ProcessId}-";
        var slots = Enumerable.Range(1, 6).Select(n => Path.Combine(directory, $"{prefix}{n}.png")).ToArray();
        static byte[]? Read(string path) => File.Exists(path) ? File.ReadAllBytes(path) : null;
        // 测试进程也会跑其它战斗回放，轮换从当前槽位继续，结束后还原本用例进入前的内容。
        var originals = slots.Select(Read).ToArray();
        int[] widths = [1280, 1600, 1920, 2560, 1280, 1600, 1920];
        var frames = new List<(byte[] Image, int Seconds)> { (scene.Frame(), 0) };
        var on = scene.Frame(("speed_on", 1630, 14));
        var off = scene.Frame(("speed_off", 1630, 14));
        foreach (var width in widths)
        {
            // 各次授权帧的双箭头位置都不同，排除误用第一张灰色截图、重拍或复用旧文件。
            var current = scene.Frame(("speed_off", 1632 + frames.Count, 14));
            frames.Add((TestImageFactory.ThroughResolution(on, width), 1));
            frames.Add((TestImageFactory.ThroughResolution(off, width), 1));
            frames.Add((TestImageFactory.ThroughResolution(current, width), 5));
        }
        frames.Add((on, 1));
        frames.Add((scene.Frame(("story", 1500, 930)), 1));
        var stage = scene.Frame(("title", 200, 20));
        int index = 0, clicks = 0, firstSlot = -1;
        scene.Adb.ScreenshotProvider = () =>
        {
            if (index >= frames.Count) return stage;
            if (index == 3) // 隐藏、已开和单帧相反读数均无权留下点击证据。
                for (int i = 0; i < slots.Length; i++) Assert.Equal(originals[i], Read(slots[i]));
            var (image, seconds) = frames[index++];
            clock.Advance(seconds);
            return image;
        };
        scene.Adb.TapFailure = (x, y) =>
        {
            if ((x, y) == scene.Center("story", 1500, 930)) return null;
            Assert.Equal((1712, 50), (x, y));
            Assert.Equal(4 + 3 * clicks, index);
            var logs = scene.Log.Entries.Where(e => e.Message.Contains(prefix)).ToArray();
            Assert.Equal(clicks + 1, logs.Length);
            var message = logs[^1].Message;
            Assert.Contains("Off", message);
            var slot = Array.FindIndex(slots, p => message.Contains(p));
            Assert.InRange(slot, 0, 5);
            if (clicks == 0) firstSlot = slot;
            Assert.Equal((firstSlot + clicks) % 6, slot);
            var actual = ImageCodec.DecodePng(File.ReadAllBytes(slots[slot]));
            Assert.Equal((300, 115), (actual.Width, actual.Height));
            var source = ImageCodec.DecodePng(frames[index - 1].Image);
            for (var row = 0; row < actual.Height; row++)
            {
                var expected = source.Bgra.AsSpan((row * source.Width + 1620) * 4, 300 * 4);
                Assert.True(expected.SequenceEqual(actual.Bgra.AsSpan(row * 300 * 4, 300 * 4)));
            }
            clicks++;
            return null;
        };
        try
        {
            Assert.Equal(SortieFlowResult.ProgressStageCompleted, await scene.Run(recoveryTime: clock, detectHome: false));
            Assert.Equal(7, clicks);
            Assert.Equal(7, scene.Log.Entries.Count(e => e.Message.Contains(prefix)));
        }
        finally
        {
            for (int i = 0; i < slots.Length; i++)
            {
                if (originals[i] is { } previous) File.WriteAllBytes(slots[i], previous);
                else File.Delete(slots[i]);
            }
        }
    }
}
