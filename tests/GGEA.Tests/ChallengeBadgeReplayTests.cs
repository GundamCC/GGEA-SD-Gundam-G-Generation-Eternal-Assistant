using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>挑战末关的红色光圈会染到 COMPLETE 上方的台座，不能因此丢掉已通关证据。</summary>
public sealed class ChallengeBadgeReplayTests
{
    private static readonly string Templates = ConfigService.ResolvePath(new AppConfig().StageNodeTemplateDirectory);

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task ZetaHardThree_CreditsOneBattleAndFinishesWithoutRetry(int width)
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_CHALLENGE_BADGE_ZIP");
        if (string.IsNullOrWhiteSpace(path)) return;
        using var zip = ZipFile.OpenRead(path);
        byte[] Frame(string name)
        {
            using var stream = (zip.GetEntry(name) ?? throw new InvalidDataException(name)).Open();
            using var png = new MemoryStream();
            stream.CopyTo(png);
            return TestImageFactory.ThroughResolution(png.ToArray(), width);
        }

        var first = Frame("frame.png");
        var frames = new Queue<byte[]>([first, Frame("recovery.png")]);
        var adb = new FakeAdbService(first) { ScreenshotProvider = frames.Dequeue };
        var log = new TestLog();
        using var numbers = new OnnxStageNumberRecognizer(TapToNextOcrSamples.SharedOcr);
        using var nodes = new StageNodeRecognizer(adb, new TemplateMatcher(), log, Templates,
            (_, _) => Task.CompletedTask, numbers, layout: StageNodeLayout.Challenge);
        using var automation = new AutomationService(adb, new TemplateMatcher(), log);
        var reader = new StageProgressReader(automation, nodes, log, new(), (_, _) => Task.CompletedTask);
        var main = new HardStagesService(log).Load(ConfigService.ResolvePath("resources/hard_stages.json"));
        var zeta = ChallengeStageCatalog.Load().CreateWorks(main.HardStages).Single(work => work.Id == 2);
        var before = new StageNodeRecognition(790, 835, WorkStageKind.Hard, 3, WorkStageNodeState.Incomplete,
            new(WorkStageKind.Hard, 3, 18), "HARD 3");
        int battles = 0;
        // 包内两帧均为战后实际画面。只模拟本次已经发生的战斗，后续计数与停战由生产队列决定。
        var runner = new AutoProgressRunner((_, _) => Task.FromResult(before), async (work, token) =>
        {
            var result = await reader.ReadAfterBattleAsync("replay", work, token, before);
            Assert.Equal(before.Position, result.Position);
            Assert.Equal(WorkStageNodeState.Completed, result.State);
            return result;
        }, (_, _) =>
        {
            Assert.Equal(1, ++battles);
            return Task.FromResult(new AutoProgressBattleResult(true, "已返回选择关卡"));
        });
        var progress = await runner.RunAsync([zeta], _ => { }, default);
        Assert.True(progress.Completed, progress.Message);
        Assert.Equal((1, 1, 1), (battles, progress.CompletedWorks, progress.CompletedStages));
        Assert.Empty(frames);
        Assert.Empty(adb.Taps);
        Assert.Empty(adb.Swipes);
        // 原图同排 HARD 1 只有 CLEAR，不能被当成 COMPLETE。
        Assert.Equal(WorkStageNodeState.Cleared, nodes.RecognizeState(
            ImageCodec.DecodePng(first), new Roi(290, 750, 240, 175), WorkStageKind.Hard));
    }

    [Fact]
    public void ChallengeBadge_UsesCurrentSlotLettersAndPreservesLockPriority()
    {
        using var nodes = new StageNodeRecognizer(new FakeAdbService([]), new TemplateMatcher(), new TestLog(),
            Templates, layout: StageNodeLayout.Challenge);
        var screen = new ScreenImage { Width = 1920, Height = 1080, Bgra = TestImageFactory.CreateBgra(1920, 1080, 0) };
        var area = new Roi(670, 750, 240, 175);
        WorkStageNodeState Read() => nodes.RecognizeState(screen, area, WorkStageKind.Hard);
        void Red() => TestImageFactory.PasteColoredBlock(screen.Bgra, 1920, 240, 175, 670, 750, 175, 50, 55);
        void Paste(string name, int x, int y, int skip = 0)
        {
            var stamp = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(Templates, name + ".png")));
            for (var row = skip; row < stamp.Height; row++)
                Buffer.BlockCopy(stamp.Bgra, row * stamp.Width * 4, screen.Bgra,
                    ((y + row) * screen.Width + x - stamp.Width / 2) * 4, stamp.Width * 4);
        }

        Red();
        Paste("complete_badge", 790, 815, skip: 18);
        Assert.Equal(WorkStageNodeState.Completed, Read());
        Paste("hard_base_lock_glyph", 790, 780);
        Assert.Equal(WorkStageNodeState.Locked, Read());
        Red();
        Paste("clear_badge", 790, 830);
        Assert.Equal(WorkStageNodeState.Cleared, Read());
        Red();
        Paste("hard_base", 790, 790);
        Assert.Equal(WorkStageNodeState.Incomplete, Read());

        // 相邻台座已完成，本槽仅有对勾和没有字形的青色块，不应授权完成。
        Red();
        Paste("complete_badge", 600, 875);
        Paste("complete_badge", 790, 815, skip: 18);
        TestImageFactory.PasteColoredBlock(screen.Bgra, 1920, 121, 33, 753, 833, 75, 210, 220);
        Assert.Equal(WorkStageNodeState.Unknown, Read());
    }
}
