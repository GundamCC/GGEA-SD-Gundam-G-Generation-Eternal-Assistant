using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>挑战轨道的红色选中效果独立于主线黄圈，通关状态和 NEXT 仍从同一帧分别读取。</summary>
public sealed class ChallengeNodeTests
{
    private static StageNodeRecognizer Reader(StageNodeLayout layout, IStageNumberRecognizer numbers)
        => new(new FakeAdbService([]), new TemplateMatcher(), new TestLog(),
            Path.Combine(AppContext.BaseDirectory, "resources/common/templates/stage/node_states"),
            numberRecognizer: numbers, layout: layout);

    // 隔离光圈定位。即使编号可信，缺少唯一的同色光圈也不能确认选关页。
    private sealed class KnownNumber(int? number = 2) : IStageNumberRecognizer
    {
        public void Validate() { }
        public StageNumberRecognition Recognize(ScreenImage screen, Roi roi, int selectedCenterX,
            CancellationToken ct = default) => new(number, number?.ToString() ?? "?", new Roi(selectedCenterX - 12, roi.Y + 10, 24, 49));
    }

    private static ScreenImage Blank() => new()
    {
        Width = 1920, Height = 1080, Bgra = TestImageFactory.CreateBgra(1920, 1080, 0)
    };

    private static void DrawRing(ScreenImage frame, int x, int y, bool yellow = false)
    {
        for (var i = 0; i < 720; i++)
        {
            var angle = Math.PI * i / 360;
            TestImageFactory.PasteColoredBlock(frame.Bgra, frame.Width, 3, 3,
                x + (int)Math.Round(102 * Math.Cos(angle)) - 1,
                y + (int)Math.Round(24 * Math.Sin(angle)) - 1,
                255, yellow ? (byte)230 : (byte)40, 40);
        }
    }

    [Theory]
    [InlineData(410, 835)]
    [InlineData(600, 895)]
    public void OnlyChallengeAcceptsRedSelection(int x, int y)
    {
        using var challenge = Reader(StageNodeLayout.Challenge, new KnownNumber());
        using var main = Reader(StageNodeLayout.Main, new KnownNumber());
        var frame = Blank();
        DrawRing(frame, x, y);
        Assert.True(challenge.HasSelectedNode(frame));
        Assert.False(main.HasSelectedNode(frame));
        DrawRing(frame, x, y, yellow: true);
        Assert.False(challenge.HasSelectedNode(frame));
        Assert.True(main.HasSelectedNode(frame));
    }

    [Fact]
    public void RedBackgroundSingleArcAndCompetingPedestalsAreNotSelection()
    {
        using var challenge = Reader(StageNodeLayout.Challenge, new KnownNumber());
        var frame = Blank();
        Assert.False(challenge.HasSelectedNode(frame));
        TestImageFactory.PasteColoredBlock(frame.Bgra, frame.Width, 300, 80, 450, 855, 255, 45, 45);
        Assert.False(challenge.HasSelectedNode(frame));
        frame = Blank();
        DrawRing(frame, 600, 895);
        TestImageFactory.PasteBlock(frame.Bgra, frame.Width, 120, 60, 600, 865, 0);
        Assert.False(challenge.HasSelectedNode(frame));
        DrawRing(frame, 600, 895);
        DrawRing(frame, 410, 835);
        Assert.False(challenge.HasSelectedNode(frame));
    }

