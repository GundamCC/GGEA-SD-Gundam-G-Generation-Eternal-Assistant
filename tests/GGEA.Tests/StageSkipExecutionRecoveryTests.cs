using System.IO;
using GGEA.App.Config;
using GGEA.App.Automation;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public partial class StageSkipServiceTests
{
    /// <summary>标准行中心压在奖励图标上，执行点应随实际按钮移动，留在按钮内且避开奖励区。</summary>
    [Theory]
    [InlineData(1280, 720, 955)]
    [InlineData(1600, 900, 967)]
    [InlineData(1920, 1080, 967)]
    [InlineData(2560, 1440, 994)]
    public void StandardSkip_ExecuteTapAvoidsStageRewardItems(int width, int height, int left)
    {
        var screen = ResolutionReplay.Screen(ExecutionDialogFrame(executeLeft: left), width, height);
        var dialog = Assert.IsType<SkipExecutionDialog>(new SkipExecutionDialogRecognizer().Recognize(screen, default));
        Assert.InRange(dialog.Execute.CenterX, 1066, 1320);
        Assert.InRange(dialog.ExecuteTapX, left + 55, left + 65);
        Assert.True(dialog.ExecuteTapX < 1066);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PresetSkip_WaitsForCompleteDialogWithoutBlindExecution(bool appears)
    {
        // 第一帧只出现执行，第二帧若有完整弹窗只出现一次，随后立即转到结果。
        var adb = new FakeAdbService(TestImageFactory.StageFrame("resources/templates/dialog/execute.png", 970, 790));
        if (appears)
            adb.EnqueueScreenshots(TestImageFactory.StageFrame("Fixtures/ApConsumption/sortie_dialog.png", 561, 206),
                TestImageFactory.StageFrame("resources/templates/stage/skip/skip_result.png", 820, 30));
        var service = CreateService(adb, new TestLog(), new StageSkipOptions
        {
            SkipResultTemplatePath = ConfigService.ResolvePath("resources/templates/stage/skip/skip_result.png"),
            ExecutionDialogTimeoutMs = appears ? 3000 : 200, SettleAfterOkMs = 0, SkipResultTimeoutMs = 1000,
            LateResultRecoveryTimeoutMs = 0
        });
        var result = await service.SkipPresetAsync("serial", CreateLayout(), default);
        Assert.Equal(appears, result.Success);
        Assert.Equal((1674, 710), adb.Taps[0]);
        Assert.Equal(appears ? 3 : 1, adb.Taps.Count);
        if (appears)
        {
            Assert.InRange(adb.Taps[1].X, 1020, 1040);
            Assert.InRange(adb.Taps[1].Y, 840, 860);
            Assert.Equal((1676, 988), adb.Taps[2]);
        }
    }

    /// <summary>道具详情可能遮着已能识别的结果标题。关闭后的残帧不能重复点击，也不能作为结算凭据。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecutionRecovery_ItemDetailOverResult_ClosesOnceAndRequiresFreshReceipt(bool arrives)
    {
        var dialog = ExecutionDialogFrame();
        var receipt = TestImageFactory.StageFrame("resources/templates/stage/skip/skip_result.png", 820, 30);
        var frame = ImageCodec.DecodePng(receipt);
        PasteTemplate(frame.Bgra, ConfigService.ResolvePath("resources/templates/dialog/item_detail_title.png"), 874, 215);
        PasteTemplate(frame.Bgra, ConfigService.ResolvePath("resources/templates/common/close.png"), 779, 789);
        var covered = ImageCodec.EncodePng(frame.Bgra, frame.Width, frame.Height);
        var blank = CreateBlankPng();
        var adb = new FakeAdbService(dialog);
        var log = new TestLog();
        var afterClose = 0;
        adb.ScreenshotProvider = () =>
        {
            if (adb.Taps.Count < 2) return dialog;
            if (adb.Taps.Count == 2 || ++afterClose == 1) return covered;
            return arrives && log.Entries.Any(x => x.Message.Contains("开始迟到结果恢复")) ? receipt : blank;
        };

        var result = await CreateService(adb, log, ExecutionRecoveryOptions()).SkipCurrentAsync("serial", CreateLayout());
        Assert.Equal(arrives, result.Success);
        Assert.True(afterClose >= 2);
        Assert.Equal(arrives ? 4 : 3, adb.Taps.Count);
        Assert.Equal((1674, 710), adb.Taps[0]);
        Assert.InRange(adb.Taps[1].X, 1020, 1040);
        Assert.Equal((960, 850), adb.Taps[2]);
        if (arrives) Assert.Equal((1676, 988), adb.Taps[3]);
        else Assert.Contains("等待 SKIP RESULT 超时", result.Message);
    }

    [Fact]
    public async Task TransientNetworkDialogDuringSettlement_StopsBeforeRecovery()
    {
        var error = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Navigation/zh-connection-error.png"));
        var blank = CreateBlankPng();
        var adb = new FakeAdbService(error);
        var reads = 0;
        adb.ScreenshotProvider = () => ++reads == 1 ? error : blank;
        var log = new TestLog();
        var matcher = new TemplateMatcher();
        var detector = new ConnectionErrorDetector(adb, matcher, log, ConfigService.ResolvePath("resources/templates/entry/connection_error.png"));
        using var automation = new AutomationService(adb, matcher, log, connectionErrorDetector: detector);
        var service = new StageSkipService(automation, log, ExecutionRecoveryOptions());
        await Assert.ThrowsAsync<ConnectionErrorException>(() => service.CompleteExecutedSkipAsync("serial", CreateLayout()));
        Assert.Equal(1, reads);
        Assert.Empty(adb.Taps);
    }

    /// <summary>浅色数字的局部改变也必须撤销恢复资格，不能让整块相似度将其稀释。</summary>
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void ExecutionRecovery_SmallLowContrastApChange_RejectsIdentity(int width, int height)
    {
        var recognizer = new SkipExecutionDialogRecognizer();
        var original = Assert.IsType<SkipExecutionDialog>(recognizer.Recognize(ResolutionReplay.Screen(ExecutionDialogFrame(), width, height), default));
        var changed = ImageCodec.DecodePng(ExecutionDialogFrame());
        for (var y = 602; y < 622; y++)
        for (var x = 1015; x < 1027; x++)
        for (var c = 0; c < 3; c++)
        {
            var i = (y * 1920 + x) * 4 + c;
            changed.Bgra[i] = (byte)(changed.Bgra[i] + 16);
        }
        Assert.True(recognizer.IsSameSelection(original, original, default));
        var candidate = Assert.IsType<SkipExecutionDialog>(recognizer.Recognize(ResolutionReplay.Screen(ImageCodec.EncodePng(changed.Bgra, changed.Width, changed.Height), width, height), default));
        Assert.False(recognizer.IsSameSelection(original, candidate, default));
    }

    /// <summary>恢复复核恰遇迟到结果时，不使用旧执行坐标；下一轮按结果页正常收尾。</summary>
    [Fact]
    public async Task ExecutionRecovery_ResultArrivesDuringConfirmation_DoesNotRetry()
    {
        var dialog = ExecutionDialogFrame();
        var resultFrame = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Sortie/skip-result-narrative-mumu5556.png"));
        var adb = new FakeAdbService(dialog);
        var log = new TestLog();
        var recoveryFrames = 0;
        adb.ScreenshotProvider = () => log.Entries.Any(x => x.Message.Contains("开始迟到结果恢复")) && ++recoveryFrames >= 2
            ? resultFrame : dialog;
        var result = await CreateService(adb, log, ExecutionRecoveryOptions()).SkipCurrentAsync("serial", CreateLayout());
        Assert.True(result.Success);
        Assert.Equal(3, adb.Taps.Count);
        Assert.Equal((1676, 988), adb.Taps[2]);
        Assert.DoesNotContain(log.Entries, x => x.Message.Contains("补点执行一次"));
    }

    /// <summary>执行已发送而原弹窗滞留，等待迟到结果；持续无结果只取消原弹窗。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecutionRecovery_UnchangedDialog_WaitsWithoutResubmitting(bool succeeds)
    {
        var dialog = ExecutionDialogFrame();
        var resultFrame = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Sortie/skip-result-narrative-mumu5556.png"));
        var adb = new FakeAdbService(dialog);
        var log = new TestLog();
        adb.ScreenshotProvider = () => succeeds && log.Entries.Any(x => x.Message.Contains("开始迟到结果恢复")) ? resultFrame : dialog;
        var result = await CreateService(adb, log, ExecutionRecoveryOptions()).SkipCurrentAsync("serial", CreateLayout());
        Assert.Equal(succeeds, result.Success);
        Assert.Equal(3, adb.Taps.Count);
        Assert.InRange(adb.Taps[1].X, 1020, 1040);
        Assert.InRange(adb.Taps[1].Y, 840, 860);
        Assert.Single(adb.Taps, tap => tap == adb.Taps[1]);
        if (succeeds) Assert.Equal((1676, 988), adb.Taps[2]);
        else Assert.InRange(adb.Taps[2].Item1, 700, 800);
    }

    /// <summary>次数或 AP 变化后即使仍有执行按钮，也不能沿用原消费授权。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ExecutionRecovery_ChangedIdentity_NeverRetries(int changedRegion)
    {
        var original = ExecutionDialogFrame();
        var changed = ExecutionDialogFrame(changedRegion);
        var adb = new FakeAdbService(original);
        adb.ScreenshotProvider = () => adb.Taps.Count < 2 ? original : changed;
        var result = await CreateService(adb, new TestLog(), ExecutionRecoveryOptions())
            .SkipCurrentAsync("serial", CreateLayout());
        Assert.False(result.Success);
        Assert.Equal(2, adb.Taps.Count);
    }

    /// <summary>恢复复核期间用户取消不能补点，也不能替用户点击弹窗取消。</summary>
    [Fact]
    public async Task ExecutionRecovery_CancelDuringFreshConfirmation_NoRetry()
    {
        var dialog = ExecutionDialogFrame();
        var adb = new FakeAdbService(dialog);
        var log = new TestLog();
        using var cts = new CancellationTokenSource();
        var recoveryFrames = 0;
        adb.ScreenshotProvider = () =>
        {
            if (log.Entries.Any(x => x.Message.Contains("开始迟到结果恢复")) && ++recoveryFrames == 2) cts.Cancel();
            return dialog;
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateService(adb, log, ExecutionRecoveryOptions())
            .SkipCurrentAsync("serial", CreateLayout(), cts.Token));
        Assert.Equal(2, adb.Taps.Count);
    }

    /// <summary>已经离开原弹窗后再次出现相同弹窗，也不能重新消费；未知帧只等待结果。</summary>
    [Fact]
    public async Task ExecutionRecovery_LeftDialogThenReturned_DoesNotReexecute()
    {
        var dialog = ExecutionDialogFrame();
        var unknown = CreateBlankPng();
        var adb = new FakeAdbService(dialog);
        var observedAfterExecution = 0;
        adb.ScreenshotProvider = () => adb.Taps.Count == 2 && ++observedAfterExecution == 1 ? unknown : dialog;
        Assert.False((await CreateService(adb, new TestLog(), ExecutionRecoveryOptions()).SkipCurrentAsync("serial", CreateLayout())).Success);
        Assert.Equal(2, adb.Taps.Count);
    }

    private static StageSkipOptions ExecutionRecoveryOptions() => new()
    {
        RecoverUnchangedExecutionDialog = true,
        SkipResultTemplatePath = ConfigService.ResolvePath("resources/templates/stage/skip/skip_result.png"),
        SkipDialogWaitMs = 0, SkipResultTimeoutMs = 1500, LateResultRecoveryTimeoutMs = 1500, SettleAfterOkMs = 0,
    };

    /// <summary>合成帧使用真实按钮与独立纹理模拟各块身份，不包含用户截图或私人数据。</summary>
    private static byte[] ExecutionDialogFrame(int changedRegion = -1, int executeLeft = 970)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 200);
        foreach (var (name, x, y) in new[] { ("execute", executeLeft, 790), ("cancel", 590, 790) })
        {
            var part = ImageCodec.DecodePng(File.ReadAllBytes(ConfigService.ResolvePath($"resources/templates/dialog/{name}.png")));
            for (var row = 0; row < part.Height; row++)
                Buffer.BlockCopy(part.Bgra, row * part.Width * 4, pixels, ((y + row) * 1920 + x) * 4, part.Width * 4);
        }
        var regions = new[] { new Roi(850, 210, 220, 60), new Roi(900, 440, 170, 70), new Roi(940, 590, 120, 55), new Roi(1330, 590, 120, 55) };
        for (var index = 0; index < regions.Length; index++)
        {
            var region = regions[index];
            var random = new Random(1234 + index + (changedRegion == index ? 100 : 0));
            for (var y = region.Y; y < region.Y + region.Height; y++)
            for (var x = region.X; x < region.X + region.Width; x++)
            {
                var i = (y * 1920 + x) * 4;
                var value = (byte)random.Next(30, 220);
                pixels[i] = pixels[i + 1] = pixels[i + 2] = value;
            }
        }
        return ImageCodec.EncodePng(pixels, 1920, 1080);
    }
}
