using System.IO;
using System.IO.Compression;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>只读本地诊断包及原生历史列表截图，不将账号画面带入源码或发布包。</summary>
public sealed class HistoryRecognitionReplayTests
{
    private static HistoryStageVision CreateVision() => new(
        HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json")),
        ConfigService.ResolvePath("resources/templates/stage"));

    private static ScreenImage Read(ZipArchive report, string frame)
    {
        using var stream = report.GetEntry(frame + ".png")!.Open();
        using var data = new MemoryStream();
        stream.CopyTo(data);
        // 诊断帧已经过设备归一化，不能再次缩小到 720P。
        return ImageCodec.DecodePng(data.ToArray());
    }

    /// <summary>末屏只有 5 到 1。0083 必须找回，其他目标不在本屏时不能把相似作品当成可点候选。</summary>
    [Theory]
    [InlineData(1, 10, 9)]
    [InlineData(2, 4, 3)]
    [InlineData(3, 6, 5)]
    [InlineData(4, 7, 5)]
    public void ObservedList_OnlySelectsVisibleWork(int number, int target, int selected)
    {
        var prefix = Environment.GetEnvironmentVariable("GGEA_TEST_HISTORY_REPORT_PREFIX");
        if (string.IsNullOrWhiteSpace(prefix)) return;
        using var report = ZipFile.OpenRead($"{prefix}-{number}.zip");
        using var vision = CreateVision();
        foreach (var name in new[] { "before-click", "first-failure", "recovery" })
        {
            var page = vision.Inspect(Read(report, name), target, default);
            Assert.Equal(HistoryPageKind.List, page.Page);
            Assert.Equal(selected, page.SelectedWorkId);
            Assert.NotNull(page.Go);
            if (target == 4)
            {
                var card = Assert.IsType<Roi>(page.Candidate);
                Assert.InRange(card.CenterX, 190, 325);
                Assert.InRange(card.CenterY, 335, 430);
            }
            else Assert.Null(page.Candidate);
        }
    }

    /// <summary>下载前的弹窗和两张真实节点帧走生产识别器及等待器。全程只允许一次下载点击。</summary>
    [Fact]
    public async Task ObservedDownload_ConfirmsBanditAndRejectsDecemberSky()
    {
        var prefix = Environment.GetEnvironmentVariable("GGEA_TEST_HISTORY_REPORT_PREFIX");
        if (string.IsNullOrWhiteSpace(prefix)) return;
        using var report = ZipFile.OpenRead($"{prefix}-5.zip");
        using var vision = CreateVision();
        var log = new TestLog();
        var matcher = new TemplateMatcher();
        using var automation = new AutomationService(new FakeAdbService([]), matcher, log);
        var app = new AppConfig();
        var dialog = new DownloadDialogService(automation, matcher, log, ConfigService.ResolvePath(app.DownloadTemplate),
            ConfigService.ResolvePath(app.DownloadCancelTemplate), app.DefaultMatchThreshold);
        var names = new Queue<string>(["before-click", "after-click", "first-failure"]);
        var taps = new List<(int, int)>();
        long elapsed = 0;
        var waiter = new HistoryPartEntryWaiter(ct =>
        {
            var name = names.Dequeue();
            var frame = Read(report, name);
            var page = vision.Inspect(frame, 9, ct);
            var buttons = dialog.Recognize(frame);
            if (name == "before-click") Assert.NotNull(buttons.Download);
            else
            {
                Assert.Null(buttons.Download);
                Assert.Equal(HistoryPageKind.StageNodes, page.Page);
                Assert.Equal(9, page.DetailWorkId);
                Assert.Equal(9, vision.ReadTrackWorkId(frame, ct));
            }
            return Task.FromResult((page, buttons));
        }, (x, y, _) => { taps.Add((x, y)); return Task.CompletedTask; }, log,
            (ms, _) => { elapsed += ms; return Task.CompletedTask; }, tickCount: () => elapsed);
        await waiter.WaitAsync(9, true, default);
        Assert.Empty(names);
        Assert.Single(taps);
        Assert.InRange(elapsed, 1L, 15000L);
        var recovery = Read(report, "recovery");
        Assert.Equal(9, vision.Inspect(recovery, 1, default).DetailWorkId);
        // 抹去独立副标题，只剩相同主标题时，目标参数不能决定识别结果。
        for (var y = 878; y < 917; y++)
            Array.Clear(recovery.Bgra, (y * recovery.Width + 65) * 4, 345 * 4);
        Assert.Null(vision.ReadTrackWorkId(recovery, default));
    }

    /// <summary>原生上、中、下屏补足诊断包未保存的中间视野；包括同系列误点、标题遮挡和浅色海报。</summary>
    [Theory]
    [InlineData(1920)]
    [InlineData(1280)]
    public void NativeList_SeesIntermediateRowsAndBrightAstray(int width)
    {
        var dir = Environment.GetEnvironmentVariable("GGEA_TEST_HISTORY_LIST_DIR");
        if (string.IsNullOrWhiteSpace(dir)) return;
        using var vision = CreateVision();
        ScreenImage Frame(string name) => ResolutionReplay.Screen(
            File.ReadAllBytes(Path.Combine(dir, name + ".png")), width, width * 9 / 16);

        var upper = Frame("history");
        var overlap = Frame("overlap");
        var lower = Frame("lower");
        void Card(ScreenImage screen, int id, int centerY)
        {
            var page = vision.Inspect(screen, id, default);
            Assert.Equal(HistoryPageKind.List, page.Page);
            var card = Assert.IsType<Roi>(page.Candidate);
            Assert.InRange(card.CenterY, centerY - 45, centerY + 45);
        }
        Card(upper, 10, 355);
        Card(upper, 7, 820);
        Card(overlap, 7, 280);
        Card(overlap, 6, 435);
        Card(lower, 4, 400);
        Card(lower, 2, 715);
        Assert.Null(vision.Inspect(lower, 7, default).Candidate);
        Assert.Null(vision.Inspect(Frame("middle"), 6, default).Candidate);
        Assert.False(vision.Inspect(Frame("main"), 2, default).HistoryTitle);
        foreach (var name in new[] { "astray", "astray-next" })
        {
            var frame = Frame(name);
            var selected = vision.Inspect(frame, 2, default);
            Assert.True(selected.HistoryTitle);
            Assert.Equal(2, selected.SelectedWorkId);
            Assert.NotNull(selected.Go);
            // 只遮标题，背后的列表须有独立证据。首次入场仍须完整标题。
            for (var y = 0; y < 110; y++)
                Array.Clear(frame.Bgra, (y * frame.Width + 215) * 4, 300 * 4);
            var changed = vision.Inspect(frame, 2, default);
            Assert.False(changed.HistoryTitle);
            Assert.Equal(HistoryPageKind.Unknown, changed.Page);
            Assert.Null(changed.Go);
            Assert.Null(changed.SelectedWorkId);
            Assert.Equal(2, changed.ListContinuation?.SelectedId);
        }
    }
}
