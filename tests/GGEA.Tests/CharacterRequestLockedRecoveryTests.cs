using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

public partial class CharacterRequestPageTests
{
    // 用分号分隔本地诊断包路径。保留原始帧，用户画面不随测试分发。
    internal static IEnumerable<(byte[] Confirm, byte[] Warning, byte[] Repeated)> DiagnosticFrames()
    {
        var paths = Environment.GetEnvironmentVariable("GGEA_TEST_LOCKED_DEVELOPMENT_ZIPS");
        if (string.IsNullOrWhiteSpace(paths)) yield break;
        foreach (var path in paths.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var zip = ZipFile.OpenRead(path);
            byte[] Read(string name)
            {
                using var source = (zip.GetEntry(name) ?? throw new InvalidDataException(name)).Open();
                using var png = new MemoryStream();
                source.CopyTo(png);
                return png.ToArray();
            }
            yield return (Read("before-click.png"), Read("after-click.png"), Read("frame.png"));
        }
    }

    [Theory]
    [InlineData(1920, 1080, true)]
    [InlineData(1280, 720, false)]
    public async Task RecoverLockedPrototype_CancelsEachDialogOnceEvenWhenAlreadyChecked(int width, int height, bool protect)
    {
        byte[] Frame(string name) => ResolutionReplay.Png(File.ReadAllBytes(Path.Combine(
            AppContext.BaseDirectory, $"Fixtures/Develop/locked_{name}.png")), width, height);
        var warning = Frame(protect ? "off" : "on");
        await ReplayLockedRecovery(Frame("confirm"), warning, warning, protect);
        if (!protect) return;
        foreach (var frames in DiagnosticFrames())
            await ReplayLockedRecovery(frames.Confirm, frames.Warning, frames.Repeated, protect);
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task RecoverMultiPrototype_CancelsOnceBeforeReturningToList(int width, int height)
    {
        var warning = RequestDiagnosticReplay.MultiPrototypeFrame("final.png", width, height)
            ?? RequestDiagnosticReplay.CheckedMultiPrototype(width, height);
        var confirm = RequestDiagnosticReplay.MultiPrototypeFrame("before-click.png", width, height)
            ?? ResolutionReplay.Png(File.ReadAllBytes(Path.Combine(
                AppContext.BaseDirectory, "Fixtures/Develop/locked_confirm.png")), width, height);
        var stale = RequestDiagnosticReplay.MultiPrototypeFrame("frame.png", width, height) ?? warning;
        await ReplayLockedRecovery(confirm, warning, stale, protect: false);
    }

    private static async Task ReplayLockedRecovery(byte[] confirm, byte[] warning, byte[] repeated, bool protect)
    {
        var request = WorkerRequest() with { ProtectLockedDevelopment = protect };
        var waiting = ImageCodec.DecodePng(warning);
        TestImageFactory.PasteBlock(waiting.Bgra, 1920, 400, 160, 555, 911, 20);
        var buttonsOnly = ImageCodec.DecodePng(confirm);
        TestImageFactory.PasteBlock(buttonsOnly.Bgra, 1920, 1920, 910, 0, 0, 20);
        var detail = Empty();
        Paste(detail, ConfigService.ResolvePath("resources/templates/develop/delivery/unit_detail.png"), 108, 32);
        Paste(detail, ConfigService.ResolvePath("resources/templates/develop/delivery/cancel.png"), 718, 960);
        var list = Encode(CreateList(false, true, true));
        // 警告取消后用点击前的确认页模拟退回。只有通用双按钮的过渡帧和每层旧帧都不能授权点击。
        var frames = new Queue<byte[]>([Encode(waiting), warning, repeated, Encode(buttonsOnly), confirm,
            confirm, Encode(detail), WorkerMap(request), list]);
        var adb = new FakeAdbService(list) { ScreenshotProvider = frames.Dequeue };
        var actedOn = new List<int>();
        adb.TapFailure = (_, _) => { actedOn.Add(adb.ScreenshotCount); return null; };
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log);
        using var ocr = new OnnxTextRecognizer();
        using var service = new CharacterRequestService(auto, log, ocr, development: request);
        Assert.True(await service.RecoverSlotListAsync("test", default));
        Assert.Empty(frames);
        Assert.Equal(new[] { 2, 5, 7, 8 }, actedOn);
        Assert.All(adb.Taps.Take(2), tap =>
        {
            Assert.InRange(tap.X, 740, 790);
            Assert.InRange(tap.Y, 965, 1015);
        });
        Assert.InRange(adb.Taps[2].X, 710, 850);
        Assert.InRange(adb.Taps[3].X, 0, 225);
        Assert.Empty(adb.Swipes);
    }
}
