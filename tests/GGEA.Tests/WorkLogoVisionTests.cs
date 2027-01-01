using System.IO;
using System.IO.Compression;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

/// <summary>真实 WebP 素材与小尺寸实机裁剪样本验证，不依赖运行中的模拟器。</summary>
public sealed class WorkLogoVisionTests
{
    [Theory]
    [InlineData("zz_overview_ld.png", true)]
    [InlineData("f91_title.png", false)]
    public void ZzOverview_ChecksWorkIdentityWithSelectButton(string fixture, bool expected)
    {
        var (vision, works, resources) = CreateVision();
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        Paste(pixels, Fixture(fixture), 123, 120);
        Paste(pixels, Path.Combine(resources, "templates/stage/select.png"), 1494, 831);
        var observation = vision.Inspect(ImageCodec.EncodePng(pixels, 1920, 1080), works.Single(w => w.Id == 3), works);
        Assert.NotNull(observation.SelectButton);
        Assert.Equal(expected, observation.TargetTitleVisible);
    }

    /// <summary>雷电失败帧和独立重采帧均保留真实渲染；画布修正不能取消 .80 门槛或跳过详情身份确认。</summary>
    [Theory]
    [InlineData("victory_canvas_failure.png", 1208)]
    [InlineData("victory_canvas_live.png", 1225)]
    public void ActualVictoryCanvas_RecognizesOpaqueCore(string fixture, int expectedX)
    {
        var (vision, works, _) = CreateVision();
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        Paste(pixels, Fixture(fixture), 1080, 450);
        var png = ImageCodec.EncodePng(pixels, 1920, 1080);
        var target = works.Single(w => w.Id == 20);
        // 首次扫描允许创建模板缓存。原先 21 部作品的粗搜评分副本就会分配近 100 MiB。
        var start = GC.GetAllocatedBytesForCurrentThread();
        var observation = vision.Inspect(png, target, works);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        var match = Assert.Single(observation.Works, w => w.WorkId == 20);
        Assert.True(match.Confidence >= .80, observation.Diagnostic);
        Assert.InRange(match.X, expectedX - 3, expectedX + 3);
        Assert.InRange(match.Y, 531, 537);
        Assert.False(observation.TargetTitleVisible);
        Assert.Null(observation.SelectButton);
        Assert.True(allocated < 48 * 1024 * 1024, $"画布扫描在调用线程分配了 {allocated} 字节");
    }

    /// <summary>V 的不透明主体只用于画布；详情页仍以原光晕标题及选择按钮共同确认。</summary>
    [Fact]
    public void ActualVictoryTitle_PreservesOverviewVerification()
    {
        var (vision, works, resources) = CreateVision();
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        Paste(pixels, Fixture("victory_title.png"), 123, 120);
        Paste(pixels, Path.Combine(resources, "templates/stage/select.png"), 1494, 831);
        var png = ImageCodec.EncodePng(pixels, 1920, 1080);
        Assert.True(vision.Inspect(png, works.Single(w => w.Id == 20), works).TargetTitleVisible);
        Assert.False(vision.Inspect(png, works.Single(w => w.Id == 7), works).TargetTitleVisible);
    }

    /// <summary>真实 F91 标题及相同亮色背景不能被 V 的核心遮罩误识别为目标。</summary>
    [Fact]
    public void ActualOtherWork_DoesNotAuthorizeVictoryCanvas()
    {
        var (vision, works, _) = CreateVision();
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        Paste(pixels, Fixture("f91_title.png"), 1080, 450);
        var observation = vision.Inspect(ImageCodec.EncodePng(pixels, 1920, 1080), works.Single(w => w.Id == 20), works);
        Assert.DoesNotContain(observation.Works, w => w.WorkId == 20);
    }

