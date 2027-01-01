using GGEA.App.Automation;
using GGEA.App.Device;
using GGEA.App.Localization;
using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>队列结果同时区分已完成作品和本次成功战斗数，不能把部分完成报告为全部完成。</summary>
public sealed record AutoProgressResult(bool Completed, int CompletedWorks, int CompletedStages, string Message)
{
    internal bool KeepScreen { get; init; }
}

/// <summary>跟随游戏当前选择推进作品队列；编号观察用于记录和终点确认，不作为出击入口的前置条件。</summary>
public sealed class AutoProgressRunner
{
    // 计数只属于本次调用。识别中断与正常停止共用这份记录，不能靠出击次数补算通关数。
    private sealed class RunProgress
    {
        public int CompletedWorks;
        public int CompletedStages;
        public void Credit()
        {
            CompletedStages++;
            ProgressTrace.Stage("stage-confirmed");
        }
        public AutoProgressResult Failed(string message) => new(false, CompletedWorks, CompletedStages, message);
    }

    private readonly Func<HardStageEntry, CancellationToken, Task<StageNodeRecognition>> _openWork;
    private readonly Func<HardStageEntry, CancellationToken, Task<StageNodeRecognition>> _readCurrentWork;
    private readonly Func<StageNodeRecognition, CancellationToken, Task<AutoProgressBattleResult>> _runStage;
    private readonly Func<HardStageEntry, CancellationToken, Task<bool>>? _restoreWork;

    // 与关卡读取器共用设备的有效时间；一次读取本身也可能用掉整个等待窗口。
    internal Func<long> ActiveTickCount { get; init; } = static () => Environment.TickCount64;
    internal int ProgressTimeoutMs { get; init; } = GameTiming.RecognitionTimeoutMs;

    /// <summary>首次进入、原页选关复核与战斗分别注入；原页读取不能暗中回退为主界面导航。</summary>
    public AutoProgressRunner(Func<HardStageEntry, CancellationToken, Task<StageNodeRecognition>> openWork,
        Func<HardStageEntry, CancellationToken, Task<StageNodeRecognition>> readCurrentWork,
        Func<StageNodeRecognition, CancellationToken, Task<AutoProgressBattleResult>> runStage,
        Func<HardStageEntry, CancellationToken, Task<bool>>? restoreWork = null)
    {
        _openWork = openWork; _readCurrentWork = readCurrentWork; _runStage = runStage;
        _restoreWork = restoreWork;
    }