    // 隔离台座证据的变化，使用实际 NEW / CLEAR 字形和测试光圈，编号由 KnownNumber 提供。
    private static byte[] ChallengeFrame(int width, string? badge, int x = 600)
    {
        var frame = Blank();
        DrawRing(frame, x, 895);
        if (badge is not null)
        {
            var image = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
                "resources/common/templates/stage/node_states", badge + ".png")));
            for (var row = 0; row < image.Height; row++)
                Buffer.BlockCopy(image.Bgra, row * image.Width * 4, frame.Bgra,
                    ((row + 850) * frame.Width + x - image.Width / 2) * 4, image.Width * 4);
        }
        return ResolutionReplay.Png(ImageCodec.EncodePng(frame.Bgra, 1920, 1080), width, width * 9 / 16);
    }

    /// <summary>ZZ 普通关 13 的交替状态。只在同一关卡的台座再次独立命中时确认，不在未知帧出击。</summary>
    [Theory]
    [InlineData(1920, "blink", 3)]
    [InlineData(1280, "blink", 3)]
    [InlineData(1920, "moved", 4)]
    [InlineData(1920, "cleared", 4)]
    [InlineData(1920, "twice", 5)]
    public async Task ChallengeChecksCurrentStateAfterInterruption(int width, string interruption, int expectedFrames)
    {
        var visible = ChallengeFrame(width, "new_badge");
        var unknown = ChallengeFrame(width, null);
        var adb = new FakeAdbService(visible);
        if (interruption == "twice") adb.EnqueueScreenshots(unknown);
        adb.EnqueueScreenshots(interruption switch
        {
            "moved" => ChallengeFrame(width, null, 410),
            "cleared" => ChallengeFrame(width, "clear_badge"),
            _ => unknown
        }, visible);
        using var reader = new StageNodeRecognizer(adb, new TemplateMatcher(), new TestLog(),
            Path.Combine(AppContext.BaseDirectory, "resources/common/templates/stage/node_states"),
            (_, _) => Task.CompletedTask, new KnownNumber(13), layout: StageNodeLayout.Challenge);
        var node = await reader.RecognizeSelectedAsync("test", new HardStageEntry { NormalCount = 18, HardCount = 3 });
        Assert.Equal(13, node?.Number);
        Assert.Equal(WorkStageNodeState.Incomplete, node?.State);
        Assert.Equal(expectedFrames, adb.ScreenshotCount);
        Assert.Empty(adb.Taps);
    }

    [Theory]
    [InlineData(false, 13, "未找到唯一的红色选中光圈")]
    [InlineData(true, null, "未识别出关卡编号")]
    [InlineData(true, 13, "已选中 NORMAL 13，未确认通关状态")]
    [InlineData(true, 99, "关卡编号 NORMAL 99 与作品配置不符")]
    public async Task ChallengeNumberAloneNeverConfirmsIncomplete(bool ring, int? number, string issue)
    {
        var blank = ImageCodec.EncodePng(Blank().Bgra, 1920, 1080);
        var adb = new FakeAdbService(ring ? ChallengeFrame(1920, null) : blank);
        var log = new TestLog();
        using var reader = new StageNodeRecognizer(adb, new TemplateMatcher(), log,
            Path.Combine(AppContext.BaseDirectory, "resources/common/templates/stage/node_states"),
            (_, _) => Task.CompletedTask, new KnownNumber(number), layout: StageNodeLayout.Challenge);
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        var progress = new StageProgressReader(auto, reader, log, new(), (_, _) => Task.CompletedTask);
        var work = new HardStageEntry { NormalCount = 18, HardCount = 3 };
        if (ring && number == 13)
        {
            Assert.Null(await reader.RecognizeSelectedAsync("test", work));
            Assert.InRange(adb.ScreenshotCount, 3, 22);
        }
        int before = adb.ScreenshotCount;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            progress.ReadAfterBattleAsync("test", work, default));
        Assert.Contains(issue, failure.Message);
        Assert.Contains("已停止出击", failure.Message);
        Assert.Contains(log.Entries, entry => entry.Message.Contains(issue));
        Assert.Null(reader.LastFailureReason("other"));
        Assert.InRange(adb.ScreenshotCount - before, 3, 22);
        Assert.Empty(adb.Taps);
        Assert.Empty(adb.Swipes);
    }

    /// <summary>隐藏战倒计时可能只剩一帧。残缺提示不能点击，旧帧不能再次提交。</summary>
    [Fact]
    public void ChallengeHiddenBattleRequiresQuestionAndDeclineAndSendsOnce()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "resources/zh-CN/templates/stage/sortie");
        var prompt = Path.Combine(directory, "hidden_prompt.png");
        var decline = Path.Combine(directory, "hidden_decline.png");
        var dialog = new ChallengeHiddenBattle(prompt, decline);
        var matcher = new TemplateMatcher();
        var frame = Blank();
        void Paste(string source, int x, int y)
        {
            var image = ImageCodec.DecodePng(File.ReadAllBytes(source));
            for (var row = 0; row < image.Height; row++)
                Buffer.BlockCopy(image.Bgra, row * image.Width * 4, frame.Bgra,
                    ((y + row) * frame.Width + x) * 4, image.Width * 4);
        }
        Paste(decline, 720, 963);
        Assert.Null(dialog.TakeDecline(matcher, frame, default));
        frame = Blank();
        Paste(prompt, 890, 753);
        Assert.Null(dialog.TakeDecline(matcher, frame, default));
        Paste(decline, 720, 963);
        var button = dialog.TakeDecline(matcher, frame, default);
        Assert.NotNull(button);
        Assert.Equal((776, 984), (button.CenterX, button.CenterY));
        Assert.Null(dialog.TakeDecline(matcher, frame, default));
    }

    /// <summary>可选本机原帧回放，选中已过的第一关时必须保留 NEXT 指向第二关的独立证据。</summary>
    [Fact]
    public void ZetaChallengeReadsSelectedStageAndNextSeparately()
    {
        var directory = Environment.GetEnvironmentVariable("GGEA_TEST_CHALLENGE_DIR");
        if (string.IsNullOrWhiteSpace(directory)) return;
        var work = new HardStageEntry { Id = 2, NormalCount = 15, HardCount = 3 };
        using var numbers = new OnnxStageNumberRecognizer(TapToNextOcrSamples.SharedOcr);
        using var challenge = Reader(StageNodeLayout.Challenge, numbers);
        using var main = Reader(StageNodeLayout.Main, numbers);
        Check("track2.png", 2, WorkStageNodeState.Incomplete, 2);
        Check("cleared.png", 1, WorkStageNodeState.Cleared, 2);
        if (File.Exists(Path.Combine(directory, "next3.png")))
            Check("next3.png", 3, WorkStageNodeState.Incomplete, 3);
        if (File.Exists(Path.Combine(directory, "finish3.png")))
            Check("finish3.png", 3, null, null);

        void Check(string file, int selected, WorkStageNodeState? state, int? next)
        {
            var frame = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(directory, file)));
            Assert.False(main.HasSelectedNode(frame));
            var node = challenge.RecognizeSelected(frame, work);
            Assert.NotNull(node);
            Assert.Equal(new WorkStagePosition(WorkStageKind.Hard, selected, 15 + selected), node.Position);
            if (state is { } expected) Assert.Equal(expected, node.State);
            else Assert.True(node.HasPassed);
            var marker = challenge.RecognizeNext(frame, work);
            if (next is int number)
                Assert.Equal(new WorkStagePosition(WorkStageKind.Hard, number, 15 + number), marker?.Position);
            else Assert.Null(marker);
        }
    }
}
