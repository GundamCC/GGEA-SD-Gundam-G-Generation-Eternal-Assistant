using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>按历史关卡实际入场顺序核对下载提示、作品身份和点击次数，不连接设备。</summary>
public sealed class HistoryDetailReplayTests
{
    private static DownloadDialogService Dialog(AutomationService automation, TemplateMatcher matcher, TestLog log) =>
        new(automation, matcher, log, ConfigService.ResolvePath("resources/templates/dialog/download.png"),
            ConfigService.ResolvePath("resources/templates/dialog/cancel.png"), new AppConfig().DefaultMatchThreshold);

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1920, 1080)]
    public void JapaneseDialog_RejectsSameBlueButtonOnSortieConfirmation(int width, int height)
    {
        // 语言资源会话覆盖范围仅限本测试，结束后恢复调用前配置。
        var language = ConfigService.Resources.Language;
        try
        {
            ConfigService.ApplyResourceLanguage(new AppConfig { GameServer = "japan", GameLanguage = "ja" });
            var matcher = new TemplateMatcher();
            var log = new TestLog();
            using var automation = new AutomationService(new FakeAdbService([]), matcher, log);
            var dialog = Dialog(automation, matcher, log);
            var title = new TemplateImages("resources/templates/entry/download_prompt.png");
            DownloadDialogService.DownloadDialogButtons Read(string name)
            {
                var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Sortie", name + ".png");
                var screen = ResolutionReplay.Screen(File.ReadAllBytes(path), width, height);
                return HistoryProgressNavigator.ReadEntryDownload(screen, dialog, title, default);
            }
            var popup = Read("ja-download-dialog");
            Assert.NotNull(popup.Download);
            Assert.NotNull(popup.Cancel);
            Assert.True(popup.Cancel.CenterX < popup.Download.CenterX);
            var other = Read("ja-empty-warning");
            Assert.Null(other.Download);
            Assert.Null(other.Cancel);
        }
        finally
        {
            ConfigService.ApplyResourceLanguage(new AppConfig
                { GameServer = language == "ja" ? "japan" : "worldwide", GameLanguage = language });
        }
    }

    /// <summary>下载只出现一帧。实际失败帧的沙地不能重置连续两帧的作品核验，也不能在无需下载时触发点击。</summary>
    [Theory]
    [InlineData(10, true)]
    [InlineData(10, false)]
    [InlineData(9, true)]
    public async Task RealNodes_OnlyTheDownloadPromptInterruptsConfirmation(int workId, bool prompt)
    {
        var prefix = Environment.GetEnvironmentVariable(workId == 10
            ? "GGEA_TEST_HISTORY_720P_PREFIX" : "GGEA_TEST_HISTORY_REPORT_PREFIX");
        if (string.IsNullOrWhiteSpace(prefix)) return;
        using var archive = ZipFile.OpenRead($"{prefix}-{(workId == 10 ? 2 : 5)}.zip");
        using var vision = new HistoryStageVision(
            HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json")),
            ConfigService.ResolvePath("resources/templates/stage"));
        var matcher = new TemplateMatcher();
        var log = new TestLog();
        using var automation = new AutomationService(new FakeAdbService([]), matcher, log);
        var dialog = Dialog(automation, matcher, log);
        var title = new TemplateImages("resources/templates/entry/download_prompt.png");
        var frames = new Queue<string>(prompt ? ["before-click", "after-click", "first-failure"] :
            ["first-failure", "recovery"]);
        var taps = new List<(int X, int Y)>();
        long elapsed = 0;
        var waiter = new HistoryPartEntryWaiter(ct =>
        {
            var name = frames.Dequeue();
            using var stream = archive.GetEntry(name + ".png")!.Open();
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            var screen = ImageCodec.DecodePng(bytes.ToArray());
            var page = vision.Inspect(screen, workId, ct);
            var buttons = HistoryProgressNavigator.ReadEntryDownload(screen, dialog, title, ct);
            if (name == "before-click") Assert.NotNull(buttons.Download);
            else
            {
                Assert.Null(buttons.Download);
                Assert.Equal(HistoryPageKind.StageNodes, page.Page);
                Assert.Equal(workId, page.DetailWorkId);
            }
            return Task.FromResult((page, buttons));
        }, (x, y, _) => { taps.Add((x, y)); return Task.CompletedTask; }, log,
            (ms, _) => { elapsed += ms; return Task.CompletedTask; }, tickCount: () => elapsed);
        await waiter.WaitAsync(workId, true, default);
        Assert.Empty(frames);
        if (prompt) Assert.Equal((1149, 850), Assert.Single(taps));
        else Assert.Empty(taps);
        Assert.Equal((prompt ? GameTiming.RecognitionIntervalMs : 0L) + GameTiming.ConfirmationIntervalMs, elapsed);
    }
}