    /// <summary>同一作品在选关页直接读取进度；仅首次、换作品或已确认退出作品页时重新导航。</summary>
    public async Task<AutoProgressResult> RunAsync(IReadOnlyList<HardStageEntry> works,
        Action<string> report, CancellationToken ct)
    {
        if (works.Count == 0) return new(false, 0, 0, L.Text("请先添加推图作品。"));
        var progress = new RunProgress();
        try
        {
            return await RunCoreAsync(works, report, progress, ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or GameProcessExitedException)
        {
            // 即使游戏被系统结束，也保留本作品已复核的进度。设备的退出状态会阻止队列恢复导航。
            return progress.Failed(ex.Message);
        }
    }

    /// <summary>页签、节点采样和 NEXT 复核共用剩余时间。暂停时设备时钟冻结，恢复后只等尚未用掉的时间。</summary>
    private async Task<StageNodeRecognition?> ReadUntilAsync(HardStageEntry work, long deadline, CancellationToken ct)
    {
        if (ActiveTickCount() >= deadline) return null;
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var stopTimer = new CancellationTokenSource();
        var timer = CancelWhenExpiredAsync();
        try
        {
            // 必须等待本轮设备操作退出，不能在超时后留下可能继续截图或点击的任务。
            var node = await _readCurrentWork(work, read.Token);
            return read.IsCancellationRequested ? null : node;
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            stopTimer.Cancel();
            await timer;
        }

        async Task CancelWhenExpiredAsync()
        {
            try
            {
                while (deadline - ActiveTickCount() is var remaining && remaining > 0)
                    await Task.Delay((int)remaining, stopTimer.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopTimer.IsCancellationRequested) { return; }
            await read.CancelAsync().ConfigureAwait(false);
        }
    }

    private static string UnconfirmedSortie => L.Text("已返回选关页，但未确认原关已通过或已推进到下一关。为避免重复消耗 AP，已停止本关。");

    private static string ProgressTimeout(HardStageEntry work, StageNodeRecognition node)
    {
        if (work.IncludeExpert && node.Kind == WorkStageKind.Hard && node.Number == work.HardCount && node.HasPassed)
            return L.Text("未确认 EXPERT 1 已解锁，已停止出击。请先将全部 NORMAL 和 HARD 关卡达成 COMPLETE。");
        var kind = node.Kind == WorkStageKind.Unknown ? L.Text("未识别") : StageNodeRecognizer.GetKindText(node.Kind, work.Track);
        var number = node.Number?.ToString() ?? "?";
        var state = L.Text(StageNodeRecognizer.GetStateText(node.State));
        return L.Format($"作品 {work.Work} 等待关卡推进超时，期望确认下一关、NEXT 或通关状态，最后观察到 {kind} {number}，状态 {state}，已停止出击。");
    }

    private async Task<AutoProgressResult> RunCoreAsync(IReadOnlyList<HardStageEntry> works,
        Action<string> report, RunProgress progress, CancellationToken ct)
    {
        foreach (var work in works)
        {
            var includeExpert = work.HasExpert && work.IncludeExpert;
            var total = WorkStageSequencePlanner.GetTotalCount(work.NormalStageLimit, work.SideStories, work.HardCount)
                + (includeExpert ? 1 : 0);
            if (work.NormalStageLimit < 1 || (work.HardCount < 0 || work.HardCount == 0 && work.InferFinalBoss) || work.SideStories < 0)
                return progress.Failed(L.Format($"作品 {work.Work} 的关卡数量无效。"));
            var creditedPositions = new HashSet<WorkStagePosition>();
            var retriedPositions = new HashSet<WorkStagePosition>();
            var finished = false;
            var needsWorkNavigation = true;
            var workBattles = 0;
            var recoveries = 0;
            WorkStagePosition? waitingAfter = null;
            bool waitingForSelection = false;
            long? progressDeadline = null;
            var lastObservation = StageNodeRecognition.Unidentified;
            // 只记录本作品最近一次成功结算的已知节点；未知编号或失败战斗不提供推进依据。
            WorkStagePosition? lastBattlePosition = null;
            WorkStagePosition? unconfirmedSortie = null;
            for (var visit = 0; visit <= total + 3;)
            {
                ct.ThrowIfCancellationRequested();
                // 历史作品恢复至总览时可直接用连续 100% 证据结束关卡部分，无须伪造最终 HARD 节点。
                // false 表示调用方已恢复节点页；主线未注入此适配，保持原来的重新导航行为。
                if (visit > 0 && needsWorkNavigation && _restoreWork is not null && await _restoreWork(work, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    if ((unconfirmedSortie ?? lastBattlePosition) is { } settled && creditedPositions.Add(settled)) progress.Credit();
                    progress.CompletedWorks++; finished = true;
                    report(L.Format($"作品 {work.Work} 恢复后已确认关卡攻略度 100%。"));
                    break;
                }
                if (progressDeadline is null)
                {
                    if (work.HardCount == 0) report(L.Format($"读取 {work.Work} 当前页签进度，目标第 {work.NormalCount} 关。"));
                    else if (includeExpert) report(L.Format($"读取作品 {work.Work} 的进度，目标 EXPERT 1…"));
                    else report(needsWorkNavigation ? L.Format($"进入作品 {work.Work}，目标 HARD {work.HardCount}…")
                        : L.Format($"在当前选关页读取作品 {work.Work} 的进度，目标 HARD {work.HardCount}…"));
                }
                // 战斗返回的页面证据决定是否重入；识别失败不能触发每关回主界面的隐式兜底。
                var readStarted = ActiveTickCount();
                ProgressTrace.Stage(unconfirmedSortie is null ? "selection" : "verify-sortie", work.Work);
                var readDeadline = progressDeadline ?? readStarted + ProgressTimeoutMs;
                var node = needsWorkNavigation ? await _openWork(work, ct) : await ReadUntilAsync(work, readDeadline, ct);
                ct.ThrowIfCancellationRequested();
                // 同步识别可能越过截止点才返回。迟到的画面仅供诊断，不能授权出击。
                if (node is null || !needsWorkNavigation && ActiveTickCount() > readDeadline)
                    return progress.Failed(unconfirmedSortie is not null ? UnconfirmedSortie : ProgressTimeout(work, node ?? lastObservation));
                if (work.Track == HistoryTrack.Normal && node.NextTrackUnlocked)
                {
                    // 解锁可以迟于战斗返回。只结算本轨道，整部作品仍需 ANOTHER 和总览复核。
                    if ((unconfirmedSortie ?? lastBattlePosition) is { } unlocked && creditedPositions.Add(unlocked)) progress.Credit();
                    progress.CompletedWorks++;
                    finished = true;
                    report(L.Format($"作品 {work.Work} 已确认 NORMAL 通关，继续 ANOTHER。"));
                    break;
                }
                if (node.Kind == WorkStageKind.Expert && !includeExpert)
                    return progress.Failed(L.Text("未确认当前主线关卡或最终 HARD 通关状态，已停止出击。"));
                if (node.State == WorkStageNodeState.Locked && node.Kind != WorkStageKind.Expert)
                    return progress.Failed(L.Text("当前关卡已确认锁定，已停止。"));
                var position = node.Position;
                var stageLabel = StageNodeRecognizer.ProgressLabel(node.Kind, work.Track);
                var known = node.State is WorkStageNodeState.Incomplete or WorkStageNodeState.Completed or WorkStageNodeState.Cleared &&
                    position is not null && node.Number is int value &&
                    WorkStageSequencePlanner.TryGetPosition(work, node.Kind, value, out var expected) && expected == position;
                // 未见结算就退回选关时，连 NEXT 也不能授权重试原关。只接纳本关已过或已选中相邻下一关。
                // 回到旧关、跳到末关或编号不清均保留原关，不能借重新导航绕过该保护。
                if (unconfirmedSortie is { } pending)
                {
                    var advanced = known && (position == pending && node.HasPassed ||
                        position!.OverallIndex == pending.OverallIndex + 1);
                    if (!advanced)
                    {
                        progressDeadline ??= (needsWorkNavigation ? ActiveTickCount() : readStarted) + ProgressTimeoutMs;
                        needsWorkNavigation = false;
                        lastObservation = node;
                        if (!await GameTiming.WaitForNextObservationAsync(progressDeadline.Value, 1000, ct, ActiveTickCount()))
                            return progress.Failed(UnconfirmedSortie);
                        continue;
                    }
                    lastBattlePosition = pending;
                    unconfirmedSortie = null;
                    progressDeadline = null;
                }
                // 返回选关页只结束本场流程。游戏已推进，或原节点已有通关标记，才核销上一关。
                if (lastBattlePosition is { } previous && known &&
                    (position!.OverallIndex > previous.OverallIndex || position == previous && node.HasPassed) &&
                    creditedPositions.Add(previous))
                    progress.Credit();
                if (includeExpert && (node.NextExpertLocked ||
                    node is { Kind: WorkStageKind.Expert, State: WorkStageNodeState.Locked }))
                    return progress.Failed(L.Text("EXPERT 1 已锁定，已停止出击。请先将全部 NORMAL 和 HARD 关卡达成 COMPLETE。"));
                // 同关只有明确的 NEXT 和未通过状态才允许再打一次。出击次数上限仍适用。
                bool retrySelected = known && position == lastBattlePosition &&
                    node.State == WorkStageNodeState.Incomplete && node.SelectedByNext && !waitingForSelection;
                bool stillAtSettledStage = lastBattlePosition is not null && !node.HasPassed &&
                    (!known || position == lastBattlePosition && !retrySelected);
                bool stillWaitingForNext = waitingForSelection && (!known && !node.HasPassed ||
                    waitingAfter is not null && known && position!.OverallIndex <= waitingAfter.OverallIndex);
                if (node.HasPassed && !stillWaitingForNext)
                {
                    // 只有已通关证据才触发历史总览完成复核；单纯缺号继续跟随游戏推进，绝不据此停止。
                    if (!known && _restoreWork is not null && await _restoreWork(work, ct))
                    {
                        ct.ThrowIfCancellationRequested();
                        progress.CompletedWorks++; finished = true;
                        report(L.Format($"作品 {work.Work} 已通过节点缺号，已用总览关卡攻略度 100% 确认完成。"));
                        break;
                    }
                    if (known && position!.OverallIndex == total)
                    {
                        progress.CompletedWorks++;
                        finished = true;
                        report(node.Kind == WorkStageKind.Hard ? L.Format($"作品 {work.Work} 已确认完成 HARD {node.Number}。")
                            : L.Format($"作品 {work.Work} 已确认完成 {stageLabel} {node.Number}。"));
                        break;
                    }
                    // 已确认推进到更靠后的通过节点时才换一段等待。缺号和状态抖动不能刷新时限。
                    if (known && waitingAfter is not null && position!.OverallIndex > waitingAfter.OverallIndex)
                        progressDeadline = null;
                    if (!waitingForSelection || progressDeadline is null)
                        report($"当前 {stageLabel} {node.Number} 已通过，正在等待 NEXT，可手动选择下一关或中止。");
                    waitingForSelection = true;
                    if (known) waitingAfter = position;
                }
                // 带 EXPERT 的主线在末尾重新从 1 编号，首次缺号也不能沿用游戏当前选择出击。
                bool unresolvedState = !known && (position is not null || progressDeadline is not null ||
                    work.Track != HistoryTrack.Default || work.HasExpert);
                if (stillAtSettledStage || stillWaitingForNext || node.HasPassed || unresolvedState)
                {
                    // 首次打开作品还包含从主页导航和加载的时间，给首次未知台座留出独立的复核窗口。
                    progressDeadline ??= (needsWorkNavigation && unresolvedState ? ActiveTickCount() : readStarted)
                        + ProgressTimeoutMs;
                    needsWorkNavigation = false;
                    lastObservation = node;
                    if (!await GameTiming.WaitForNextObservationAsync(progressDeadline.Value, 1000, ct, ActiveTickCount()))
                        return progress.Failed(ProgressTimeout(work, node));
                    continue;
                }
                progressDeadline = null;
                lastObservation = StageNodeRecognition.Unidentified;
                waitingForSelection = false;
                waitingAfter = null;
                if (retrySelected && !retriedPositions.Add(position!))
                    return progress.Failed(L.Format($"已重新出击，NEXT 仍指向未通关的 {stageLabel} {node.Number}，停止继续消耗 AP。"));
                // 编号可能持续未知，仍以作品关卡总数限制实际战斗次数，不能无限消耗 AP 或把次数当作通关证据。
                if (workBattles >= total)
                    return progress.Failed(L.Text("已达到当前作品的战斗次数上限，尚未确认作品完成，停止继续消耗 AP。"));

                // 必须先记录关卡再进入准备页；编制恢复过程中不改变当前战斗的归属。
                // 动态读取关数时，内部编号上限只约束战斗次数，不代表实际关卡总数。
                report(!known
                    ? L.Format($"{work.Work} 当前编号未识别，跟随游戏当前选择检查出击入口（不推算关卡编号）。")
                    : work.ReadNormalFromTrack
                        ? L.Format($"记录本轮：{work.Work} / {stageLabel} {node.Number}，准备出击。")
                        : L.Format($"记录本轮：{work.Work} / {stageLabel} {node.Number}（{position!.OverallIndex}/{total}），准备出击。"));
                visit++;
                ProgressTrace.Stage("stage-selected", $"{work.Work} / {stageLabel} {node.Number}");
                var battle = await _runStage(known ? node : StageNodeRecognition.Unidentified, ct);
                ct.ThrowIfCancellationRequested();
                // 恢复返回导航页并不能证明上一场通关。保留队列、去重集合及计数，只重新观察当前作品。
                // 恢复次数单独有界，不能借重建单关流程获得无限次重新出击机会。
                if (!battle.Completed && (battle.ResumeRequested || battle.VerifyAfterSortie))
                {
                    // 常规结算直接回选关也使用原关复核。只有卡顿等异常接续才占恢复预算。
                    if (battle.ResumeRequested && ++recoveries > 3)
                        return progress.Failed(L.Text("当前作品连续恢复仍无法确认推进，已停止重复尝试。"));
                    if (battle.VerifyAfterSortie)
                    {
                        if (!known) return progress.Failed(UnconfirmedSortie);
                        unconfirmedSortie = position;
                        workBattles++;
                    }
                    needsWorkNavigation = battle.NeedsWorkNavigation;
                    report(battle.ResumeRequested
                        ? L.Format($"恢复当前作品 {work.Work}（{recoveries}/3），保留本次已完成 {progress.CompletedStages} 场记录，重新读取实际进度…")
                        : battle.Message);
                    continue;
                }
                if (!battle.Completed) return progress.Failed(battle.Message) with { KeepScreen = battle.KeepScreen };
                needsWorkNavigation = battle.NeedsWorkNavigation;
                lastBattlePosition = known ? position : null;
                workBattles++;
            }
            if (!finished) return progress.Failed(L.Text("作品推进次数超过关卡总数，已停止。"));
        }
        return new(true, progress.CompletedWorks, progress.CompletedStages,
            L.Format($"自动推图完成：{progress.CompletedWorks} 个作品，本次完成 {progress.CompletedStages} 场战斗。"));
    }
}
