using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

public class EventPhaseRecoveryTests
{
    private static byte[] Frame(string name) =>
        File.ReadAllBytes(ConfigService.ResolvePath($"Fixtures/Navigation/{name}.png"));

    // 本地可传入 MuMu 归一化故障帧。常规回放只保留三个控件，使用随包的真实素材。
    private static byte[] BattleList(string phase = "second")
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_PHASE_BATTLE");
        if (phase == "second" && !string.IsNullOrWhiteSpace(path)) return File.ReadAllBytes(path);
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        void Paste(string file, Rect area)
        {
            using var source = Cv2.ImDecode(File.ReadAllBytes(ConfigService.ResolvePath(file)), ImreadModes.Color);
            using var target = new Mat(image, area);
            Cv2.Resize(source, target, target.Size(), interpolation: InterpolationFlags.Area);
        }
        Paste("resources/templates/stage/history_back.png", new(80, 27, 84, 43));
        Paste(FierceEnemyProgressRecognizer.ChallengeTemplate, new(1584, 381, 253, 72));
        Paste($"resources/templates/stage/event/limited_time_event/phase_{phase}_label.png", new(282, 909, 79, 39));
        return image.ToBytes(".png");
    }

    private static byte[] Hide(byte[] png, Roi area)
    {
        var frame = ImageCodec.DecodePng(png);
        TestImageFactory.PasteBlock(frame.Bgra, frame.Width, area.Width, area.Height, area.X, area.Y, 0);
        return ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height);
    }

    [Fact]
    public async Task SecondSwitchThenContinuationAndBattleListReturnsOnceAndRechecksStory()
    {
        var first = Frame("story-phase-first");
        var second = Frame("story-phase-second");
        var battle = BattleList();
        var titleOnly = Hide(Frame("shared-entry-story"), new(292, 602, 104, 59));
        var next = SortieTapToNextSamples.CreateFrame(y: 840);
        var device = new FakeAdbService(first);
        // 首次切期无响应，第二次切期接近超时才出现战斗列表。返回后有旧帧和先于标题的孤立期别。
        byte[][] frames = [first, first, first, next, battle, battle, second, titleOnly, first, second];
        device.ScreenshotProvider = () => frames[device.ScreenshotCount - 1];
        device.ReadActiveTick = () => device.ScreenshotCount switch
        {
            < 2 => 0, < 5 => 20_000, 5 => 39_999, _ => 41_000
        };
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        await new EventStagesService(automation, "test").SelectPhaseAsync("second", default);
        Assert.Equal(frames.Length, device.ScreenshotCount);
        Assert.Equal(4, device.Taps.Count);
        Assert.Equal((498, 801), device.Taps[0]);
        Assert.Equal((498, 801), device.Taps[1]);
        Assert.InRange(device.Taps[2].X, 850, 1070);
        Assert.Equal((122, 48), device.Taps[3]);
    }

    [Fact]
    public async Task UnrelatedOrIncompleteBattleListNeverAuthorizesBack()
    {
        var battle = BattleList();
        var device = new FakeAdbService(battle);
        var frames = new Queue<byte[]>([battle, Frame("story-phase-first"), BattleList("first"),
            Hide(battle, new(1510, 326, 354, 150)), Hide(battle, new(0, 0, 225, 112)),
            Hide(battle, new(269, 900, 104, 59)), Frame("story-phase-second")]);
        device.ScreenshotProvider = frames.Dequeue;
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        await new EventStagesService(automation, "test").SelectPhaseAsync("second", default);
        Assert.Empty(frames);
        Assert.Equal((498, 801), Assert.Single(device.Taps));
    }

    [Fact]
    public async Task SingleFrameBackAndStoryTitleAreEnoughForFirstHalf()
    {
        var device = new FakeAdbService(Frame("story-phase-second"));
        var frames = new Queue<byte[]>([Frame("story-phase-second"), BattleList("first"),
            Hide(Frame("shared-entry-story"), new(292, 602, 104, 59)), Frame("story-phase-first")]);
        device.ScreenshotProvider = frames.Dequeue;
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        await new EventStagesService(automation, "test").SelectPhaseAsync("first", default);
        Assert.Empty(frames);
        Assert.Equal([(207, 801), (122, 48)], device.Taps);
    }
}
