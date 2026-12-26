using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Device;
using GGEA.App.Localization;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>单次 AP 任务的历史导航。执行略过前用按钮所在的同一帧复核目标，结算后只读确认。</summary>
internal interface IHistoryApNavigation : IDisposable
{
    Task<StageNavigationResult> OpenAsync(string serial, UiLayout mainLayout, UiLayout stageLayout,
        int workId, CancellationToken ct);
    Task<StageNavigationResult> SelectAsync(int target, CancellationToken ct);
    bool IsExpectedHard(ScreenImage frame, CancellationToken ct);
    Task<StageNavigationResult> ConfirmAsync(int target, CancellationToken ct);
}

/// <summary>独立保存已进入的历史作品和选关结果，复用推图的作品导航、下载许可和节点布局。</summary>
internal sealed class HistoryHardNavigation(StageService stages, HistoryStageCatalog catalog,
    IAdbService adb, TemplateMatcher matcher, OnnxTextRecognizer ocr, DownloadDialogService downloadDialog,
    bool allowDownload, string nodeDirectory, Func<string, CancellationToken, Task> requireHome) : IHistoryApNavigation
{
    private sealed record Track(string Serial, UiLayout Layout, HardStageEntry Work);
    private readonly OnnxStageNumberRecognizer _numbers = new(ocr);
    private HistoryStageVision? _vision;
    private StageNodeRecognizer? _nodes;
    private Track? _track;
    private int? _selected;

    public async Task<StageNavigationResult> OpenAsync(string serial, UiLayout mainLayout, UiLayout stageLayout,
        int workId, CancellationToken ct)
    {
        _track = null;
        _selected = null;
        ct.ThrowIfCancellationRequested();
        var work = catalog.Works.SingleOrDefault(item => item.Id == workId);
        if (work is not { HardCount: > 0, AnotherCount: 0 })
            return StageNavigationResult.Fail(StageNavigationFailure.WorkNotConfigured,
                L.Format($"历史作品 {workId} 未配置 HARD 关卡。"));

        stages.Context.Invalidate();
        var automation = stages.Automation;
        try
        {
            // 只在首次进入历史时加载整套竞争 Logo，后续切换作品复用，不能按 AP 勾选项裁剪竞争集合。
            _vision ??= await Task.Run(() => new HistoryStageVision(catalog,
                ConfigService.ResolvePath("resources/templates/stage"), ocr), ct);
            _nodes ??= new StageNodeRecognizer(adb, matcher, automation.Log, nodeDirectory,
                numberRecognizer: _numbers, evidence: automation.RecognitionEvidence, layout: StageNodeLayout.History);
            _nodes.ValidateForProgress();
            var navigation = new HistoryProgressNavigator(automation, _vision, catalog, work, serial, automation.Log,
                async token =>
                {
                    await requireHome(serial, token);
                    await stages.OpenMainStageForHistoryAsync(serial, mainLayout, stageLayout, token);
                }, downloadDialog, allowDownload);
            await navigation.OpenHardTrackAsync(ct);
            _track = new(serial, stageLayout, work);
            return StageNavigationResult.Ok(work.Work);
        }
        catch (InvalidOperationException ex) when (ex.GetType() == typeof(InvalidOperationException))
        {
            return StageNavigationResult.Fail(StageNavigationFailure.InitialLocationFailed, ex.Message);
        }
    }

    public async Task<StageNavigationResult> SelectAsync(int target, CancellationToken ct)
    {
        _selected = null;
        if (_track is not { } track || _vision is null || _nodes is null) return NoTrack();
        var result = await stages.SelectOnHardTrackAsync(track.Serial, track.Layout, track.Work, target, _nodes, ct, _vision);
        if (result.Success) _selected = target;
        else if (result.Failure != StageNavigationFailure.WorkStageLocked) _track = null;
        return result;
    }

    // 历史 NORMAL 同样有略过和 3/3。只核对本帧实际选中的已通过 HARD，不能沿用上一次点击或次数。
    public bool IsExpectedHard(ScreenImage frame, CancellationToken ct) => InspectSelection(frame, ct).Matches;

    private (bool Matches, int? Work, StageNodeRecognition? Node) InspectSelection(ScreenImage frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_track is not { } track || _selected is not int expected) return default;
        var work = _vision?.ReadTrackWorkId(frame, ct);
        var node = work == track.Work.Id ? _nodes?.RecognizeSelected(frame, track.Work, ct) : null;
        var matches = node is { Kind: WorkStageKind.Hard, Position: not null, Number: int number, HasPassed: true }
                      && number == expected;
        return (matches, work, node);
    }

    /// <summary>结算后的短暂转场只等待预期节点重新出现，超时撤销授权，不点关卡或再次执行。</summary>
    public async Task<StageNavigationResult> ConfirmAsync(int target, CancellationToken ct)
    {
        if (_track is not { } track || target != _selected) return NoTrack();
        var automation = stages.Automation;
        var deadline = automation.ActiveTickCount + GameTiming.ShortRecognitionTimeoutMs;
        ScreenImage screen;
        (bool Matches, int? Work, StageNodeRecognition? Node) observed;
        do
        {
            screen = await automation.CaptureScreenAsync(track.Serial, ct);
            observed = await Task.Run(() => InspectSelection(screen, ct), ct);
            if (observed.Matches)
                return StageNavigationResult.Ok($"{track.Work.Work} HARD {target}");
        } while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct,
                     automation.ActiveTickCount));
        _selected = null;
        _track = null;
        await automation.GlobalScreens.CheckAbnormalScreenAsync(screen, ct);
        automation.Log.Warn($"等待略过返回历史作品 {track.Work.Id} HARD {target} 超时，最后观察作品 " +
            $"{observed.Work?.ToString() ?? "?"}，{observed.Node?.Message ?? "未确认选中节点"}。");
        return StageNavigationResult.Fail(StageNavigationFailure.TitleNotRecognized,
            L.Format($"略过后未确认仍选中 {track.Work.Work} 的 HARD {target}，已停止后续操作。"));
    }

    private static StageNavigationResult NoTrack() => StageNavigationResult.Fail(StageNavigationFailure.InvalidContext,
        L.Text("当前设备或作品与选关记录不一致，已停止选关。"));

    public void Dispose()
    {
        _track = null;
        _selected = null;
        _nodes?.Dispose();
        _numbers.Dispose();
        _vision?.Dispose();
    }
}
