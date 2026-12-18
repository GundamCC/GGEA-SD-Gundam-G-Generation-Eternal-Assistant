using System.IO;
using System.IO.Compression;
using System.Text.Json;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.UI;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

public class EventStagesDailyTests
{
    [Theory]
    [InlineData("top", "first", 0, 0)]
    [InlineData("top", "second", 1, null)]
    [InlineData("bottom", "first", null, 0)]
    [InlineData("bottom", "second", 1, 10)]
    public async Task DailyRewardsIdentifyPhaseWithoutMissionText(string view, string phase, int? once, int? ten)
    {
        var png = File.ReadAllBytes(ConfigService.ResolvePath($"Fixtures/Navigation/daily-reward-{view}.png"));
        var frame = ImageCodec.DecodePng(png);
        var activity = LimitedEventDefinition.Load().Single(e => e.Phase == phase);
        using var automation = new AutomationService(new FakeAdbService(png), new TemplateMatcher(), new TestLog());
        var service = new EventStagesService(automation, "test", activity);
        Assert.Equal(once, service.ReadRewardProgress(frame, activity.DailyRewardSet!, 1, default));
        Assert.Equal(ten, await service.ReadDailyTenCountAsync(frame, default));
    }

    [Fact]
    public async Task DailyRewardsAt720pReadOnlyTheSelectedPhaseWithoutScrolling()
    {
        byte[] Frame(string view) => ResolutionReplay.Png(
            File.ReadAllBytes(ConfigService.ResolvePath($"Fixtures/Navigation/daily-reward-{view}.png")), 1280, 720);
        var top = Frame("top");
        var bottom = Frame("bottom");
        var device = new FakeAdbService(top);
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        var activity = LimitedEventDefinition.Load().Single(e => e.Phase == "second");
        var service = new EventStagesService(automation, "test", activity);
        // 顶部只有前半的券，不能据此判定后半为零。滚到底部后，后半两行都已完成。
        Assert.Null(await service.ReadDailyTenCountAsync(ImageCodec.DecodePng(top), default));
        var frames = new Queue<byte[]>([bottom, bottom]);
        device.ScreenshotProvider = frames.Dequeue;
        Assert.Equal(1, await service.ReadMissionProgressAsync(default, 1));
        Assert.Equal(10, await service.ReadMissionProgressAsync(default));
        Assert.Empty(frames);
        Assert.Empty(device.Swipes);
        Assert.Empty(device.Taps);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task DailyRewardScrollRevealsSecondHalfTicket(int staleFrames)
    {
        byte[] Frame(string view) => File.ReadAllBytes(ConfigService.ResolvePath($"Fixtures/Navigation/daily-reward-{view}.png"));
        var top = Frame("top");
        var bottom = Frame("bottom");
        var device = new FakeAdbService(top);
        device.ScreenshotProvider = () => device.Swipes.Count == 0 || staleFrames-- > 0 ? top : bottom;
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        var activity = LimitedEventDefinition.Load().Single(e => e.Phase == "second");
        Assert.Equal(10, await new EventStagesService(automation, "test", activity).ReadMissionProgressAsync(default));
        Assert.Equal((1240, 775, 1240, 355, 500), Assert.Single(device.Swipes));
        Assert.Empty(device.Taps);
    }

    // 历史回放中的海报和左栏都属于 G-Unit，独立于用户本期的活动目录。
    private static readonly LimitedEventDefinition ListFixtureActivity = new(1, "G-Unit", 7, 0, 3, 1, "logo_l_series_2170");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialRewardIsRecheckedBeforeAuthorizingMoreAp(bool tabFades)
    {
        var old = File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/daily-reward-top.png"));
        var current = ImageCodec.DecodePng(old);
        TestImageFactory.PasteColoredBlock(current.Bgra, 1920, 230, 9, 1048, 525, 117, 177, 252);
        if (tabFades) TestImageFactory.PasteColoredBlock(current.Bgra, 1920, 165, 75, 896, 94, 0, 0, 0);
        var updated = ImageCodec.EncodePng(current.Bgra, current.Width, current.Height);
        int reads = 0;
        var device = new FakeAdbService(updated) { ScreenshotProvider = () => ++reads == 1 ? old : updated };
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        var activity = LimitedEventDefinition.Load().Single(e => e.Phase == "first");
        Assert.Equal(10, await new EventStagesService(automation, "test", activity).ReadMissionProgressAsync(default));
        Assert.Equal(2, reads);
        Assert.Empty(device.Swipes);
        Assert.Empty(device.Taps);
    }

    [Fact]
    public async Task PhaseLabelBehindContinuationCannotAuthorizeEntry()
    {
        var story = File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/story-phase-first.png"));
        var covered = ImageCodec.DecodePng(story);
        var overlay = ImageCodec.DecodePng(SortieTapToNextSamples.CreateFrame(y: 840));
        Buffer.BlockCopy(overlay.Bgra, 780 * 1920 * 4, covered.Bgra, 780 * 1920 * 4, 300 * 1920 * 4);
        var device = new FakeAdbService(story);
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        var activity = LimitedEventDefinition.Load().Single(e => e.Phase == "first");
        var confirmed = await new EventStagesService(automation, "test", activity).ConfirmEntryPhaseAsync(covered, default);
        Assert.NotSame(covered, confirmed);
        Assert.InRange(Assert.Single(device.Taps).Y, 780, 900);
    }

    [Theory]
    [InlineData("first", "second", 498)]
    [InlineData("second", "first", 207)]
    [InlineData("first", "first", 0)]
    [InlineData("second", "second", 0)]
    public async Task StoryPhaseUsesCurrentFrameAndConfirmsSelection(string initial, string target, int x)
    {
        byte[] Frame(string phase) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            $"Fixtures/Navigation/story-phase-{phase}.png"));
        var before = Frame(initial);
        var after = Frame(target);
        var device = new FakeAdbService(before);
        int reads = 0;
        device.ScreenshotProvider = () => ++reads == 1 ? before : after;
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        await new EventStagesService(automation, "test").SelectPhaseAsync(target, default);
        if (x == 0) Assert.Empty(device.Taps);
        else Assert.Equal((x, 801), Assert.Single(device.Taps));
        Assert.Equal(x == 0 ? 1 : 2, reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoryPhaseRetriesOnlyAfterFreshEvidence(bool firstTapDropped)
    {
        // 允许本机直接回放故障原帧，常规测试只依赖仓库内的期别裁图。
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_STORY_FIRST");
        var before = File.ReadAllBytes(string.IsNullOrWhiteSpace(path)
            ? ConfigService.ResolvePath("Fixtures/Navigation/story-phase-first.png") : path);
        var after = File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/story-phase-second.png"));
        long now = 0;
        var device = new FakeAdbService(before) { ReadActiveTick = () => now };
        device.ScreenshotProvider = () =>
        {
            var read = device.ScreenshotCount;
            Assert.InRange(read, 1, 5);
            // 第三帧取图跨过 20 秒，仍不能据此补点。第四帧才是等待期满后重新采集的画面。
            if (read == 2) now = 19_999;
            if (read == 3) now = 20_000;
            if (read == 4) Assert.Equal((498, 801), Assert.Single(device.Taps));
            return read < 4 || (read == 4 && firstTapDropped) ? before : after;
        };
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        await new EventStagesService(automation, "test").SelectPhaseAsync("second", default);
        Assert.Equal(firstTapDropped ? 5 : 4, device.ScreenshotCount);
        Assert.Equal(Enumerable.Repeat((498, 801), firstTapDropped ? 2 : 1), device.Taps);
    }

    [Fact]
    public async Task StoryPhaseRetryRequiresOriginalLabelAndButtonOnOneUncoveredFrame()
    {
        var first = File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/story-phase-first.png"));
        var second = File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/story-phase-second.png"));
        var buttonOnly = ImageCodec.DecodePng(first);
        TestImageFactory.PasteColoredBlock(buttonOnly.Bgra, 1920, 104, 59, 292, 602, 0, 0, 0);
        var labelOnly = ImageCodec.DecodePng(first);
        TestImageFactory.PasteColoredBlock(labelOnly.Bgra, 1920, 106, 60, 445, 844, 0, 0, 0);
        // 保留左侧标签及按钮，叠加中央继续提示，不允许穿透提示操作期别。
        var covered = ImageCodec.DecodePng(first);
        var overlay = ImageCodec.DecodePng(SortieTapToNextSamples.CreateFrame(y: 840));
        for (int y = 780; y < 1080; y++)
        {
            int offset = (y * 1920 + 640) * 4;
            Buffer.BlockCopy(overlay.Bgra, offset, covered.Bgra, offset, 640 * 4);
        }
        var device = new FakeAdbService(first);
        device.EnqueueScreenshots(first, ImageCodec.EncodePng(buttonOnly.Bgra, 1920, 1080),
            ImageCodec.EncodePng(labelOnly.Bgra, 1920, 1080), ImageCodec.EncodePng(covered.Bgra, 1920, 1080), second);
        device.ReadActiveTick = () => device.ScreenshotCount >= 2 ? 20_000 : 0;
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await new EventStagesService(automation, "test").SelectPhaseAsync("second", timeout.Token);
        Assert.Equal(2, device.Taps.Count);
        Assert.Equal((498, 801), device.Taps[0]);
        Assert.InRange(device.Taps[1].X, 850, 1070);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task StoryPhaseTimeoutRecordsActualSwitchAttempts(int attempts)
    {
        var first = File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/story-phase-first.png"));
        var obscured = ImageCodec.DecodePng(first);
        TestImageFactory.PasteColoredBlock(obscured.Bgra, 1920, 106, 60, 445, 844, 0, 0, 0);
        var noButton = ImageCodec.EncodePng(obscured.Bgra, 1920, 1080);
        long now = 0;
        var device = new FakeAdbService(first) { ReadActiveTick = () => now };
        device.ScreenshotProvider = () =>
        {
            now = device.ScreenshotCount switch
            {
                1 => 0, 2 => 20_000, 3 => 25_000, 4 => 50_000,
                _ => throw new InvalidOperationException("超时后仍继续读取画面。")
            };
            return device.Taps.Count < attempts || attempts == 2 ? first : noButton;
        };
        var log = new TestLog();
        using var automation = new AutomationService(device, new TemplateMatcher(), log);
        var directory = Directory.CreateTempSubdirectory("ggea-phase-");
        try
        {
            var service = new EventStagesService(automation, "test") { EntryEvidence = new RecognitionEvidence(directory.FullName, log) };
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SelectPhaseAsync("second", default));
            Assert.Equal(Enumerable.Repeat((498, 801), attempts), device.Taps);
            Assert.Contains($"已发送切换 {attempts} 次", error.Message);
            using var zip = ZipFile.OpenRead(Assert.Single(directory.GetFiles("*.zip")).FullName);
            using var stream = zip.GetEntry("diagnostic.json")!.Open();
            using var json = JsonDocument.Parse(stream);
            var context = json.RootElement.GetProperty("context");
            Assert.Equal("second", context.GetProperty("phase").GetString());
            Assert.Equal(attempts > 0, context.GetProperty("switched").GetBoolean());
            Assert.Equal(attempts, context.GetProperty("attempts").GetInt32());
            Assert.Equal(attempts == 0 ? "查找期别和切换按钮" : "等待切换结果", context.GetProperty("step").GetString());
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoryMissionUses720pEntryAndChecksSecondHalfProgress(bool titleFades)
    {
        var directory = Environment.GetEnvironmentVariable("GGEA_TEST_EVENT_MISSION_DIR");
        var live = !string.IsNullOrWhiteSpace(directory);
        byte[] Native(string name)
        {
            var png = File.ReadAllBytes(Path.Combine(directory!, name + ".png"));
            return GameResolution.ReadPng(png).Normalize(png);
        }
        byte[] Fixture(string name) => File.ReadAllBytes(ConfigService.ResolvePath($"Fixtures/Navigation/{name}.png"));
        var area = new Roi(1110, 820, 280, 118);
        byte[] story, mission;
        if (live)
        {
            story = Native(titleFades ? "story2" : "story1");
            mission = Native("eventMission");
        }
        else
        {
            // 标准回放使用原有故事页裁图。模拟 720p 归一化后边缘变软，只处理使命入口。
            var source = ResolutionReplay.Screen(Fixture("shared-entry-story"), 1280, 720);
            using var mat = Mat.FromPixelData(source.Height, source.Width, MatType.CV_8UC4, source.Bgra);
            using var entry = mat[new Rect(area.X, area.Y, area.Width, area.Height)];
            Cv2.GaussianBlur(entry, entry, new Size(7, 7), 1.25);
            story = ImageCodec.EncodePng(source.Bgra, source.Width, source.Height);
            var rows = ImageCodec.DecodePng(Fixture("daily-reward-bottom"));
            var header = ImageCodec.DecodePng(Fixture("limited-daily-claimed"));
            Buffer.BlockCopy(header.Bgra, 0, rows.Bgra, 0, 1920 * 94 * 4);
            mission = ImageCodec.EncodePng(rows.Bgra, rows.Width, rows.Height);
        }

        var entries = new Queue<byte[]>();
        if (titleFades)
        {
            var title = ImageCodec.DecodePng(story);
            TestImageFactory.PasteColoredBlock(title.Bgra, title.Width, area.Width, area.Height, area.X, area.Y, 0, 0, 0);
            entries.Enqueue(ImageCodec.EncodePng(title.Bgra, title.Width, title.Height));
            var button = ImageCodec.DecodePng(story);
            TestImageFactory.PasteColoredBlock(button.Bgra, button.Width, 470, 105, 190, 0, 0, 0, 0);
            entries.Enqueue(ImageCodec.EncodePng(button.Bgra, button.Width, button.Height));
        }
        else entries.Enqueue(story);
        var device = new FakeAdbService(story);
        device.ScreenshotProvider = () => device.Taps.Count switch { 0 => entries.Dequeue(), 1 => mission, _ => story };
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        // 旧逻辑在该帧无法通过原模板阈值。新路径须在同帧点中入口、确认事件使命并只读后半进度。
        Assert.Null(await automation.MatchImageAsync(story, EventStagesService.PathFor("mission_entry"),
            new WaitOptions { Roi = area, Threshold = .90 }));
        var activity = LimitedEventDefinition.Load().Single(e => e.Phase == "second");
        var service = new EventStagesService(automation, "test", activity);
        Assert.Equal(live ? (0, 0) : (1, 10), await service.ReadPhaseDailyFromStoryAsync(default));
        Assert.Empty(entries);
        Assert.Empty(device.Swipes);
        Assert.Equal(2, device.Taps.Count);
        Assert.Equal(live ? (1228, 883) : (1246, 879), device.Taps[0]);
        Assert.InRange(device.Taps[1].X, 70, 160);
        Assert.InRange(device.Taps[1].Y, 20, 90);
    }

    // 两期实测入口比旧版略小。可用本机故障帧覆盖默认夹具，原图不随测试分发。
    [Theory]
    [InlineData("first")]
    [InlineData("second")]
    public async Task CompactMissionEntryOpensOnFirstVisibleFrame(string phase)
    {
        byte[] Fixture(string name) => File.ReadAllBytes(ConfigService.ResolvePath($"Fixtures/Navigation/{name}.png"));
        var title = Fixture($"missing-link-{phase}-navigation");
        var directory = Environment.GetEnvironmentVariable("GGEA_TEST_COMPACT_MISSION_DIR");
        byte[] story;
        if (!string.IsNullOrWhiteSpace(directory))
            story = File.ReadAllBytes(Path.Combine(directory, phase + ".png"));
        else
        {
            // 用不同于生产候选的缩放和插值复现旧识别漏检。标题已消失，按钮只出现一次。
            using var frame = Cv2.ImDecode(title, ImreadModes.Color);
            using var entry = Cv2.ImDecode(File.ReadAllBytes(EventStagesService.PathFor("mission_entry")), ImreadModes.Color);
            using var header = frame[new Rect(190, 0, 470, 105)];
            header.SetTo(Scalar.Black);
            using var area = frame[new Rect(1176, 852, 104, 62)];
            Cv2.Resize(entry, area, area.Size(), interpolation: InterpolationFlags.Cubic);
            Cv2.ImEncode(".png", frame, out story);
        }
        var old = new TemplateImages(EventStagesService.PathFor("mission_entry"), includeLowResolution: true);
        Assert.Null(old.Match(new TemplateMatcher(), ImageCodec.DecodePng(story),
            RecognitionRegions.MaximumButtonThreshold, new Roi(1110, 820, 280, 118)));

        var entries = new Queue<byte[]>([title, story]);
        var device = new FakeAdbService(title);
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        var service = new EventStagesService(automation, "test", LimitedEventDefinition.Load().Single(e => e.Phase == phase));
        var daily = Fixture("limited-daily-claimed");
        if (phase == "first")
        {
            var total = Fixture("limited-daily-cumulative_done");
            device.ScreenshotProvider = () => device.Taps.Count switch
            {
                0 => entries.Dequeue(), 1 => daily, 2 => total, _ => title
            };
            await service.ClaimFromStoryAsync(default);
            Assert.True(service.ClaimStarted);
            Assert.Equal(3, device.Taps.Count);
            Assert.InRange(device.Taps[1].X, 1492, 1654);
        }
        else
        {
            var rows = ImageCodec.DecodePng(Fixture("daily-reward-bottom"));
            Buffer.BlockCopy(ImageCodec.DecodePng(daily).Bgra, 0, rows.Bgra, 0, 1920 * 94 * 4);
            var mission = ImageCodec.EncodePng(rows.Bgra, rows.Width, rows.Height);
            device.ScreenshotProvider = () => device.Taps.Count switch { 0 => entries.Dequeue(), 1 => mission, _ => title };
            Assert.Equal((1, 10), await service.ReadPhaseDailyFromStoryAsync(default));
            Assert.Equal(2, device.Taps.Count);
        }
        Assert.Empty(entries);
        Assert.Equal((1228, 883), device.Taps[0]);
        Assert.InRange(device.Taps[^1].X, 70, 160);
        Assert.InRange(device.Taps[^1].Y, 20, 90);
    }

    [Theory]
    [InlineData(false, "story")]
    [InlineData(true, "mission_entry")]
    public async Task StoryMissionRequiresSourceAndButtonAndSavesFinalFrame(bool hasStory, string expectedStep)
    {
        var png = File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/shared-entry-story.png"));
        var last = ImageCodec.DecodePng(png);
        var hide = hasStory ? new Roi(1110, 820, 280, 118) : new Roi(190, 0, 470, 105);
        TestImageFactory.PasteColoredBlock(last.Bgra, last.Width, hide.Width, hide.Height, hide.X, hide.Y, 0, 0, 0);
        // 从其他页面过渡时，即使下一帧单独出现相同按钮，也必须先确认故事事件页。
        var folder = Environment.GetEnvironmentVariable("GGEA_TEST_EVENT_MISSION_DIR");
        var before = File.ReadAllBytes(string.IsNullOrWhiteSpace(folder)
            ? ConfigService.ResolvePath(hasStory ? "Fixtures/Navigation/limited-daily-mission_ready.png" : "Fixtures/Navigation/limited-event-list.png")
            : Path.Combine(folder, hasStory ? "mission.png" : "events.png"));
        var device = new FakeAdbService(GameResolution.ReadPng(before).Normalize(before));
        device.EnqueueScreenshots(ImageCodec.EncodePng(last.Bgra, last.Width, last.Height));
        device.ReadActiveTick = () => (long)device.ScreenshotCount * GameTiming.RecognitionTimeoutMs / 2;
        var log = new TestLog();
        using var automation = new AutomationService(device, new TemplateMatcher(), log);
        var directory = Directory.CreateTempSubdirectory("ggea-event-mission-");
        try
        {
            var service = new EventStagesService(automation, "test") { EntryEvidence = new RecognitionEvidence(directory.FullName, log) };
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ClaimFromStoryAsync(default));
            Assert.Contains(hasStory ? "未找到活动使命入口" : "未确认故事事件页", error.Message);
            Assert.Empty(device.Taps);
            Assert.Equal(2, device.ScreenshotCount);
            using var zip = ZipFile.OpenRead(Assert.Single(directory.GetFiles("*.zip")).FullName);
            using var stream = zip.GetEntry("diagnostic.json")!.Open();
            using var json = JsonDocument.Parse(stream);
            Assert.Equal("limited-event-mission-entry", json.RootElement.GetProperty("kind").GetString());
            Assert.Equal(expectedStep, json.RootElement.GetProperty("context").GetProperty("step").GetString());
            using var image = zip.GetEntry("frame.png")!.Open();
            using var bytes = new MemoryStream();
            image.CopyTo(bytes);
            Assert.True(last.Bgra.AsSpan().SequenceEqual(ImageCodec.DecodePng(bytes.ToArray()).Bgra));
        }
        finally { directory.Delete(true); }
    }

    // 雷电第一行 9/10，第二行 1/1。遮掉第一行的标题或进度条后，第二行满格不能授权完成。
    [Fact]
    public void MissingLinkTrackRecognizesUnclearedNormalEight()
    {
        var crop = ImageCodec.DecodePng(File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/event-missing-link-unfinished-track.png")));
        var pixels = new byte[1920 * 1080 * 4];
        for (int y = 0; y < crop.Height; y++)
            Buffer.BlockCopy(crop.Bgra, y * crop.Width * 4, pixels, (160 + y) * 1920 * 4, crop.Width * 4);
        var screen = ImageCodec.DecodePng(ImageCodec.EncodePng(pixels, 1920, 1080));
        using var nodes = new StageNodeRecognizer(new FakeAdbService([]), new TemplateMatcher(), new TestLog(),
            ConfigService.ResolvePath(new AppConfig().StageNodeTemplateDirectory), layout: StageNodeLayout.History);
        var work = new HardStageEntry { NormalCount = 11, HardCount = 2, InferFinalBoss = false };
        Assert.Equal(WorkStageNodeState.Completed, nodes.RecognizeState(screen, new Roi(17, 506, 240, 165), WorkStageKind.Normal));
        Assert.Equal(WorkStageNodeState.Incomplete, nodes.RecognizeState(screen, new Roi(207, 475, 240, 155), WorkStageKind.Normal));
        Assert.Equal(WorkStageNodeState.Locked, nodes.RecognizeState(screen, new Roi(395, 526, 240, 155), WorkStageKind.Normal));
        Assert.Equal(WorkStageNodeState.Unknown, nodes.RecognizeState(screen, new Roi(1170, 520, 240, 155), WorkStageKind.Normal));
        Assert.Equal(8, nodes.FindUnclearedNormal(screen, work, default)?.Position.Number);
        // 保留 NEXT 和编号，用同帧第 9 关的灰色带锁底座替换第 8 关底座。
        for (int y = 475; y < 595; y++)
            Buffer.BlockCopy(screen.Bgra, ((y + 58) * 1920 + 398) * 4, screen.Bgra, (y * 1920 + 210) * 4, 235 * 4);
        Assert.Null(nodes.FindUnclearedNormal(screen, work, default));
    }

    [Theory]
    [InlineData(false, false, 9)]
    [InlineData(true, false, null)]
    [InlineData(false, true, null)]
    public async Task TenMissionAtTopReadsOnlyItsOwnProgress(bool hideTitle, bool hideBar, int? expected)
    {
        var crop = ImageCodec.DecodePng(File.ReadAllBytes(ConfigService.ResolvePath(
            "Fixtures/Navigation/limited-ld-ten-first-9.png")));
        var frame = new ScreenImage { Width = 1920, Height = 1080, Bgra = TestImageFactory.CreateBgra(1920, 1080, 0) };
        for (int y = 0; y < crop.Height; y++)
            Buffer.BlockCopy(crop.Bgra, y * crop.Width * 4, frame.Bgra, ((94 + y) * frame.Width + 850) * 4, crop.Width * 4);
        if (hideTitle) TestImageFactory.PasteColoredBlock(frame.Bgra, frame.Width, 142, 43, 885, 208, 0, 0, 0);
        if (hideBar) TestImageFactory.PasteColoredBlock(frame.Bgra, frame.Width, 232, 12, 1048, 343, 0, 0, 0);
        using var automation = new AutomationService(new FakeAdbService([]), new TemplateMatcher(), new TestLog());
        Assert.Equal(expected, await new EventStagesService(automation, "test", ListFixtureActivity).ReadDailyTenCountAsync(frame, default));
    }

    // 原始 1080p 采集只保留识别区域；每一步均验证点击落点，错误输入不能推进回放。
    [Theory]

    [InlineData(true, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, true, false)]
    public async Task DailyReplayHonorsLimitsAndClaimsBothTabs(bool alreadyDone, bool claimRewards, bool rewardsOnly, bool startsOnStage)
    {
        var steps = new List<(string Page, int X, int Y)>();
        if (startsOnStage) steps.Add(("hard1done",122,48));
        steps.Add(("story_return",1246,880));
        if (claimRewards)
        {
            if (!alreadyDone)
            {
                steps.Add(("mission_ready",1728,917));
                steps.Add(("claim",960,995));
            }
            steps.Add(("claimed",1568,128));
            if (!alreadyDone)
            {
                steps.Add(("cumulative",1728,917));
                steps.Add(("claim",960,995));
            }
            steps.Add(("cumulative_done",122,48));
        }
        else steps.Add(("claimed",122,48));
        var pages = steps.Select(s=>s.Page).Append("story_return").Distinct().ToDictionary(n=>n, n=>
            File.ReadAllBytes(ConfigService.ResolvePath($"Fixtures/Navigation/limited-daily-{n}.png")));
        int index=0;
        var device=new FakeAdbService(pages["story_return"]);
        device.ScreenshotProvider=()=>pages[index < steps.Count ? steps[index].Page : "story_return"];
        device.TapFailure=(x,y)=>
        {
            var expected=steps[index++];
            Assert.InRange(x,expected.X-13,expected.X+13);
            Assert.InRange(y,expected.Y-13,expected.Y+13);
            return null;
        };
        var log=new TestLog();
        using var automation=new AutomationService(device,new TemplateMatcher(),log);
        var title = new SelectStageTitleRecognizer(EventStagesService.PathFor("stage_title"));
        var settlement=new StageSkipService(automation,log,new StageSkipOptions
        {
            SkipResultTemplatePath=ConfigService.ResolvePath("resources/templates/stage/skip/skip_result.png"),
            PostSkipConfirmation=title.Recognize, SettleAfterOkMs=0
        });
        var navigation = new StageService(automation, new FakeStageWorkRecognizer(), log);
        var service = new EventStagesService(automation,"test", ListFixtureActivity);
        if (rewardsOnly) await service.ClaimFromStoryAsync(default);
        else await service.DailyAsync(settlement,
            new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json")),navigation,default,claimRewards);
        Assert.Equal(steps.Count,index);
    }

    [Theory]
    [InlineData("limited-event-list", 2)]
    [InlineData("limited-daily-story_return", 0)]
    [InlineData("medal-replay-supply", 0)]
    [InlineData("medal-replay-reset-live", 0)]
    public async Task NavigateFromKnownPageAvoidsHome(string fixture, int taps)
    {
        byte[] Frame(string name) => File.ReadAllBytes(ConfigService.ResolvePath($"Fixtures/Navigation/{name}.png"));
        var current = Frame(fixture);
        var story = Frame("limited-daily-story_return");
        var device = new FakeAdbService(current);
        device.ScreenshotProvider = () => device.Taps.Count == 2 ? story : current;
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        await new EventStagesService(automation, "test", ListFixtureActivity).NavigateAsync(EventStagesService.Destination.Supply,
            _ => throw new InvalidOperationException("不应返回主界面"), default);
        Assert.Equal(taps, device.Taps.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstHalfImmediateActionRecognizesStoryAndEntersRequestedPage(bool boss)
    {
        var png = File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/missing-link-first-navigation.png"));
        var locked = File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/missing-link-second-navigation.png"));
        var device = new FakeAdbService(locked);
        device.ScreenshotProvider = () => device.Taps.Count == 0 ? locked : png;
        var log = new TestLog();
        using var automation = new AutomationService(device, new TemplateMatcher(), log);
        var activity = LimitedEventDefinition.Load().Single(e => e.Phase == "first");
        await new EventStagesService(automation, "test", activity).NavigateAsync(
            boss ? EventStagesService.Destination.Boss : EventStagesService.Destination.Supply,
            _ => throw new InvalidOperationException("已在目标故事页"), default, verifyActivity: true);
        Assert.Equal((207, 801), Assert.Single(device.Taps));
        var stages = new EventStagesService(automation, "test", activity);
        using var ocr = new OnnxTextRecognizer();
        using var stop = new CancellationTokenSource();
        device.ScreenshotProvider = () =>
        {
            if (device.Taps.Count > 2) stop.Cancel();
            return device.Taps.Count == 1 ? locked : png;
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => boss
            ? new LimitedEventBossService(automation, ocr, log, "test") { EntryPhase = stages }.RunAsync(FierceEnemyDifficulty.EXPERT, stop.Token)
            : new MedalExchangeService(automation, ocr, log, "test") { EntryPhase = stages }.RunAsync(stop.Token));
        Assert.Equal(new[] { (207, 801), (207, 801), boss ? (1650, 314) : (1656, 720) }, device.Taps);
    }

    [Fact]
    public async Task QueuedEvent_RecognizesStoryPageAfterSixSecondsWithoutNavigatingAway()
    {
        var story = File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/limited-daily-story_return.png"));
        var transition = ImageCodec.EncodePng(TestImageFactory.CreateBgra(1920, 1080, 0), 1920, 1080);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var device = new FakeAdbService(transition) { ScreenshotProvider = () => clock.ElapsedMilliseconds >= 6000 ? story : transition };
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        await new EventStagesService(automation, "test", ListFixtureActivity).NavigateAsync(EventStagesService.Destination.Stages,
            _ => throw new InvalidOperationException("活动页面加载期间不应重新导航"), default);
        Assert.Empty(device.Taps);
        Assert.Empty(device.Swipes);
    }

    [Fact]
    public async Task QueuedEventVerifiesSelectedActivityWhenMultipleEventsShareTheStoryTitle()
    {
        byte[] Frame(string name) => File.ReadAllBytes(ConfigService.ResolvePath($"Fixtures/Navigation/{name}.png"));
        var story = Frame("limited-daily-story_return");
        var list = Frame("limited-event-list");
        var device = new FakeAdbService(story);
        device.ScreenshotProvider = () => device.Taps.Count is 1 or 2 ? list : story;
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        await new EventStagesService(automation, "test", ListFixtureActivity).NavigateAsync(EventStagesService.Destination.Stages,
            _ => throw new InvalidOperationException("不应返回主界面"), default, verifyActivity: true);
        Assert.Equal(3, device.Taps.Count);
        Assert.InRange(device.Taps[1].X, 286, 300);
        Assert.InRange(device.Taps[2].X, 1660, 1690);
    }

    [Theory]
    [InlineData("first", 4)]
    [InlineData("second", 3)]
    public async Task SharedMissingLinkEntryOpensEitherPhase(string phase, int taps)
    {
        byte[] Frame(string name) => File.ReadAllBytes(ConfigService.ResolvePath($"Fixtures/Navigation/{name}.png"));
        var list = Frame("shared-entry-unselected");
        var selected = Frame("shared-entry-selected");
        var story = Frame("shared-entry-story");
        var first = Frame("story-phase-first");
        var device = new FakeAdbService(list);
        device.ScreenshotProvider = () => device.Taps.Count switch { < 2 => list, 2 => selected, 3 => story, _ => first };
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        var activity = LimitedEventDefinition.Load().Single(e => e.Phase == phase);
        await new EventStagesService(automation, "test", activity).OpenFromMenuAsync(default);
        Assert.Equal(taps, device.Taps.Count);
        Assert.InRange(device.Taps[1].Y, 135, 258);
        Assert.InRange(device.Taps[2].X, 1640, 1710);
        if (phase == "first") Assert.Equal((207, 801), device.Taps[3]);
    }

    [Fact]
    public void LegacyDailyKeepsSavedPhaseAndRoundTripsBothRows()
    {
        var saved = new LimitedEventDailySettings(true, true, false, FierceEnemyDifficulty.EXPERT,
            IsChecked: false, Index: 3, ActivityId: 101);
        var config = new AppConfig { LimitedEventDaily = saved };
        var rows = config.GetLimitedDailyTasks();
        Assert.Equal(saved, Assert.Single(rows));
        rows.Add(saved with { ActivityId = 102, IsChecked = true, Index = 4 });
        var json = System.Text.Json.JsonSerializer.Serialize(config);
        var restored = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(json)!;
        Assert.Null(restored.LimitedEventDaily);
        Assert.Equal(rows.ToArray(), restored.GetLimitedDailyTasks().ToArray());
    }

    [Theory]
    [InlineData("first", "前半")]
    [InlineData("second", "后半")]
    public async Task DailyChecksOnlySelectedHalf(string phase, string label)
    {
        byte[] Frame(string name) => File.ReadAllBytes(ConfigService.ResolvePath($"Fixtures/Navigation/{name}.png"));
        byte[] Finished(string view, int offset)
        {
            var mission = ImageCodec.DecodePng(Frame($"daily-reward-{view}"));
            var header = ImageCodec.DecodePng(Frame("limited-daily-claimed"));
            Buffer.BlockCopy(header.Bgra, 0, mission.Bgra, 0, 1920 * 94 * 4);
            // 将前半两条进度条设为已满。后半沿用采集帧中的真实满格状态。
            foreach (int y in new[] { 350, 529 })
                TestImageFactory.PasteColoredBlock(mission.Bgra, 1920, 230, 9, 1048, y + offset - 4, 117, 177, 252);
            return ImageCodec.EncodePng(mission.Bgra, 1920, 1080);
        }
        var top = Finished("top", 0);
        var bottom = Finished("bottom", -72);
        var storyFrame = ImageCodec.DecodePng(Frame("shared-entry-story"));
        if (phase == "first")
        {
            var first = ImageCodec.DecodePng(Frame("story-phase-first"));
            for (int y = 602; y < 661; y++)
                Buffer.BlockCopy(first.Bgra, (y * 1920 + 292) * 4, storyFrame.Bgra, (y * 1920 + 292) * 4, 104 * 4);
        }
        var story = ImageCodec.EncodePng(storyFrame.Bgra, 1920, 1080);
        var device = new FakeAdbService(story);
        device.ScreenshotProvider = () => device.Taps.Count % 2 == 0 ? story :
            device.Swipes.Count == 0 ? top : bottom;
        var catalog = LimitedEventDefinition.Load();
        var log = new TestLog();
        using var automation = new AutomationService(device, new TemplateMatcher(), log);
        var service = new EventStagesService(automation, "test", catalog.Single(e => e.Phase == phase));
        var summary = await service.DailyForEventAsync(new StageSkipService(automation, log, new StageSkipOptions()),
            new UiLayout(), new StageService(automation, new FakeStageWorkRecognizer(), log), default, false, null);
        Assert.EndsWith($"{label}） 1/1、10/10", summary);
        Assert.Equal(2, device.Taps.Count);
    }

    [Fact]
    public async Task StoryEntryAfterContinuationReturnsToListAndResumesSelectedEvent()
    {
        var list = File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/limited-event-list.png"));
        var story = File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/limited-daily-story_return.png"));
        var unlock = SortieTapToNextSamples.CreateFrame(y: 840);
        var device = new FakeAdbService(list);
        device.ScreenshotProvider = () => device.Taps.Count switch { 2 => unlock, >= 5 => story, _ => list };
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        var service = new EventStagesService(automation, "test", ListFixtureActivity);
        await service.NavigateAsync(EventStagesService.Destination.Story,
            _ => throw new InvalidOperationException("已在事件列表，无需重新进入关卡菜单"), default);
        Assert.Equal(5, device.Taps.Count);
        Assert.InRange(device.Taps[2].Y, 780, 900);
    }

    [Fact]
    public async Task EventListUsesSharedEntryAndVerifiesSelectedPoster()
    {
        var list = File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/limited-event-list.png"));
        var story = File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/limited-daily-story_return.png"));
        var device = new FakeAdbService(list);
        device.ScreenshotProvider = () => device.Taps.Count < 3 ? list : story;
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        await new EventStagesService(automation, "test", ListFixtureActivity).OpenFromMenuAsync(default);
        Assert.Equal(3, device.Taps.Count);
        Assert.Equal((1165,400), device.Taps[0]);
        Assert.InRange(device.Taps[1].X, 286, 300);
        Assert.InRange(device.Taps[2].X, 1660, 1690);
    }

    // 回放同一略过弹窗中的实录次数行。可指定本地雷电原帧复核上限，仓库不保存用户截图。
    private static byte[] NormalDialog(int count, bool capped = false, bool hideTitle = false)
    {
        if (capped && Environment.GetEnvironmentVariable("GGEA_TEST_EVENT_NORMAL_LIMIT") is { Length: > 0 } path)
        {
            var raw = File.ReadAllBytes(path);
            return GameResolution.ReadPng(raw).Normalize(raw);
        }
        var frame = ImageCodec.DecodePng(File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/limited-daily-normal_skip.png")));
        var row = ImageCodec.DecodePng(File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/event-skip-quantities.png")));
        for (int y = 0; y < 155; y++)
            Buffer.BlockCopy(row.Bgra, ((count - 1) * 155 + y) * 880 * 4, frame.Bgra, ((310 + y) * 1920 + 520) * 4, 880 * 4);
        if (hideTitle) TestImageFactory.PasteBlock(frame.Bgra, 1920, 420, 110, 750, 135, 0);
        if (capped)
        {
            foreach (var (name, x) in new[] { ("increment_button", 1157), ("set_max_button", 1285) })
            {
                var icon = ImageCodec.DecodePng(File.ReadAllBytes(ConfigService.ResolvePath($"resources/templates/develop/button/{name}_disabled.png")));
                for (int y = 0; y < icon.Height; y++)
                    Buffer.BlockCopy(icon.Bgra, y * icon.Width * 4, frame.Bgra,
                        ((387 - icon.Height / 2 + y) * frame.Width + x - icon.Width / 2) * 4, icon.Width * 4);
            }
        }
        return ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height);
    }

    [Fact]
    public async Task HardMaximumUsesFirstEnabledFrameAndWaitsForReceipt()
    {
        var title = ImageCodec.DecodePng(NormalDialog(1));
        TestImageFactory.PasteBlock(title.Bgra, 1920, 230, 175, 1190, 310, 0);
        var device = new FakeAdbService(ImageCodec.EncodePng(title.Bgra, title.Width, title.Height));
        var enabled = NormalDialog(1, hideTitle: true);
        device.EnqueueScreenshots(enabled, enabled, NormalDialog(3, capped: true));
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        await new EventStagesService(automation, "test").ConfigureHardQuantityAsync(default);
        Assert.InRange(Assert.Single(device.Taps).X, 1270, 1300);
        Assert.Equal(4, device.ScreenshotCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HardMaximumTimeoutCancelsOnlyWhileDialogIsConfirmed(bool confirmed)
    {
        var first = NormalDialog(1);
        var device = new FakeAdbService(first);
        device.EnqueueScreenshots(first, NormalDialog(1, hideTitle: !confirmed));
        if (confirmed) device.EnqueueScreenshots(File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/limited-daily-hard3done.png")));
        device.ReadActiveTick = () => (long)device.ScreenshotCount * GameTiming.RecognitionTimeoutMs / 2;
        var log = new TestLog();
        using var automation = new AutomationService(device, new TemplateMatcher(), log);
        var directory = Directory.CreateTempSubdirectory("ggea-event-max-");
        try
        {
            var service = new EventStagesService(automation, "test") { EntryEvidence = new RecognitionEvidence(directory.FullName, log) };
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConfigureHardQuantityAsync(default));
            Assert.Contains("最大略过次数", error.Message);
            Assert.Equal(confirmed ? 2 : 1, device.Taps.Count);
            Assert.InRange(device.Taps[0].X, 1270, 1300);
            if (confirmed) Assert.InRange(device.Taps[1].X, 755, 785);
            Assert.Equal(confirmed ? 4 : 3, device.ScreenshotCount);
            Assert.Single(directory.GetFiles("*.zip"));
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task NormalQuantityComparesTheLimitWithTheRequestedBatch(int requested)
    {
        var first = NormalDialog(1);
        var second = NormalDialog(2, hideTitle: true);
        var limit = NormalDialog(3, capped: true);
        var stage = File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/limited-daily-hard3done.png"));
        // 加号仅在实际显示 2 的这一帧可用。点击后先保留旧次数，取消后也有一帧旧窗口。
        var device = new FakeAdbService(first);
        device.EnqueueScreenshots(first, second, limit, limit, stage);
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        var service = new EventStagesService(automation, "test");
        if (requested == 3)
        {
            await service.ConfigureNormalQuantityAsync(requested, default);
            Assert.Equal(4, device.ScreenshotCount);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConfigureNormalQuantityAsync(requested, default));
            Assert.Contains("当前最多可选 3 次", error.Message);
            Assert.Equal(6, device.ScreenshotCount);
            Assert.InRange(device.Taps.Last().X, 755, 785);
            Assert.InRange(device.Taps.Last().Y, 982, 1006);
        }
        Assert.Equal(requested == 3 ? 2 : 3, device.Taps.Count);
        Assert.All(device.Taps.Take(2), tap =>
        {
            Assert.InRange(tap.X, 1144, 1170);
            Assert.InRange(tap.Y, 374, 400);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalQuantityDoesNotGuessFromMissingPlus(bool confirmed)
    {
        var frame = ImageCodec.DecodePng(NormalDialog(1, hideTitle: !confirmed));
        var device = new FakeAdbService(NormalDialog(1, hideTitle: true));
        TestImageFactory.PasteBlock(frame.Bgra, 1920, 160, 175, 1070, 310, 0);
        device.EnqueueScreenshots(ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height));
        if (confirmed) device.EnqueueScreenshots(File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/limited-daily-hard3done.png")));
        device.ReadActiveTick = () => (long)device.ScreenshotCount * GameTiming.RecognitionTimeoutMs / 2;
        var log = new TestLog();
        using var automation = new AutomationService(device, new TemplateMatcher(), log);
        var directory = Directory.CreateTempSubdirectory("ggea-event-count-");
        try
        {
            var service = new EventStagesService(automation, "test") { EntryEvidence = new RecognitionEvidence(directory.FullName, log) };
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConfigureNormalQuantityAsync(4, default));
            Assert.Contains("未确认普通关略过次数", error.Message);
            if (confirmed) Assert.InRange(Assert.Single(device.Taps).X, 755, 785);
            else Assert.Empty(device.Taps);
            Assert.Equal(confirmed ? 3 : 2, device.ScreenshotCount);
            using var zip = ZipFile.OpenRead(Assert.Single(directory.GetFiles("*.zip")).FullName);
            using var stream = zip.GetEntry("frame.png")!.Open();
            using var image = new MemoryStream();
            stream.CopyTo(image);
            Assert.True(frame.Bgra.AsSpan().SequenceEqual(ImageCodec.DecodePng(image.ToArray()).Bgra));
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(0, 6)]
    [InlineData(0, 6, true)]
    [InlineData(0, 6, false, true)]
    [InlineData(3, 9)]
    [InlineData(0, 10)]
    [InlineData(9, 10)]
    public async Task FullDailyReplayChecksMissionAfterAllHardStages(int initialCount, int finalCount, bool combined = false, bool capped = false)
    {
        var steps = new List<(string Frame, int X, int Y)>();
        void Mission(string count) { steps.Add(("story_return",1246,880)); steps.Add((count,122,48)); }
        void Enter() => steps.Add(("story_return",1240,407));
        void Execute(string detail, string dialog)
        {
            steps.Add((detail,1674,710)); steps.Add((dialog,1148,994)); steps.Add(("result1",1676,988));
        }
        var activity = combined ? ListFixtureActivity with { HardCount = 2, SpecialHardCount = 2 } : ListFixtureActivity;
        if (!combined) Mission($"progress{initialCount}");
        Enter();
        string selectedPage = "hard3done";
        for (int i = 1; i <= activity.HardCount; i++)
        {
            steps.Add((selectedPage,30 + i*190, i == 2 ? 458 : 394));
            selectedPage = $"hard{i}done";
            if (!combined && finalCount == 6 && i == 2)
                selectedPage = "hard2limit";
            else
                Execute(i == 1 ? "nativehard1" : $"hard{i}", i == 2 && !combined ? "hardSkipOne" : "skip1");
        }
        steps.Add((selectedPage,122,48));
        // 组合任务的首个返回输入丢失，仍显示 HARD 2，补点后才进入活动主页。
        if (combined) steps.Add((selectedPage,122,48));
        int afterHardIndex = steps.Count;
        Mission($"progress{finalCount}");
        if (finalCount < 10)
        {
            Enter();
            steps.Add(("hard1done",405,458));
            steps.Add(("normal_done",1674,710));
            for (int n = 1; n < (capped ? 3 : 10 - finalCount); n++) steps.Add(($"normalQ{n}",1157,387));
            if (capped) steps.Add(("normalLimit",771,994));
            else
            {
                steps.Add(($"normalQ{10 - finalCount}",1148,994));
                steps.Add(("result1",1676,988));
                steps.Add(("hard3done",122,48));
                Mission(finalCount == 9 || combined ? "progress10" : "progress6");
            }
        }
        byte[] Frame(string key)
        {
            if (key.StartsWith("normalQ")) return NormalDialog(int.Parse(key[7..]));
            if (key == "normalLimit") return NormalDialog(3, capped: true);
            if (key == "hardSkipOne")
            {
                // 沿用 HARD 的确认弹窗，仅把次数区域换成普通关实录中的“1”。
                var frame = ImageCodec.DecodePng(Frame("skip1"));
                var one = ImageCodec.DecodePng(Frame("normal_skip"));
                for (int y = 330; y < 432; y++)
                {
                    int offset = (y * frame.Width + 913) * 4;
                    Buffer.BlockCopy(one.Bgra, offset, frame.Bgra, offset, 130 * 4);
                }
                return ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height);
            }
            if (key == "hard2limit")
            {
                var frame = ImageCodec.DecodePng(Frame("hard2done"));
                var limit = ImageCodec.DecodePng(File.ReadAllBytes(ConfigService.ResolvePath("resources/templates/stage/skip/count_limit.png")));
                for (int y = 0; y < limit.Height; y++)
                    Buffer.BlockCopy(limit.Bgra, y * limit.Width * 4, frame.Bgra,
                        ((710 - limit.Height / 2 + y) * frame.Width + 1674 - limit.Width / 2) * 4, limit.Width * 4);
                return ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height);
            }
            bool native = key.StartsWith("progress") || key == "nativehard1";
            var name = native ? $"limited-native720-{(key == "nativehard1" ? "hard1" : key)}" : $"limited-daily-{key}";
            var raw = File.ReadAllBytes(ConfigService.ResolvePath($"Fixtures/Navigation/{name}.png"));
            return GameResolution.ReadPng(raw).Normalize(raw);
        }
        var revealed = NativeTrack("revealed");
        var selected = NativeTrack("selected");
        byte[] NativeTrack(string state)
        {
            var raw = File.ReadAllBytes(ConfigService.ResolvePath($"Fixtures/Navigation/limited-track-{state}.png"));
            return GameResolution.ReadPng(raw).Normalize(raw);
        }
        var frames = steps.Select(s => s.Frame).Append("story_return").Distinct().ToDictionary(n => n, Frame);
        int index = 0;
        var device = new FakeAdbService(frames["story_return"]);
        device.ScreenshotProvider = () =>
        {
            if (index < steps.Count && steps[index].X == 405 && device.Swipes.LastOrDefault() == (180,540,420,540,650))
                return revealed;
            if (index < steps.Count && steps[index].Frame == "normal_done") return selected;
            if (capped && index == steps.Count) return frames["hard3done"];
            return frames[index == steps.Count ? "story_return" : steps[index].Frame];
        };
        device.TapFailure = (x,y) =>
        {
            var step = steps[index++];
            Assert.InRange(x,step.X-13,step.X+13);
            Assert.InRange(y,step.Y-13,step.Y+13);
            return null;
        };
        var log = new TestLog();
        var matcher = new TemplateMatcher();
        using var automation = new AutomationService(device, matcher, log);
        using var ocr = new OnnxTextRecognizer();
        using var nodes = new StageNodeRecognizer(device, matcher, log, ConfigService.ResolvePath(new AppConfig().StageNodeTemplateDirectory),
            numberRecognizer: new OnnxStageNumberRecognizer(ocr), layout: StageNodeLayout.History);
        var titles = new OnnxStageTitleRecognizer(device, log, ocr, eventSuffix: true);
        var navigation = new StageService(automation, new FakeStageWorkRecognizer(), log,
            new StageNavigationOptions { PageSettleMs = 0 }).ForEndAlignedTrack(nodes, titles);
        var settlement = new StageSkipService(automation,log,new StageSkipOptions
        {
            SkipResultTemplatePath=ConfigService.ResolvePath("resources/templates/stage/skip/skip_result.png"),
            PostSkipConfirmation=new SelectStageTitleRecognizer(EventStagesService.PathFor("stage_title")).Recognize,
            EventQuantityLayout=true, RecoverUnchangedExecutionDialog=true, SkipDialogWaitMs=0, SettleAfterOkMs=0
        });
        Task<string> RunDaily() => new EventStagesService(automation,"test",activity).DailyAsync(settlement,
            new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json")), navigation, default, finalCount == 6 && !combined, combined ? _ =>
            {
                Assert.Equal(afterHardIndex, index);
                return Task.CompletedTask;
            } : null);
        if (capped)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(RunDaily);
            Assert.Contains("需略过 4 次，当前最多可选 3 次，本批未执行", error.Message);
            Assert.Equal(steps.Count, index);
            Assert.DoesNotContain(log.Entries, entry => entry.Message.Contains("普通末关本批略过"));
            return;
        }
        var message = await RunDaily();
        var messages = log.Entries.Select(entry => entry.Message).ToList();
        if (finalCount < 10) Assert.Contains(messages, text => text.Contains("次数上限已切换为可用略过"));
        foreach (int hard in Enumerable.Range(1, activity.HardCount))
        {
            int expectedCount = hard == 2 && !combined ? 1 : 3;
            int indexOfCount = messages.IndexOf($"限时活动 HARD {hard}：执行前选中 {expectedCount} 次略过。");
            if (!combined && finalCount == 6 && hard == 2) Assert.Equal(-1, indexOfCount);
            else
            {
                Assert.True(indexOfCount >= 0);
                Assert.StartsWith("点击执行", messages[indexOfCount + 1]);
            }
        }
        if (!combined && finalCount == 6) Assert.Contains("6/10", message);
        else Assert.Contains("完成", message);
        Assert.Equal(steps.Count,index);
        Assert.Equal(finalCount < 10 ? 1 : 0, device.Swipes.Count(s => s == (180, 540, 420, 540, 650)));
    }

    [Theory]
    [InlineData("hard1")]
    [InlineData("normal7")]
    [InlineData("normal7", false)]
    public async Task Native720TrackConfirmsExpectedSelection(string stage, bool selectionReturns = true)
    {
        var path = ConfigService.ResolvePath($"Fixtures/Navigation/limited-native720-{stage}.png");
        var raw = File.ReadAllBytes(path);
        var size = GameResolution.ReadPng(raw);
        Assert.Equal(new GameResolution(1280,720), size);
        var device = new FakeAdbService(size.Normalize(raw));
        var matcher = new TemplateMatcher();
        var log = new TestLog();
        using var automation = new AutomationService(device, matcher, log);
        using var ocr = new OnnxTextRecognizer();
        using var nodes = new StageNodeRecognizer(device, matcher, log,
            ConfigService.ResolvePath(new AppConfig().StageNodeTemplateDirectory),
            numberRecognizer: new OnnxStageNumberRecognizer(ocr), layout: StageNodeLayout.History);
        var titles = new OnnxStageTitleRecognizer(device, log, ocr, eventSuffix: true);
        var nav = new StageService(automation, new FakeStageWorkRecognizer(), log,
            new StageNavigationOptions { PageSettleMs = 0 }).ForEndAlignedTrack(nodes, titles);
        var layout = EventStagesService.CreateTrackLayout(new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json")));
        var work = ListFixtureActivity.CreateWork();
        if (stage == "normal7")
        {
            var next = File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/limited-native720-normal7-next.png"));
            // 模拟拖动后轨道保留编号，台座光圈一度完全不可见。重选后才给出正常选中帧。
            var dark = ImageCodec.DecodePng(size.Normalize(raw));
            Array.Clear(dark.Bgra, 480 * dark.Width * 4, 220 * dark.Width * 4);
            var dim = ImageCodec.EncodePng(dark.Bgra, dark.Width, dark.Height);
            device.ScreenshotProvider = () => device.Taps.Count == 0 || !selectionReturns ? dim : size.Normalize(next);
            if (!selectionReturns)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    nav.ConfirmBeforeHardAsync("test", work, default, requireVisiblePedestal: true));
                Assert.InRange(Assert.Single(device.Taps).X, 820, 850);
                return;
            }
            await nav.ConfirmBeforeHardAsync("test", work, default, requireVisiblePedestal: true);
            Assert.InRange(Assert.Single(device.Taps).X, 820, 850);
            device.ScreenshotProvider = null;
            device.EnqueueScreenshots(size.Normalize(next));
            await nav.ConfirmBeforeHardAsync("test", work, default);
        }
        else
        {
            Assert.True((await nav.SelectHardStageAsync("test", layout, [work], work.Id, 1)).Success);
            Assert.True((await nav.ConfirmCurrentHardStageAsync("test", layout, work, 1)).Success);
            Assert.False((await nav.ConfirmCurrentHardStageAsync("test", layout, work, 2)).Success);
        }
    }

    [Fact]
    public async Task FullyClearedOverviewEndsProgressWithoutEnteringABattle()
    {
        var frame = File.ReadAllBytes(ConfigService.ResolvePath("Fixtures/Navigation/limited-daily-story_return.png"));
        var device = new FakeAdbService(frame);
        using var automation = new AutomationService(device, new TemplateMatcher(), new TestLog());
        Assert.False(await new EventStagesService(automation, "test").EnterAsync(true, default));
        Assert.Empty(device.Taps);
    }

    [Fact]
    public void SelectedPartsOccupyOneQueueEntry()
    {
        var saved = new LimitedEventDailySettings(true,false,true,FierceEnemyDifficulty.EXPERT);
        var item = saved.CreateItem();
        Assert.Same(saved, Assert.Single(DailyTaskPlanner.BuildExecutionPlan([item])).LimitedEventSelection);
        item.IsChecked = false;
        Assert.Empty(DailyTaskPlanner.BuildExecutionPlan([item]));
        Assert.Throws<InvalidOperationException>(() => (saved with { Stages=false, Medals=false }).CreateItem());
    }
}
