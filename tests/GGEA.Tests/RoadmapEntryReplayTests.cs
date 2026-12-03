using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.Tests;

public partial class CharacterRequestPageTests
{
    [Theory]
    [InlineData("normal", false)]
    [InlineData("character", false)]
    [InlineData("delivery", false)]
    [InlineData("normal", true)]
    [InlineData("character", true)]
    [InlineData("delivery", true)]
    public async Task RoadmapEntryReplay(string entry, bool hideTitle)
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_ROADMAP_ENTRY_FRAME");
        var unitId = Environment.GetEnvironmentVariable("GGEA_TEST_ROADMAP_ENTRY_UNIT") ?? "1150000600";
        var native = File.ReadAllBytes(path ?? Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/ld-messer-landing.png"));
        var frame = ImageCodec.DecodePng(GameResolution.ReadPng(native).Normalize(native));
        if (hideTitle)
            for (var y = 0; y < 145; y++) Array.Clear(frame.Bgra, (y * frame.Width + 200) * 4, 700 * 4);
        var roadmap = Encode(frame);
        var selector = Empty();
        var title = ConfigService.ResolvePath("resources/templates/develop/title_develop.png");
        Paste(selector, title, 475, 275);
        var methods = Empty();
        PasteTemplate(methods, "title_obtain_methods.png", 830, 69);
        Paste(methods, ConfigService.ResolvePath("resources/templates/common/close.png"), 779, 934);
        PasteTemplate(methods, "source_develop.png", 772, 480);
        PasteTemplate(methods, "source_move.png", 1534, 495);
        var initial = Encode(entry == "normal" ? selector : methods);
        var unit = ConfigService.ResolvePath(DevelopmentRequestIndex.DeliveryTemplate(unitId));
        var request = new DevelopRequest
        {
            MainLayout = new() { Anchors = [new() { Name = "navDevelop", Width = 100, Height = 100 }] },
            DevelopLayout = new() { Anchors = [new() { Name = "firstRoadmap", X = 460, Y = 250, Width = 700, Height = 170 },
                new() { Name = "developTitle", X = 210, Y = 12, Width = 350, Height = 88 }] },
            RoadmapFirstTemplatePath = title, DevelopTitleTemplatePath = title, MsTemplatePath = unit, MsLargeTemplatePath = "",
            DevelopAllTemplatePath = "", DevelopAllDisabledTemplatePath = "", ExecuteDevelopTemplatePath = "",
            ExecuteConfirmTemplatePath = "", ShowcaseTapToNextTemplatePath = "", BackButtonTemplatePath = "",
            StepDelayMs = 0, NetworkSettleDelayMs = 0, TitleWaitMs = 1500
        };
        var adb = new FakeAdbService(roadmap);
        adb.ScreenshotProvider = () => entry == "normal" && adb.Taps.Count < 2 || entry == "delivery" && adb.Taps.Count == 0 ? initial : roadmap;
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        var develop = new DevelopService(auto, log, fixedUnitScales: true);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        // 通过实际入口后，在下一次操作前停止。回放只核验页面，不执行开发或交付。
        bool Passed() => log.Entries.Any(e => e.Message.Contains("已在路线图落点识别交付机体") || e.Message.Contains("已通过目标机体确认") || e.Message.Contains("已识别开发页标题"));
        adb.BeforeScreenshotAsync = (_, token) => { if (Passed()) stop.Cancel(); token.ThrowIfCancellationRequested(); return Task.CompletedTask; };
        adb.TapFailure = (_, _) => Passed() ? new OperationCanceledException(stop.Token) : null;
        using var ocr = new OnnxTextRecognizer();
        async Task Run()
        {
            if (entry == "normal")
                await develop.FindAndTapMsAsync("replay", request.MainLayout, request.DevelopLayout, title, unit, "", title,
                    stepDelayMs: 0, networkSettleDelayMs: 0, titleWaitMs: request.TitleWaitMs, ct: stop.Token);
            else if (entry == "character")
                await develop.DevelopForCharacterAsync("replay", new(new("test", "", unitId, "", unit, 1, 0), 0), request, stop.Token);
            else
                await new DeliveryDevelopmentService(auto, log, ocr).FromMethodsAsync("replay",
                    new(unitId, "", 1) { RoleId = Environment.GetEnvironmentVariable("GGEA_TEST_DELIVERY_ROLE") ?? "",
                        Number = 2 }, new(false, false), request, stop.Token);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        Assert.True(Passed(), string.Join("\n", log.Entries.Select(e => e.Message)));
        if (entry == "delivery" && unitId == "1400003400")
        {
            Assert.Equal((625, 413), adb.Taps.Last());
            Assert.Contains(log.Entries, e => e.Message.Contains("分图 140002 左侧目标"));
        }
        if (entry == "delivery") Assert.Contains(log.Entries, e => e.Message.Contains($"已在路线图落点识别交付机体 {unitId}"));
        else if (hideTitle) Assert.Contains(log.Entries, e => e.Message.Contains("已通过目标机体确认"));
        else if (path is not null) Assert.Contains(log.Entries, e => e.Message.Contains("已识别开发页标题"));
    }
}