    /// <summary>用随包透明素材分别渲染地图与详情，确认 G 复国不会与同样带 G 的机动武斗传互认。</summary>
    [Theory]
    [InlineData(21, 0)]
    [InlineData(21, 192)]
    [InlineData(9, 0)]
    public void Reconguista_IdentifiesCanvasAndOverview(int displayed, int background)
    {
        var (vision, works, resources) = CreateVision();
        var target = works.Single(w => w.Id == 21);
        var work = works.Single(w => w.Id == displayed);
        var logo = ConfigService.ResolvePath(Path.Combine(resources, "templates/logo", work.Screenshot));
        var canvas = TestImageFactory.CreateBgra(1920, 1080, 120);
        PasteRenderedLogo(canvas, logo, 850, 400, .417, background);
        var map = vision.Inspect(ImageCodec.EncodePng(canvas, 1920, 1080), target, works);
        Assert.True(map.Works.Any(w => w.WorkId == displayed && w.Confidence >= .80), map.Diagnostic);
        Assert.DoesNotContain(map.Works, w => w.WorkId == (displayed == 21 ? 9 : 21));

        var overview = TestImageFactory.CreateBgra(1920, 1080, 0);
        PasteRenderedLogo(overview, logo, 160, 140);
        Paste(overview, Path.Combine(resources, "templates/stage/select.png"), 1494, 831);
        var detail = vision.Inspect(ImageCodec.EncodePng(overview, 1920, 1080), target, works);
        Assert.NotNull(detail.SelectButton);
        Assert.Equal(displayed == 21, detail.TargetTitleVisible);
    }

    /// <summary>两个样本原始分数都约 .78。只有细线受平滑影响的样本能在同帧复核通过。</summary>
    [Fact]
    public void Reconguista_ResolvesSmoothedLinesButRejectsOccludedLogo()
    {
        var (vision, works, resources) = CreateVision();
        var target = works.Single(w => w.Id == 21);
        var logo = ConfigService.ResolvePath(Path.Combine(resources, "templates/logo", target.Screenshot));
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 120);
        PasteRenderedLogo(pixels, logo, 655, 470, .417, 192);
        using var original = Mat.FromPixelData(1080, 1920, MatType.CV_8UC4, pixels);
        using var smoothed = new Mat();
        Cv2.GaussianBlur(original, smoothed, new Size(0, 0), 1.25);
        var map = vision.Inspect(smoothed.ToBytes(".png"), target, [target]);
        Assert.True(Assert.Single(map.Works).Confidence >= .80, map.Diagnostic);

