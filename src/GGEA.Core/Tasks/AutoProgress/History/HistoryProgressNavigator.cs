using GGEA.App.Localization;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Logging;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>历史作品总览、节点和 BOSS 页面间的有界导航；每次点击都绑定新帧中的作品身份。</summary>
public sealed class HistoryProgressNavigator(AutomationService automation, HistoryStageVision vision,
    HistoryStageCatalog catalog, HardStageEntry work, string serial, IGgeaLog log,
    Func<CancellationToken, Task> openMainStage,
    DownloadDialogService? downloadDialog = null, bool allowDownload = false)
{
    private readonly Lazy<IglooTabRecognizer> iglooTabs = new(() => new());

    // 只在同帧已确认本作品的关卡轨道上切页。切换动作只发送一次，等待新帧的选中态。
    internal async Task<IglooTabState> WaitForIglooTabAsync(bool selectAnother, CancellationToken ct, bool allowLocked = false)
    {
        bool tapped = false;
        var deadline = Environment.TickCount64 + GameTiming.ShortRecognitionTimeoutMs;
        do
        {
            var frame = await automation.CaptureScreenAsync(serial, ct);
            // 进入轨道时已确认页面。页签切换期间标题可能淡出，左下作品与页签仍须来自同一帧。
            if (await Task.Run(() => vision.ReadTrackWorkId(frame, ct), ct) == work.Id)
            {
                var state = iglooTabs.Value.Read(frame, ct);
                if (state == IglooTabState.Another || (!selectAnother && state != IglooTabState.Unknown) ||
                    (allowLocked && !tapped && state == IglooTabState.Locked))
                    return state;
                if (state == IglooTabState.Available && !tapped)
                {
                    await automation.TapAsync(serial, 430, 165, ct);
                    tapped = true;
                }
            }
        } while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct));
        throw new InvalidOperationException(L.Text("未确认 MS IGLOO 目标页签，已停止出击。"));
    }

    // ANOTHER 可用就是普通关已全部通关的游戏内证据；已有进度的账号直接接续。
    internal async Task<AutoProgressResult> RunIglooTracksAsync(
        Func<HardStageEntry, bool, CancellationToken, Task<AutoProgressResult>> runTrack, CancellationToken token)
    {
        int normalBattles = 0;
        if (await WaitForIglooTabAsync(true, token, allowLocked: true) == IglooTabState.Locked)
        {
            var normal = await runTrack(work.ForHistoryTab(false), false, token);
            if (!normal.Completed) return normal;
            normalBattles = normal.CompletedStages;
            await WaitForIglooTabAsync(true, token);
        }
        var result = await runTrack(work.ForHistoryTab(true), true, token);
        return result with { CompletedStages = normalBattles + result.CompletedStages };
    }

    /// <summary>允许从已知历史页继续；仅未知入口才恢复主界面和主要关卡，战斗中不调用本方法。</summary>
    public async Task<HistoryProgressObservation> OpenOverviewAsync(CancellationToken ct)
    {
        await OpenWorkAsync(ct);
        return await ReadOverviewAsync(ct);
    }

    private async Task OpenWorkAsync(CancellationToken ct)
    {
        var state = await ObserveAsync(ct);
        var entry = await PageObservation.ConfirmAsync(state, () => ObserveAsync(ct),
            (frame, _) => Task.FromResult(frame.Page != HistoryPageKind.Unknown || frame.Entry is not null || frame.MainStageTitle),
            GameTiming.ConfirmationIntervalMs, ct);
        if (!entry.Confirmed) await openMainStage(ct);
        var opened = await new HistoryStageNavigationService(automation, vision, serial, log)
            .OpenAsync(work, catalog.Works.Count, ct);
        if (!opened.Success) throw new InvalidOperationException(opened.Message);
    }

    /// <summary>略过允许重进攻略度 100% 的作品。总览仍须核实作品，通关与否由目标 HARD 的标记决定。</summary>
    internal async Task OpenHardTrackAsync(CancellationToken ct)
    {
        await OpenWorkAsync(ct);
        await EnterPartAsync(HistoryProgressStep.Stage, ct);
    }

    /// <summary>攻略度需要同作品连续两帧一致，未知状态由流程决策阻止推进。</summary>
    public Task<HistoryProgressObservation> ReadOverviewAsync(CancellationToken ct) =>
        PageObservation.ReadAsync(() => ReadOverviewPairAsync(ct), ct);

    private async Task<HistoryProgressObservation> ReadOverviewPairAsync(CancellationToken ct)
    {
        var state = await WaitForPageAsync(HistoryPageKind.Overview, ct);
        var deadline = Environment.TickCount64 + GameTiming.MinimumRecognitionWindowMs;
        HistoryProgressObservation? confirmed = null;
        while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct))
        {
            var next = await ObserveAsync(ct);
            Require(next, HistoryPageKind.Overview);
            confirmed = state.Progress == next.Progress ? next.Progress : null;
            if (confirmed is { Stage: not HistoryCompletion.Unknown } && (work.AnotherCount > 0 || confirmed.Boss != HistoryCompletion.Unknown)) break;
            state = next;
        }
        // 只攻略关卡时，两帧一致的关卡百分比就可交接；BOSS 数值缺失时仍不能授权挑战。
        return confirmed ?? new(HistoryCompletion.Unknown, HistoryCompletion.Unknown);
    }

    /// <summary>固定按钮仅在目标作品总览及对应攻略度授权后点击；锁定 BOSS 永远不授权。</summary>
    public async Task OpenPartAsync(HistoryProgressStep part, CancellationToken ct)
    {
        if (part is not (HistoryProgressStep.Stage or HistoryProgressStep.Boss))
            throw new ArgumentOutOfRangeException(nameof(part));
        var progress = await ReadOverviewAsync(ct);
        if (HistoryProgressDecision.Decide(progress) != part)
            throw new InvalidOperationException(L.Text("攻略度发生变化或未确认，未点击历史关卡入口。"));
        await EnterPartAsync(part, ct);
    }

    private async Task EnterPartAsync(HistoryProgressStep part, CancellationToken ct)
    {
        var button = part == HistoryProgressStep.Stage ? HistoryProgressDecision.StageButton : HistoryProgressDecision.BossButton;
        await automation.TapAsync(serial, button.X, button.Y, ct);
        if (part == HistoryProgressStep.Stage && downloadDialog is not null)
        {
            // 两类识别共用同一帧并在后台并行；每轮全部回收，避免留下仍操作 SIFT 的竞争任务。
            var capacity = new DownloadCapacityWatch(automation, log);
            var downloadTitle = new TemplateImages("resources/templates/entry/download_prompt.png");
            var waiter = new HistoryPartEntryWaiter(async token =>
            {
                var screen = await automation.CaptureScreenAsync(serial, token);
                await capacity.CheckAsync(serial, screen, token);
                var pageTask = Task.Run(() => vision.Inspect(screen, work.Id, token), token);
                var downloadTask = Task.Run(() => ReadEntryDownload(screen, downloadDialog, downloadTitle, token), token);
                await Task.WhenAll(pageTask, downloadTask);
                return (await pageTask, await downloadTask);
            }, (x, y, token) => automation.TapAsync(serial, x, y, token), log, Task.Delay, capacity.Start);
            await waiter.WaitAsync(work.Id, allowDownload, ct);
        }
        else
            await WaitForPageAsync(part == HistoryProgressStep.Stage ? HistoryPageKind.StageNodes : HistoryPageKind.Boss, ct);
    }

    /// <summary>沙漠地图的亮色背景会命中下载按钮，打断已确认的节点页。只有真实弹窗能中断作品复核。</summary>
    internal static DownloadDialogService.DownloadDialogButtons ReadEntryDownload(ScreenImage screen,
        DownloadDialogService dialog, TemplateImages title, CancellationToken ct)
    {
        // 出击确认也有相同的蓝色外框。复用下载标题的完整字形，不依赖下载大小或取消按钮同时亮起。
        if (!title.MatchesTitle(screen, new Roi(720, 150, 480, 175), .90, ct)) return new(null, null);
        var buttons = dialog.RecognizeForNavigation(screen);
        if (buttons.Download is not { } download || download.CenterX <= screen.Width / 2 ||
            !StageEntryButtonRecognizer.HasEnabledBlueFill(screen, download)) return new(null, null);
        return buttons.Cancel is { } cancel && cancel.X + cancel.Width <= download.X
            ? buttons : new(download, null);
    }

    /// <summary>结算后只从已确认的本作品节点/BOSS 页返回一层；未知页不盲点返回。</summary>
    public async Task<HistoryProgressObservation> ReturnOverviewAsync(CancellationToken ct)
    {
        var back = await PageObservation.ReadAsync(async () =>
        {
            var first = await ObserveAsync(ct);
            if (first.Page == HistoryPageKind.Overview && first.DetailWorkId == work.Id) return null;
            if (first.Page == HistoryPageKind.Unknown || first.DetailWorkId is null)
                throw new MissingPageEvidenceException(L.Text("未确认本作品的节点或 BOSS 页，未点击返回。"));
            if (first.DetailWorkId != work.Id || first.Page is not (HistoryPageKind.StageNodes or HistoryPageKind.Boss))
                throw new InvalidOperationException(L.Text("未确认本作品的节点或 BOSS 页，未点击返回。"));
            if (first.Back is null)
                throw new MissingPageEvidenceException(L.Text("未确认本作品的节点或 BOSS 页，未点击返回。"));
            return first.Back;
        }, ct);
        if (back is null) return await ReadOverviewAsync(ct);
        await automation.TapAsync(serial, back.CenterX, back.CenterY, ct);
        return await ReadOverviewAsync(ct);
    }

    /// <summary>节点页与 BOSS 页等待允许加载动画，成功必须有连续两帧的标题、布局和作品 Logo。</summary>
    public async Task<HistoryStageObservation> WaitForPageAsync(HistoryPageKind page, CancellationToken ct)
    {
        var confirmations = 0;
        var deadline = Environment.TickCount64 + GameTiming.ShortRecognitionTimeoutMs;
        HistoryStageObservation state;
        do
        {
            state = await ObserveAsync(ct);
            confirmations = state.Page == page && state.DetailWorkId == work.Id ? confirmations + 1 : 0;
            if (confirmations >= 2) return state;
            if (confirmations == 1) await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
        } while (confirmations == 1 || await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.RecognitionIntervalMs, ct));
        log.Warn($"等待历史作品 {work.Id} 的 {page} 页超时，最后观察：{state.Page}，作品 ID {state.DetailWorkId}。");
        throw new InvalidOperationException(L.Format($"等待历史作品 {work.Work} 的 {page} 页超时，停止操作。"));
    }

    /// <summary>截图沿用规格和网络安全入口；重型 Logo 识别不占用 WPF 线程。</summary>
    public async Task<HistoryStageObservation> ObserveAsync(CancellationToken ct)
    {
        var screen = await automation.CaptureScreenAsync(serial, ct);
        return await Task.Run(() => vision.Inspect(screen, work.Id, ct), ct);
    }

    /// <summary>供同帧节点/BOSS 识别复用，不跨截图保存授权。</summary>
    public void Require(ScreenImage screen, HistoryPageKind page, CancellationToken ct)
        => Require(vision.Inspect(screen, work.Id, ct), page);

    // 入口已经确认轨道与页签。换关时标题和出击按钮可能消失，节点仍须与本帧左下作品一致。
    internal void RequireTrackIdentity(ScreenImage screen, CancellationToken ct)
    {
        var id = vision.ReadTrackWorkId(screen, ct);
        if (id == work.Id) return;
        var message = L.Text("历史作品身份或当前页面不符，停止后续点击。");
        if (id is null) throw new MissingPageEvidenceException(message);
        throw new InvalidOperationException(message);
    }

    /// <summary>先确认本帧所属作品和页签，再按当前轨道解释编号。ANOTHER 解锁后不能再按 NORMAL 读取。</summary>
    internal bool HasUnlockedNextTrack(ScreenImage screen, HardStageEntry track, CancellationToken ct)
    {
        RequireTrackIdentity(screen, ct);
        if (track.Track == HistoryTrack.Default) return false;
        var state = iglooTabs.Value.Read(screen, ct);
        if (state == IglooTabState.Unknown || track.Track == HistoryTrack.Another && state != IglooTabState.Another)
            throw new MissingPageEvidenceException(L.Text("未确认 MS IGLOO 目标页签，已停止出击。"));
        return track.Track == HistoryTrack.Normal && state is IglooTabState.Available or IglooTabState.Another;
    }

    private void Require(HistoryStageObservation observation, HistoryPageKind page)
    {
        if (observation.DetailWorkId == work.Id && observation.Page == page) return;
        var message = L.Text("历史作品身份或当前页面不符，停止后续点击。");
        if ((observation.DetailWorkId is not null && observation.DetailWorkId != work.Id) ||
            (observation.Page != HistoryPageKind.Unknown && observation.Page != page))
            throw new InvalidOperationException(message);
        throw new MissingPageEvidenceException(message);
    }
}
