using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public partial class CharacterRequestPageTests
{
    private static byte[] RequestActionFrame(int width, string button, string title = "title_development.png")
    {
        var frame = Empty();
        PasteTemplate(frame, "title_character_requests.png", 216, 17);
        PasteTemplate(frame, "button_next_character.png", 1869, 502);
        Paste(frame, ConfigService.ResolvePath("resources/templates/common/back.png"), 40, 14);
        PasteTemplate(frame, title, 1403, 246);
        PasteTemplate(frame, "button_accept.png", 1442, 798);
        if (button != "accept") PasteTemplate(frame, $"button_{button}.png", 1584, 837);
        return TestImageFactory.ThroughResolution(Encode(frame), width);
    }

    private static byte[] CommunicationFrame(int width, bool header = true, bool skip = true)
    {
        var frame = Empty();
        if (header) PasteTemplate(frame, "dialog_com_frame.png", 262, 145);
        PasteTemplate(frame, "dialog_panel_corner.png", 249, 891);
        if (skip) PasteTemplate(frame, "dialog_skip.png", 1694, 32);
        DismantleEntryTests.Paste(frame.Bgra, MainScreenDetector.DefaultOptions.InactiveTemplatePath, 27, 984);
        return TestImageFactory.ThroughResolution(Encode(frame), width);
    }

    private static void CheckDialogueSkip((int X, int Y) tap)
    {
        Assert.InRange(tap.X, 1759, 1765);
        Assert.InRange(tap.Y, 62, 68);
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task DialogueReplay_AcceptWaitsForOriginalDevelopmentAction(int width)
    {
        var list = CreateList(true, false, true);
        for (var y = 604; y < 678; y++) Array.Clear(list.Bgra, (y * 1920 + 726) * 4, 166 * 4);
        var slots = TestImageFactory.ThroughResolution(Encode(list), width);
        var accept = RequestDiagnosticReplay.DialogueFrame("before-click.png", width) ?? RequestActionFrame(width, "accept");
        var pressed = RequestDiagnosticReplay.DialogueFrame("after-click.png", width) ?? accept;
        var talk = RequestDiagnosticReplay.DialogueFrame("frame.png", width) ?? CommunicationFrame(width);
        // 原包停在台词页。另插入字形清晰但业务错误的「交付」、其他类型的「挑战」，再补上正确的开发详情。
        var frames = new Queue<byte[]>([slots, accept, pressed, RequestActionFrame(width, "deliver"),
            RequestActionFrame(width, "challenge", "title_strengthen_troops.png"), talk,
            RequestActionFrame(width, "challenge"), slots, slots]);
        var adb = new FakeAdbService(slots) { ScreenshotProvider = frames.Dequeue };
        var clicks = new List<int>();
        adb.TapFailure = (_, _) => { clicks.Add(adb.ScreenshotCount); return null; };
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        // 只承接模式确认挑战后返回，不能真的进入机体开发。
        using var service = new CharacterRequestService(auto, log);
        var result = await service.RunFromListAsync("test");
        Assert.Equal(1, result.Accepted);
        Assert.Equal(0, result.Reported);
        Assert.Empty(result.FailedRoles);
        Assert.Empty(frames);
        Assert.Equal(new[] { 1, 2, 6, 7 }, clicks);
        Assert.Equal((427, 410), adb.Taps[0]);
        Assert.InRange(adb.Taps[1].X, 1620, 1626);
        CheckDialogueSkip(adb.Taps[2]);
        Assert.InRange(adb.Taps[3].X, 30, 215);
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task DialogueReplay_ListRecoveryIgnoresPressedButtonAndRepeatedSpeech(int width)
    {
        var pressed = RequestDiagnosticReplay.DialogueFrame("after-click.png", width) ?? Encode(Empty());
        var talk = RequestDiagnosticReplay.DialogueFrame("frame.png", width) ?? CommunicationFrame(width);
        var next = RequestDiagnosticReplay.DialogueFrame("final.png", width) ?? talk;
        var list = TestImageFactory.ThroughResolution(Encode(CreateList(false, true, true)), width);
        var frames = new Queue<byte[]>([pressed, talk, next, RequestActionFrame(width, "report"), list]);
        var adb = new FakeAdbService(list) { ScreenshotProvider = frames.Dequeue };
        var clicks = new List<int>();
        adb.TapFailure = (_, _) => { clicks.Add(adb.ScreenshotCount); return null; };
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        using var service = new CharacterRequestService(auto, log);
        Assert.True(await service.RecoverSlotListAsync("test", default));
        Assert.Empty(frames);
        Assert.Equal(new[] { 2, 4 }, clicks);
        CheckDialogueSkip(adb.Taps[0]);
        Assert.InRange(adb.Taps[1].X, 30, 215);
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task DialogueReplay_HomeRecoveryBlocksFooterUntilCommunicationCloses(int width)
    {
        var talk = RequestDiagnosticReplay.DialogueFrame("recovery.png", width) ?? CommunicationFrame(width);
        var next = RequestDiagnosticReplay.DialogueFrame("followup-1/frame.png", width) ?? talk;
        var home = Empty();
        DismantleEntryTests.Paste(home.Bgra, MainScreenDetector.DefaultOptions.ActivatedTemplatePath, 20, 978);
        var active = TestImageFactory.ThroughResolution(Encode(home), width);
        var frames = new Queue<byte[]>([talk, next, active, active]);
        var adb = new FakeAdbService(active) { ScreenshotProvider = frames.Dequeue };
        var log = new TestLog();
        var navigator = new MainScreenNavigator(new MainScreenDetector(adb, new TemplateMatcher(), log), adb, log);
        Assert.True(await navigator.RecoverAfterFailureAsync("test", 15000, 0, 165, 1032, default, 1));
        Assert.Empty(frames);
        Assert.Collection(adb.Taps, CheckDialogueSkip, tap => Assert.Equal((165, 1032), tap));
    }

    [Fact]
    public void DialogueReplay_RequiresPanelAndCurrentSkipAndNeverReusesCoordinates()
    {
        var dialogue = new CharacterRequestDialogue();
        var noHeader = ImageCodec.DecodePng(CommunicationFrame(1920, header: false));
        var noSkip = ImageCodec.DecodePng(CommunicationFrame(1920, skip: false));
        Assert.Null(dialogue.Observe(noHeader, default));
        Assert.Null(dialogue.Observe(noSkip, default)!.Skip);
        Assert.Null(dialogue.Observe(noSkip, default)!.Skip);
        Assert.False(dialogue.SkipIssued);
        // 先识别通讯框，再只出现一帧略过，CAM 此时已经消失。
        Assert.NotNull(dialogue.Observe(noHeader, default)!.Skip);
        Assert.Null(dialogue.Observe(noHeader, default)!.Skip);
    }
}