        // 遮掉右端 48 像素。位置仍然能找到，不能凭原始弱候选或上一帧的结果点击。
        TestImageFactory.PasteBlock(pixels, 1920, 48, 116, 899, 470, 120);
        var occluded = vision.Inspect(ImageCodec.EncodePng(pixels, 1920, 1080), target, [target]);
        Assert.Empty(occluded.Works);
    }

    private const string ReconguistaZip = "GGEA_TEST_GRECO_LOGO_ZIP";

    private sealed class ReconguistaReplayAttribute : TheoryAttribute
    {
        public ReconguistaReplayAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ReconguistaZip)))
                Skip = $"本机回放需设置 {ReconguistaZip}";
        }
    }

    /// <summary>实机地图每帧独立识别，左侧 V 分数更高也不能取代 G 复国。菜单和主页作为无目标对照。</summary>
    [ReconguistaReplay]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public void Reconguista_ReplaysCanvasAndRejectsUnrelatedPages(int width)
    {
        using var zip = ZipFile.OpenRead(Environment.GetEnvironmentVariable(ReconguistaZip)!);
        var (vision, works, _) = CreateVision();
        var target = works.Single(w => w.Id == 21);
        WorkLogoObservation Inspect(string name)
        {
            using var stream = (zip.GetEntry(name) ?? throw new InvalidDataException(name)).Open();
            using var png = new MemoryStream();
            stream.CopyTo(png);
            return vision.Inspect(TestImageFactory.ThroughResolution(png.ToArray(), width), target, works);
        }

        foreach (var frame in new[] { "after-click.png", "frame.png", "followup-1/frame.png", "recovery.png" })
        {
            var map = Inspect(frame);
            var match = Assert.Single(map.Works, w => w.WorkId == target.Id);
            Assert.True(match.Confidence >= .80, map.Diagnostic);
            Assert.InRange(match.X, 799, 805);
            Assert.InRange(match.Y, 525, 531);
            Assert.True(WorkLogoNavigator.IsSafeClick(match.X, match.Y));
            Assert.Contains(map.Works, w => w.WorkId == 20 && w.X < 200);
            Assert.False(map.TargetTitleVisible);
            Assert.Null(map.SelectButton);
        }
        foreach (var frame in new[] { "before-click.png", "final.png" })
            Assert.DoesNotContain(Inspect(frame).Works, w => w.WorkId == target.Id);
    }

    /// <summary>实机 Recollection 标题不可因共用 SEED 主体而被同位置竞争拒绝。</summary>
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void ActualSeedRecollectionCanvas_RecognizesDistinctWork(int width, int height)
    {
        var (vision, works, _) = CreateVision();
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        Paste(pixels, Fixture("seed_recollection_canvas.png"), 320, 175);
        var observation = vision.Inspect(ResolutionReplay.Png(ImageCodec.EncodePng(pixels, 1920, 1080), width, height), works.Single(w => w.Id == 14), works);
        Assert.True(observation.Works.Any(w => w.WorkId == 14), observation.Diagnostic);
        Assert.DoesNotContain(observation.Works, w => w.WorkId == 13);
        Assert.False(observation.TargetTitleVisible);
    }

    /// <summary>真实画面副标题被遮挡后必须恢复歧义拒绝，不能只靠 SEED 主体点击 Recollection。</summary>
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void ActualSeedRecollectionCanvas_WithoutSubtitleRejectsRecollection(int width, int height)
    {
        var (vision, works, _) = CreateVision();
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        Paste(pixels, Fixture("seed_recollection_canvas.png"), 320, 175);
        for (var y = 249; y < 276; y++)
            for (var x = 497; x < 608; x++)
                for (var channel = 0; channel < 3; channel++) pixels[(y * 1920 + x) * 4 + channel] = 20;
        var observation = vision.Inspect(ResolutionReplay.Png(ImageCodec.EncodePng(pixels, 1920, 1080), width, height), works.Single(w => w.Id == 14), works);
        Assert.DoesNotContain(observation.Works, w => w.WorkId == 14);
    }

    /// <summary>同族真实素材构造详情页，确认区分两部作品且不借用选择按钮授权错误作品。</summary>
    [Theory]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    public void SeedOverview_RequiresCorrectSubtitle(int displayedWork)
    {
        var (vision, works, resources) = CreateVision();
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 0);
        var work = works.Single(w => w.Id == displayedWork);
        PasteRenderedLogo(pixels, ConfigService.ResolvePath(Path.Combine(resources, "templates/logo", work.Screenshot)), 160, 140);
        Paste(pixels, Path.Combine(resources, "templates/stage/select.png"), 1494, 831);
        var observation = vision.Inspect(ImageCodec.EncodePng(pixels, 1920, 1080), works.Single(w => w.Id == 14), works);
        Assert.Equal(displayedWork == 14, observation.TargetTitleVisible);
        var destiny = vision.Inspect(ImageCodec.EncodePng(pixels, 1920, 1080), works.Single(w => w.Id == 15), works);
        Assert.Equal(displayedWork == 15, destiny.TargetTitleVisible);
        Assert.NotNull(observation.SelectButton);
    }

    [Theory]
    [InlineData(13)]
    [InlineData(15)]
    public void SeedAndDestinyCanvas_OnlyMatchesDisplayedWork(int displayed)
    {
        var (vision, works, resources) = CreateVision();
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 120);
        var work = works.Single(w => w.Id == displayed);
        PasteRenderedLogo(pixels, ConfigService.ResolvePath(Path.Combine(resources, "templates/logo", work.Screenshot)),
            850, 400, .417);
        var result = vision.Inspect(ImageCodec.EncodePng(pixels, 1920, 1080), works.Single(w => w.Id == 15), works);
        Assert.Contains(result.Works, w => w.WorkId == displayed);
        Assert.DoesNotContain(result.Works, w => w.WorkId == (displayed == 13 ? 15 : 13));
    }

    /// <summary>测试专用透明合成，使用原素材复现不同底色上的画布和详情标题。</summary>
    private static void PasteRenderedLogo(byte[] pixels, string path, int x, int y, double scale = .445, int background = 0)
    {
        using var original = Cv2.ImRead(path, ImreadModes.Unchanged);
        var height = original.Height;
        var width = original.Width;
        using var composited = new Mat(height, width, MatType.CV_8UC4);
        for (var row = 0; row < height; row++)
            for (var col = 0; col < width; col++)
            {
                var pixel = original.At<Vec4b>(row, col);
                byte Composite(byte channel) => (byte)((channel * pixel.Item3 + background * (255 - pixel.Item3)) / 255);
                composited.Set(row, col, new Vec4b(Composite(pixel.Item0), Composite(pixel.Item1), Composite(pixel.Item2), 255));
            }
        using var scaled = new Mat();
        Cv2.Resize(composited, scaled, new Size((int)Math.Round(original.Width * scale),
            (int)Math.Round(original.Height * scale)), 0, 0, InterpolationFlags.Lanczos4);
        var image = ImageCodec.DecodePng(scaled.ToBytes(".png"));
        for (var row = 0; row < image.Height; row++)
            Buffer.BlockCopy(image.Bgra, row * image.Width * 4, pixels,
                ((y + row) * 1920 + x) * 4, image.Width * 4);
    }

    /// <summary>F91/W 未解锁实机按钮带活动标牌及不同背景，仍须识别暗态且不得授权点击。</summary>
    [Theory]
    [InlineData("f91_closed_select.png")]
    [InlineData("wing_closed_select.png")]
    public void ActualClosedSelect_IsRecognized(string fixture)
    {
        var (vision, works, _) = CreateVision();
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        Paste(pixels, Fixture(fixture), 1484, 816);
        Paste(pixels, Fixture("f91_title.png"), 123, 120);
        var observation = vision.Inspect(ImageCodec.EncodePng(pixels, 1920, 1080), works.Single(w => w.Id == 7), works);
        Assert.True(observation.SelectClosed);
        Assert.Null(observation.SelectButton);
        Assert.True(observation.TargetTitleVisible);
    }

    /// <summary>原始无标牌暗态模板仍可识别，亮态按钮不得同时判为未解锁。</summary>
    [Theory]
    [InlineData("select_disabled.png", true)]
    [InlineData("select.png", false)]
    public void SelectButton_PreservesEnabledAndClosedDistinction(string template, bool closed)
    {
        var (vision, works, resources) = CreateVision();
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        Paste(pixels, Path.Combine(resources, "templates/stage", template), 1494, 831);
        Paste(pixels, Fixture("hathaway_title.png"), 123, 120);
        var observation = vision.Inspect(ImageCodec.EncodePng(pixels, 1920, 1080), works.Single(w => w.Id == 6), works);
        Assert.Equal(closed, observation.SelectClosed);
        Assert.Equal(!closed, observation.SelectButton is not null);
    }

    /// <summary>只有活动标牌而没有按钮主体时不能把相似暗色背景判为未解锁。</summary>
    [Fact]
    public void ActivityBadgeWithoutButton_RejectsClosedSignal()
    {
        var (vision, works, _) = CreateVision();
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        Paste(pixels, Fixture("f91_closed_select.png"), 1484, 816);
        // 保留顶部标牌片段，清除下方按钮文字与边框，模拟画布上的干扰。
        var blank = TestImageFactory.CreateBgra(436, 105, 20);
        for (var row = 0; row < 105; row++)
            Buffer.BlockCopy(blank, row * 436 * 4, pixels, ((855 + row) * 1920 + 1484) * 4, 436 * 4);
        var observation = vision.Inspect(ImageCodec.EncodePng(pixels, 1920, 1080), works.Single(w => w.Id == 7), works);
        Assert.False(observation.SelectClosed);
        Assert.Null(observation.SelectButton);
    }

    /// <summary>挑战画布虽有主要关卡标题和相同 Logo，也必须走错误页面恢复。</summary>
    [Fact]
    public void ChallengeStoryEntry_RejectsCanvasAndOverviewSignals()
    {
        var (vision, works, resources) = CreateVision();
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        Paste(pixels, Path.Combine(resources, "templates/stage/challenge_story.png"), 48, 838);
        Paste(pixels, Path.Combine(resources, "templates/stage/main_stage.png"), 210, 20);
        Paste(pixels, Fixture("hathaway_title.png"), 123, 120);
        Paste(pixels, Path.Combine(resources, "templates/stage/select.png"), 1494, 831);
        var observation = vision.Inspect(ImageCodec.EncodePng(pixels, 1920, 1080), works.Single(w => w.Id == 6), works);
        Assert.False(observation.MainStageVisible);
        Assert.False(observation.TargetTitleVisible);
        Assert.Null(observation.SelectButton);
        Assert.Empty(observation.Works);
        Assert.Contains("挑战地图", observation.Diagnostic);
    }

    /// <summary>普通画布的切换入口不能证明已进入挑战；STORY 出现后才能从同一画面取作品坐标。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Challenge_MapDistinguishesReverseEntry(bool story)
    {
        var (vision, works, resources) = CreateVision();
        var target = works.Single(work => work.Id == 2);
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        Paste(pixels, Path.Combine(resources, "templates/stage/main_stage.png"), 210, 20);
        PasteRenderedLogo(pixels, ConfigService.ResolvePath(Path.Combine(resources, "templates/logo", target.Screenshot)),
            850, 400, .417);
        if (story) Paste(pixels, Path.Combine(resources, "templates/stage/challenge_story.png"), 48, 838);
        else Paste(pixels, Path.Combine(resources, "templates/stage/challenge_mode.png"), 50, 849);
        var state = vision.Inspect(ImageCodec.EncodePng(pixels, 1920, 1080), target, [target], mode: StageMapMode.Challenge);

        Assert.True(state.MainStageVisible);
        Assert.Equal(story, state.StoryVisible);
        Assert.Equal(!story, state.ChallengeButton is not null);
        if (story) Assert.Contains(state.Works, work => work.WorkId == target.Id);
        else Assert.Empty(state.Works);
    }

    [Fact]
    public void Challenge_OverviewCannotAuthorizeOrdinarySelection()
    {
        var (vision, works, resources) = CreateVision();
        var target = works.Single(work => work.Id == 3);
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        Paste(pixels, Fixture("zz_overview_ld.png"), 123, 120);
        Paste(pixels, Path.Combine(resources, "templates/stage/challenge_overview.png"), 90, 781);
        Paste(pixels, Path.Combine(resources, "templates/stage/select.png"), 1494, 831);
        var png = ImageCodec.EncodePng(pixels, 1920, 1080);
        var challenge = vision.Inspect(png, target, [target], mode: StageMapMode.Challenge);
        Assert.True(challenge.ChallengeOverviewVisible);
        Assert.True(challenge.TargetTitleVisible);
        Assert.NotNull(challenge.SelectButton);
        Assert.Null(vision.Inspect(png, target, [target]).SelectButton);
        // 选关页的“出击准备”也会命中选择按钮的底纹，轨道标识须优先阻断。
        Paste(pixels, Path.Combine(resources, "templates/stage/challenge_track.png"), 521, 109);
        var track = vision.Inspect(ImageCodec.EncodePng(pixels, 1920, 1080), target, [target], mode: StageMapMode.Challenge);
        Assert.Null(track.SelectButton);
        Assert.Empty(track.Works);
    }

    /// <summary>半透明光晕的详情标题必须命中，同时标题移出 ROI 后不得沿用旧结果。</summary>
    [Theory]
    [InlineData(123, 120, true)]
    [InlineData(800, 300, false)]
    public void ActualHathawayTitle_RespectsOverviewRoi(int x, int y, bool expected)
    {
        var (vision, works, resources) = CreateVision();
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        Paste(pixels, Fixture("hathaway_title.png"), x, y);
        Paste(pixels, Path.Combine(resources, "templates/stage/select.png"), 1494, 831);
        var observation = vision.Inspect(ImageCodec.EncodePng(pixels, 1920, 1080), works.Single(w => w.Id == 6), works);
        Assert.Equal(expected, observation.TargetTitleVisible);
        Assert.NotNull(observation.SelectButton);
    }

    /// <summary>同一详情标题不能证明另一个作品已进入，即使选择按钮确实存在。</summary>
    [Fact]
    public void ActualHathawayTitle_DoesNotAuthorizeAnotherWork()
    {
        var (vision, works, resources) = CreateVision();
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        Paste(pixels, Fixture("hathaway_title.png"), 123, 120);
        Paste(pixels, Path.Combine(resources, "templates/stage/select.png"), 1494, 831);
        var observation = vision.Inspect(ImageCodec.EncodePng(pixels, 1920, 1080), works.Single(w => w.Id == 1), works);
        Assert.False(observation.TargetTitleVisible);
        Assert.NotNull(observation.SelectButton);
    }

    /// <summary>初代浅色 G 的实机样本覆盖 OpenCV 插值与弱对比前景的回归。</summary>
    [Theory]
    [InlineData("initial_canvas_logo.png")]
    [InlineData("initial_canvas_bright.png")]
    [InlineData("initial_canvas_20261028.png")]
    public void ActualInitialLogo_FindsCanvasCoordinates(string fixture)
    {
        var (vision, works, _) = CreateVision();
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        Paste(pixels, Fixture(fixture), 709, 471);
        var observation = vision.Inspect(ImageCodec.EncodePng(pixels, 1920, 1080), works.Single(w => w.Id == 1), works);
        Assert.True(observation.Works.Any(work => work.WorkId == 1), observation.Diagnostic);
        var match = Assert.Single(observation.Works, work => work.WorkId == 1);
        Assert.InRange(match.X, 777, 787);
        Assert.InRange(match.Y, 528, 538);
        Assert.False(observation.TargetTitleVisible);
        Assert.Null(observation.SelectButton);
    }

    /// <summary>正确 WebP 可独立识别平滑渲染；错误 WebP 与错误校准图不能授权点击。</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void InitialLogo_ValidatesWebpIndependentlyOfCalibration(bool unrelatedCalibration, bool correctWebp)
    {
        var (_, works, resources) = CreateVision();
        var target = works.Single(work => work.Id == 1);
        var directory = Path.Combine(Path.GetTempPath(), "ggea-logo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.Copy(correctWebp ? ConfigService.ResolvePath(Path.Combine(resources, "templates/logo", target.Screenshot)) : Fixture("seed_recollection_canvas.png"),
                Path.Combine(directory, target.Screenshot));
            if (unrelatedCalibration)
                File.Copy(Fixture("seed_recollection_canvas.png"), Path.Combine(directory, "initial_canvas.png"));
            var vision = new WorkLogoVision(new FakeAdbService([]), new TemplateMatcher(), directory,
                Path.Combine(directory, "main_stage.png"), new StageNavigationOptions());
            var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
            Paste(pixels, Fixture("initial_canvas_20261028.png"), 709, 471);
            var observation = vision.Inspect(ImageCodec.EncodePng(pixels, 1920, 1080), target, [target]);
            if (correctWebp)
            {
                var match = Assert.Single(observation.Works);
                Assert.Equal(1, match.WorkId);
                Assert.True(match.Confidence >= .78);
                Assert.InRange(match.X, 777, 787);
                Assert.InRange(match.Y, 528, 538);
            }
            else Assert.Empty(observation.Works);
            Assert.False(observation.TargetTitleVisible);
            Assert.Null(observation.SelectButton);
        }
        finally { Directory.Delete(directory, true); }
    }

    /// <summary>素材缺失的原因进入普通诊断，不伪装成有可点击的作品。</summary>
    [Fact]
    public void MissingLogo_ReportsWorkIdWithoutAuthorizingClick()
    {
        var (vision, _, _) = CreateVision();
        var target = new HardStageEntry { Id = 999, Screenshot = "missing-test-logo.webp" };
        var png = ImageCodec.EncodePng(TestImageFactory.CreateBgra(1920, 1080, 20), 1920, 1080);
        var observation = vision.Inspect(png, target, [target]);
        Assert.Contains("缺失素材作品=[999]", observation.Diagnostic);
        Assert.Empty(observation.Works);
        Assert.False(observation.TargetTitleVisible);
    }

    /// <summary>纯色错误页面不能因 NCC 零方差产生 NaN/Infinity 假命中。</summary>
    [Fact]
    public void BlankFrame_RejectsAllSignals()
    {
        var (vision, works, _) = CreateVision();
        var png = ImageCodec.EncodePng(TestImageFactory.CreateBgra(1920, 1080, 20), 1920, 1080);
        var observation = vision.Inspect(png, works[0], works);
        Assert.False(observation.TargetTitleVisible);
        Assert.False(observation.MainStageVisible);
        Assert.False(observation.SelectClosed);
        Assert.Null(observation.SelectButton);
        Assert.Empty(observation.Works);
    }

    /// <summary>生产 ROI 只用于校准分辨率，不能把其他尺寸截图上的像素直接当作点击坐标。</summary>
    [Fact]
    public void UnexpectedResolution_StopsBeforeMatching()
    {
        var (vision, works, _) = CreateVision();
        var png = ImageCodec.EncodePng(TestImageFactory.CreateBgra(960, 540, 20), 960, 540);
        Assert.Throws<InvalidOperationException>(() => vision.Inspect(png, works[0], works));
    }

    /// <summary>创建使用构建分发素材的真实识别器。</summary>
    private static (WorkLogoVision Vision, IReadOnlyList<HardStageEntry> Works, string Resources) CreateVision()
    {
        var resources = Path.Combine(AppContext.BaseDirectory, "resources");
        var log = new TestLog();
        var works = new HardStagesService(log).Load(ConfigService.ResolvePath(Path.Combine(resources, "hard_stages.json"))).HardStages;
        var options = new StageNavigationOptions
        {
            WorkSelectTemplatePath = ConfigService.ResolvePath(Path.Combine(resources, "templates/stage/select.png")),
            WorkSelectClosedTemplatePath = ConfigService.ResolvePath(Path.Combine(resources, "templates/stage/select_disabled.png")),
        };
        return (new WorkLogoVision(new FakeAdbService([]), new TemplateMatcher(),
            ConfigService.ResolvePath(Path.Combine(resources, "templates/logo")), ConfigService.ResolvePath(Path.Combine(resources, "templates/stage/main_stage.png")), options), works, resources);
    }

    /// <summary>实机裁剪样本以稳定的相对路径随测试构建分发。</summary>
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "WorkLogo", name);

    /// <summary>把独立采集的裁剪图放入测试画面，用于验证位置和页面信号组合。</summary>
    private static void Paste(byte[] screen, string path, int x, int y)
    {
        var image = ImageCodec.DecodePng(File.ReadAllBytes(ConfigService.ResolvePath(path)));
        for (var row = 0; row < image.Height; row++)
            Buffer.BlockCopy(image.Bgra, row * image.Width * 4, screen,
                ((y + row) * 1920 + x) * 4, image.Width * 4);
    }
}
