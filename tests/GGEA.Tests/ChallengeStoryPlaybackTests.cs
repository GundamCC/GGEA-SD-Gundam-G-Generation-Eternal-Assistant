using System.IO;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed partial class AutoProgressFlowTests
{
    /// <summary>开关和勾选使用原控件，两次切换后各有一张旧帧。标题淡出不影响已确认弹窗的后续操作。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StoryPlayback_SetsOffChecksAndConfirmsOnce(bool hard, bool downloadFirst)
    {
        using var scene = new Scene(challenge: true, challengeHiddenBattle: false);
        var download = scene.Frame(("download_hint", 800, 100), ("download", 600, 850), ("cancel", 1000, 850));
        var on = StoryFrame(on: true);
        var off = StoryFrame(title: false);
        var ready = StoryFrame(check: true);
        var end = scene.Frame(("failed", 100, 20));
        var frames = new Queue<byte[]>();
        if (downloadFirst) frames.Enqueue(download);
        foreach (var frame in new[] { on, on, off, off, ready, ready }) frames.Enqueue(frame);
        if (!downloadFirst) frames.Enqueue(download);
        scene.Adb.ScreenshotProvider = () => frames.TryDequeue(out var frame) ? frame : end;
        var actions = new List<int>();
        scene.Adb.TapFailure = (_, _) => { actions.Add(scene.Adb.ScreenshotCount); return null; };

        // 后续第一帧的下载和原有失败保护都必须继续生效，不把设置完成当作通关。
        Assert.Equal(SortieFlowResult.FailureDetected, hard ? await scene.RunHardRewardReturn() : await scene.Run());
        Assert.Equal(downloadFirst ? new[] { 1, 2, 4, 6, 8 } : new[] { 1, 3, 5, 7, 8 }, actions);
        var start = downloadFirst ? 1 : 0;
        Assert.Equal((1302, 455), scene.Adb.Taps[start]);
        Assert.Equal((785, 590), scene.Adb.Taps[start + 1]);
        Assert.Equal((1148, 850), scene.Adb.Taps[start + 2]);
    }

    /// <summary>可选雷电原帧经过与设备相同的归一化入口。没有本机截图时用随包控件验证同样的路径。</summary>
    [Theory]
    [InlineData(1920)]
    [InlineData(1280)]
    public async Task StoryPlayback_AlreadyOffKeepsSwitchAndFinishes(int width)
    {
        using var scene = new Scene(challenge: true);
        var directory = Environment.GetEnvironmentVariable("GGEA_TEST_STORY_PLAYBACK_DIR");
        byte[] Sample(string name, bool check) => TestImageFactory.ThroughResolution(
            string.IsNullOrEmpty(directory) ? StoryFrame(check: check) : File.ReadAllBytes(Path.Combine(directory, name + ".png")), width);
        var before = Sample("before2", false);
        var ready = Sample("selected2", true);
        var frames = new Queue<byte[]>([before, ready, scene.Frame(("story", 1500, 930)), scene.Frame(("title", 200, 20))]);
        scene.Adb.ScreenshotProvider = frames.Dequeue;
        Assert.Equal(SortieFlowResult.ProgressStageCompleted, await scene.Run());
        Assert.Equal(3, scene.Adb.Taps.Count);
        Assert.InRange(scene.Adb.Taps[0].X, 781, 789);
        Assert.InRange(scene.Adb.Taps[0].Y, 586, 594);
        Assert.InRange(scene.Adb.Taps[1].X, 1144, 1152);
        Assert.InRange(scene.Adb.Taps[1].Y, 846, 854);
        Assert.Equal(scene.Center("story", 1500, 930), scene.Adb.Taps[2]);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task StoryPlayback_RequiresChallengeAndTitle(bool challenge, bool title)
    {
        using var scene = new Scene(challenge: challenge);
        var frames = new Queue<byte[]>([StoryFrame(title: title), scene.Frame(("failed", 100, 20))]);
        scene.Adb.ScreenshotProvider = frames.Dequeue;
        Assert.Equal(SortieFlowResult.FailureDetected, await scene.Run());
        Assert.Equal((1670, 980), Assert.Single(scene.Adb.Taps));
    }

    [Fact]
    public async Task StoryPlayback_MissingSwitchNeverClicksCheckboxOrConfirm()
    {
        using var scene = new Scene(challenge: true);
        var dialog = ImageCodec.DecodePng(StoryFrame());
        TestImageFactory.PasteBlock(dialog.Bgra, 1920, 300, 130, 1150, 390, 192);
        var frame = ImageCodec.EncodePng(dialog.Bgra, 1920, 1080);
        var frames = new Queue<byte[]>([frame, frame, scene.Frame(("failed", 100, 20))]);
        scene.Adb.ScreenshotProvider = frames.Dequeue;
        Assert.Equal(SortieFlowResult.FailureDetected, await scene.Run());
        Assert.Equal((1670, 980), Assert.Single(scene.Adb.Taps));
    }

    [Fact]
    public async Task StoryPlayback_CheckedSkipsBothTogglesAndWaitsForEnabledConfirm()
    {
        using var scene = new Scene(challenge: true);
        var frames = new Queue<byte[]>([StoryFrame(check: true, confirm: false), StoryFrame(check: true),
            scene.Frame(("failed", 100, 20))]);
        scene.Adb.ScreenshotProvider = frames.Dequeue;
        Assert.Equal(SortieFlowResult.FailureDetected, await scene.Run(watchEntry: true));
        Assert.Equal(new[] { (1148, 850), (1670, 980) }, scene.Adb.Taps);
    }

    private static byte[] StoryFrame(bool on = false, bool check = false, bool title = true, bool confirm = true)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 192);
        void Paste(string path, int x, int y)
        {
            var image = ImageCodec.DecodePng(File.ReadAllBytes(ConfigService.ResolvePath($"resources/templates/{path}.png")));
            for (var row = 0; row < image.Height; row++)
                Buffer.BlockCopy(image.Bgra, row * image.Width * 4, pixels, ((y + row) * 1920 + x) * 4, image.Width * 4);
        }
        if (title) Paste("stage/sortie/story_playback_title", 831, 215);
        Paste("stage/event/limited_time_event/medal_settings_animation_" + (on ? "on" : "off"), 1182, 412);
        Paste("develop/button/warning_" + (check ? "checked" : "unchecked"), 747, 555);
        if (confirm) Paste("common/button_confirm", 966, 789);
        return ImageCodec.EncodePng(pixels, 1920, 1080);
    }
}
