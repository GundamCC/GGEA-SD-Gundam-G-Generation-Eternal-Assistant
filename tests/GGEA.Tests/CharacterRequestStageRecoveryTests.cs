using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.Tests;

public partial class CharacterRequestPageTests
{
    private static byte[] StageSample(string name)
    {
        var screen = Empty();
        Paste(screen, Path.Combine(AppContext.BaseDirectory, $"Fixtures/Base/capture_{name}.png"), 0, 0);
        return Encode(screen);
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task RequestStageRecoveryCancelsPendingSkipOnceThenConfirmsList(int width, int height)
    {
        byte[] Device(byte[] png) => TestImageFactory.ThroughResolution(png, width);
        var pending = RequestDiagnosticReplay.SkipFrame("frame.png", width, height) ?? Device(StageSample("preview"));
        var stage = Device(StageSample("hard3"));
        var list = Device(Encode(CreateList(false, true, true)));
        // 取消和选关返回各有一帧残影。回到列表前不能重复输入，也不能重发略过。
        var frames = new Queue<byte[]>([pending, pending, stage, stage, list]);
        var adb = new FakeAdbService(pending) { ScreenshotProvider = frames.Dequeue };
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: ocr);
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        using var service = new CharacterRequestService(auto, log, ocr)
        {
            Sortie = new(auto, new StageService(auto, new FakeStageWorkRecognizer(), log),
                new StageSkipService(auto, log), layout, [], ocr, log)
        };
        var tappedAt = new List<int>();
        adb.TapFailure = (_, _) => { tappedAt.Add(adb.ScreenshotCount); return null; };
        Assert.True(await service.RecoverSlotListAsync("replay", default, allowStageBack: true));
        Assert.Empty(frames);
        Assert.Equal(new[] { 1, 3 }, tappedAt);
        Assert.InRange(adb.Taps[0].X, 766, 778);
        Assert.InRange(adb.Taps[0].Y, 844, 856);
        Assert.InRange(adb.Taps[1].X, 1, 219);
        Assert.InRange(adb.Taps[1].Y, 1, 129);

        // 未发出挑战的其它委托不允许取消略过。
        frames.Enqueue(pending);
        frames.Enqueue(list);
        Assert.True(await service.RecoverSlotListAsync("replay", default));
        Assert.Empty(frames);
        Assert.Equal(2, adb.Taps.Count);
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task RequestStageRecoveryExitsOncePerLayerAndConfirmsList(int width, int height)
    {
        byte[] Device(byte[] png) => width == GameResolution.BaseWidth ? png : ResolutionReplay.Png(png, width, height);
        var stage = RequestDiagnosticReplay.Frame("followup-1/frame.png", width, height) ?? Device(StageSample("hard3"));
        var delayed = RequestDiagnosticReplay.Frame("recovery.png", width, height) ?? Device(StageSample("returned"));
        var backOnly = Empty();
        Paste(backOnly, ConfigService.ResolvePath("resources/templates/stage/history_back.png"), 40, 14);
        var detail = Empty();
        PasteTemplate(detail, "title_character_requests.png", 216, 17);
        PasteTemplate(detail, "button_next_character.png", 1869, 502);
        PasteTemplate(detail, "title_sortie_request.png", 1403, 246);
        PasteTemplate(detail, "button_challenge.png", 1584, 837);
        Paste(detail, ConfigService.ResolvePath("resources/templates/common/back.png"), 40, 14);
        // 诊断包在通用恢复前记录了两张选关图。按慢转场重放，再用既有素材模拟详情和列表。
        var offer = Device(Encode(detail));
        var list = Device(Encode(CreateList(false, true, true)));
        var frames = new Queue<byte[]>([Device(Encode(backOnly)), stage, delayed, offer, offer, list]);
        var adb = new FakeAdbService(stage) { ScreenshotProvider = frames.Dequeue };
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: ocr);
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        using var service = new CharacterRequestService(auto, log, ocr)
        {
            Sortie = new(auto, new StageService(auto, new FakeStageWorkRecognizer(), log),
                new StageSkipService(auto, log), layout, [], ocr, log)
        };
        var tappedAt = new List<int>();
        adb.TapFailure = (_, _) => { tappedAt.Add(adb.ScreenshotCount); return null; };
        Assert.True(await service.RecoverSlotListAsync("replay", default, allowStageBack: true));
        Assert.Empty(frames);
        Assert.Equal(new[] { 2, 4 }, tappedAt);
        Assert.All(adb.Taps, tap =>
        {
            Assert.InRange(tap.X, 1, 219);
            Assert.InRange(tap.Y, 1, 129);
        });
        Assert.Empty(adb.Swipes);

        // 其它委托即使遇到相同画面也不应发送选关页返回。
        frames.Enqueue(stage);
        frames.Enqueue(list);
        Assert.True(await service.RecoverSlotListAsync("replay", default));
        Assert.Empty(frames);
        Assert.Equal(2, adb.Taps.Count);
    }

    [Fact]
    public async Task RequestStageRecoveryFollowsFailedChallengeWithoutReplayingIt()
    {
        var (initial, _, _, _) = CaptureReportFrames();
        var order = Empty();
        Paste(order, Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/capture_quess_order.png"), 0, 0);
        PasteTemplate(order, "title_character_requests.png", 216, 17);
        PasteTemplate(order, "button_next_character.png", 1869, 502);
        PasteTemplate(order, "button_challenge.png", 1584, 837);
        Paste(order, ConfigService.ResolvePath("resources/templates/common/back.png"), 40, 14);
        var challenge = Encode(order);
        var stage = StageSample("hard3");
        var adb = new FakeAdbService(initial);
        // 使用缺少作品配置的测试服务，在挑战之后触发本栏异常。返回直接到列表时不可补点详情。
        adb.ScreenshotProvider = () => adb.Taps.Count switch { 1 => challenge, 2 => stage, _ => initial };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var result = await RunCaptureReportAsync(adb, new TestLog(), stop.Token);
        Assert.Contains("未配置关卡", Assert.Single(result.FailedRoles));
        Assert.Equal(0, result.Reported);
        Assert.Equal(3, adb.Taps.Count);
        Assert.Equal((427, 410), adb.Taps[0]);
        Assert.InRange(adb.Taps[1].X, 1600, 1640);
        Assert.InRange(adb.Taps[2].X, 1, 219);
        Assert.InRange(adb.Taps[2].Y, 1, 129);
    }
}
