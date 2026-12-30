using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed class LockedPrototypeWarningTests
{
    private static byte[] Frame(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, $"Fixtures/Develop/locked_{name}.png"));

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task MultiPrototype_DoesNotAuthorizeEvenWhenCheckedOrUnprotected(int width, int height)
    {
        var request = DevelopConfirmationTests.Request() with { ProtectLockedDevelopment = false, DevelopWaitTimeoutMs = 4000 };
        var reader = new DevelopmentWarningRecognizer(request.ExecuteConfirmTemplatePath);
        var sample = RequestDiagnosticReplay.CheckedMultiPrototype(width, height);
        CheckWarning(sample);
        var incomplete = ImageCodec.DecodePng(sample);
        TestImageFactory.PasteBlock(incomplete.Bgra, 1920, 78, 36, 256, 335, 20);
        Assert.Equal(PrototypeWarningKind.None, reader.ReadKind(incomplete, default));
        Assert.Null(reader.ReadAuthorization(incomplete, true, default));
        var original = RequestDiagnosticReplay.MultiPrototypeFrame("before-click.png", width, height);
        var confirm = original ?? ResolutionReplay.Png(Frame("confirm"), width, height);
        var transition = ImageCodec.DecodePng(confirm);
        Assert.NotNull(reader.ReadCancel(transition, false, default));
        var warning = RequestDiagnosticReplay.MultiPrototypeFrame("after-click.png", width, height) ?? sample;
        var marked = ImageCodec.DecodePng(warning);
        for (int y = 137; y < 217; y++)
            Array.Copy(marked.Bgra, (1920 * y + 30) * 4, transition.Bgra, (1920 * y + 30) * 4, 85 * 4);
        Assert.Null(reader.ReadCancel(transition, false, default));
        if (original is not null)
        {
            foreach (var name in new[] { "after-click.png", "frame.png", "first-failure.png", "final.png" })
                CheckWarning(RequestDiagnosticReplay.MultiPrototypeFrame(name, width, height)!);
            var single = ImageCodec.DecodePng(warning);
            TestImageFactory.PasteBlock(single.Bgra, 1920, 180, 180, 225, 350, 20);
            Assert.Equal(PrototypeWarningKind.None, reader.ReadKind(single, default));
            Assert.Null(reader.ReadCancel(single, true, default));
        }

        // 一帧警告、随后只出现一次确认，不能多等一帧，也不能点击勾选框或执行。
        var queue = new Queue<byte[]>([confirm, warning, confirm]);
        var adb = new FakeAdbService(confirm) { ScreenshotProvider = queue.Dequeue };
        using var auto = new AutomationService(adb, new TemplateMatcher(), new TestLog(), textOcr: TapToNextOcrSamples.SharedOcr);
        var result = await new DevelopService(auto, new TestLog()).ConfirmAsync("replay", request, default, new Roi(968, 934, 360, 120));
        Assert.Equal(DevelopResult.MultiplePrototypesCanceled, result);
        Assert.Empty(queue);
        Assert.Equal(4, adb.Taps.Count);
        Assert.All(adb.Taps.Skip(2), tap => Assert.InRange(tap.X, 740, 790));

        // 取消键缺失时，已勾选且执行亮起也不得提交或宣称已取消。
        var missing = ImageCodec.DecodePng(sample);
        TestImageFactory.PasteBlock(missing.Bgra, 1920, 420, 165, 555, 910, 20);
        Assert.Equal(DevelopResult.Failed, await reader.HandleAsync(auto, "replay",
            request with { DevelopWaitTimeoutMs = 0 }, _ => { }, default, missing));
        Assert.Equal(4, adb.Taps.Count);

        // 已点警告取消但下一帧仍停在警告，不能把第一次取消当成可转入全部开发的依据。
        queue.Enqueue(warning);
        Assert.Equal(DevelopResult.Failed, await reader.HandleAsync(auto, "replay",
            request with { DevelopWaitTimeoutMs = 0 }, _ => { }, default, marked));
        Assert.Equal(5, adb.Taps.Count);
        Assert.InRange(adb.Taps[^1].X, 740, 790);

        // 如果等待第二层时已经收到亮态警告，普通执行按钮不能绕过警告分流。
        queue.Enqueue(sample);
        queue.Enqueue(confirm);
        var early = await new DevelopService(auto, new TestLog()).ConfirmAsync("replay", request, default,
            new Roi(968, 934, 360, 120));
        Assert.Equal(DevelopResult.MultiplePrototypesCanceled, early);
        Assert.Empty(queue);
        Assert.Equal(8, adb.Taps.Count);
        Assert.All(adb.Taps.TakeLast(2), tap => Assert.InRange(tap.X, 740, 790));

        void CheckWarning(byte[] png)
        {
            var frame = ImageCodec.DecodePng(png);
            Assert.Equal(PrototypeWarningKind.Multiple, reader.ReadKind(frame, default));
            Assert.NotNull(reader.ReadCancel(frame, true, default));
            Assert.Null(reader.ReadCancel(frame, false, default));
            Assert.Null(reader.ReadAuthorization(frame, false, default));
            Assert.Null(reader.ReadAuthorization(frame, true, default));
        }
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1280, 720)]
    public async Task DirectDevelopment_ProtectsBeforeSubmittingOrCancelsBothLayers(int width, int height)
    {
        // 仓库的脱敏确认帧保留按钮和比较箭头，前置机体被遮住。用原有锁素材构造可提前识别的对照。
        var confirm = ImageCodec.DecodePng(Frame("confirm"));
        var badge = ImageCodec.DecodePng(File.ReadAllBytes(ConfigService.ResolvePath(
            "resources/templates/develop/button/warning_card_lock.png")));
        for (int row = 0; row < badge.Height; row++)
            Array.Copy(badge.Bgra, row * badge.Width * 4, confirm.Bgra, ((300 + row) * 1920 + 226) * 4, badge.Width * 4);
        var locked = ResolutionReplay.Png(ImageCodec.EncodePng(confirm.Bgra, 1920, 1080), width, height);
        var hidden = ResolutionReplay.Png(Frame("confirm"), width, height);
        await ReplayProtection(locked, hidden, ResolutionReplay.Png(Frame("off"), width, height));
        if (width != 1280) return;
        foreach (var pair in CharacterRequestPageTests.DiagnosticFrames())
            await ReplayProtection(pair.Confirm, hidden, pair.Warning);
    }

    private static async Task ReplayProtection(byte[] locked, byte[] hidden, byte[] warning)
    {
        var request = DevelopConfirmationTests.Request() with { ProtectLockedDevelopment = true, DevelopWaitTimeoutMs = 4000 };
        var reader = new DevelopmentWarningRecognizer(request.ExecuteConfirmTemplatePath);
        Assert.True(reader.HasLockedSource(ImageCodec.DecodePng(locked), default));
        Assert.False(reader.HasLockedSource(ImageCodec.DecodePng(hidden), default));
        Assert.True(reader.Visible(ImageCodec.DecodePng(warning), default));
        // 每层只出现一帧。第一条路径不触碰第二层执行，第二条路径确实经过警告再逐层取消。
        await Replay([locked], [0, 1]);
        await Replay([hidden, warning, locked], [0, 1, 2, 3]);

        async Task Replay(byte[][] frames, int[] expected)
        {
            var queue = new Queue<byte[]>(frames);
            var adb = new FakeAdbService(hidden) { ScreenshotProvider = queue.Dequeue };
            var actions = new List<int>();
            adb.TapFailure = (_, _) => { actions.Add(adb.ScreenshotCount); return null; };
            using var auto = new AutomationService(adb, new TemplateMatcher(), new TestLog(), textOcr: TapToNextOcrSamples.SharedOcr);
            var result = await new DevelopService(auto, new TestLog()).ConfirmAsync("device", request, default,
                new Roi(968, 934, 360, 120));
            Assert.Equal(DevelopResult.LockedPrototypeCanceled, result);
            Assert.Empty(queue);
            Assert.Equal(expected, actions);
            Assert.All(adb.Taps.Take(frames.Length == 1 ? 1 : 2), tap => Assert.InRange(tap.X, 980, 1340));
            Assert.All(adb.Taps.Skip(frames.Length == 1 ? 1 : 2), tap => Assert.InRange(tap.X, 740, 790));
        }
    }

    [Fact]
    public async Task WarningWithoutCancelNeverExecutesEvenIfChecked()
    {
        var frame = ImageCodec.DecodePng(Frame("on"));
        TestImageFactory.PasteBlock(frame.Bgra, 1920, 420, 165, 555, 910, 20);
        var adb = new FakeAdbService(ImageCodec.EncodePng(frame.Bgra, 1920, 1080));
        using var auto = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        var request = DevelopConfirmationTests.Request() with { ProtectLockedDevelopment = true, DevelopWaitTimeoutMs = 0 };
        var reader = new DevelopmentWarningRecognizer(request.ExecuteConfirmTemplatePath);
        Assert.Equal(DevelopResult.Failed, await reader.HandleAsync(auto, "device", request, _ => { }, default));
        Assert.Empty(adb.Taps);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlreadyCheckedWarning_OnlyExecutesForCurrentUnprotectedRequest(bool current)
    {
        var adb = new FakeAdbService(Frame("on")) { ScreenshotProvider = () => throw new InvalidOperationException("不能丢弃已识别帧") };
        using var auto = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        var request = DevelopConfirmationTests.Request() with { ProtectLockedDevelopment = false, IsRequestCurrent = () => current };
        var reader = new DevelopmentWarningRecognizer(request.ExecuteConfirmTemplatePath);
        var result = await reader.HandleAsync(auto, "device", request, _ => { }, default, ImageCodec.DecodePng(Frame("on")));
        Assert.Equal(current ? (DevelopResult?)null : DevelopResult.Failed, result);
        if (current) Assert.InRange(Assert.Single(adb.Taps).X, 980, 1340);
        else Assert.Empty(adb.Taps);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplaysWarningActions(bool protect)
    {
        var initial = Frame("off");
        var second = Frame(protect ? "confirm" : "on");
        var adb = new FakeAdbService(initial);
        adb.ScreenshotProvider = () => adb.Taps.Count == 0 ? initial : second;
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        var request = DevelopConfirmationTests.Request() with { ProtectLockedDevelopment = protect, DevelopWaitTimeoutMs = 4000 };
        var reader = new DevelopmentWarningRecognizer(request.ExecuteConfirmTemplatePath);
        var outcome = await reader.HandleAsync(automation, "device", request, _ => { }, default);
        Assert.Equal(protect ? DevelopResult.LockedPrototypeCanceled : (DevelopResult?)null, outcome);
        Assert.Equal(2, adb.Taps.Count);
        Assert.InRange(adb.Taps[0].X, protect ? 590 : 1000, protect ? 950 : 1080);
        Assert.InRange(adb.Taps[1].X, protect ? 590 : 965, protect ? 950 : 1330);
    }

    [Theory]
    [InlineData("off", true, false)]
    [InlineData("on", true, true)]
    [InlineData("confirm", false, false)]
    public void ReadsControlsFromTheSameFrame(string name, bool warning, bool checkedBox)
    {
        var frame = ImageCodec.DecodePng(Frame(name));
        var reader = new DevelopmentWarningRecognizer("resources/templates/develop/button/button_execute.png");
        Assert.Equal(warning, reader.Visible(frame, default));
        Assert.Equal(warning, reader.ReadCancel(frame, true, default) is not null);
        Assert.Equal(!warning, reader.ReadCancel(frame, false, default) is not null);
        Assert.Equal(warning && !checkedBox, reader.ReadAuthorization(frame, false, default) is not null);
        Assert.Equal(checkedBox, reader.ReadAuthorization(frame, true, default) is not null);
    }
}
