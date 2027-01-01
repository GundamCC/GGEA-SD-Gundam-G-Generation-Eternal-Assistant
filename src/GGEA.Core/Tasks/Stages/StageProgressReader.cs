using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.Logging;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>主线、挑战与历史共用的原页节点推进；页面几何及身份校验由注入的识别器负责，不重新导航作品。</summary>
public sealed class StageProgressReader(AutomationService automation, IStageNodeRecognizer nodes,
    IGgeaLog log, StageNavigationOptions options, Func<string, CancellationToken, Task> clearContinuations)
{
    internal bool Challenge { get; init; } = nodes is StageNodeRecognizer { IsChallenge: true };
    internal bool History { get; init; } = nodes is HistoryStageNodeRecognizer;
    internal long ActiveTickCount => automation.ActiveTickCount;
    internal int ProgressTimeoutMs => options.TitleWaitTimeoutMs;

    private static bool IsFinalNode(StageNodeRecognition node, HardStageEntry work) =>
        work.HasExpert && work.IncludeExpert ? node.Kind == WorkStageKind.Expert && node.Number == 1 :
        work.HardCount > 0 ? node.Kind == WorkStageKind.Hard && node.Number == work.HardCount :
        node.Position?.OverallIndex == work.NormalCount && node.Number == work.NormalCount;

    /// <summary>原页读取进度；保留旧已通关选中节点时通过 NEXT 选关，再复核实际选中结果。</summary>
    public Task<StageNodeRecognition> ReadCurrentWorkForProgressAsync(string serial, HardStageEntry work, CancellationToken ct)
        => ReadProgressAsync(serial, work, ct, afterBattle: false);

    internal Task<StageNodeRecognition> ReadAfterBattleAsync(string serial, HardStageEntry work, CancellationToken ct, StageNodeRecognition? settled = null)
        => ReadProgressAsync(serial, work, ct, afterBattle: true, settled);

    private async Task<StageNodeRecognition> ReadProgressAsync(string serial,
        HardStageEntry work, CancellationToken ct, bool afterBattle, StageNodeRecognition? settled = null)
    {
        // 本读取器不保存 AP 导航上下文；历史适配器在每张节点截图上额外复核作品身份。
        if (nodes is null) throw new InvalidOperationException("推图节点识别未配置。");
        if (nodes is StageNodeRecognizer recognizer) recognizer.ValidateForProgress();
        // 观察窗口内仍无法确认编号时，交由真实出击入口判断，不能猜测关卡。
        var node = await ReadProgressNodeAsync(serial, work, ct);
        if (afterBattle && node is { State: WorkStageNodeState.Locked } or { NextExpertLocked: true })
        {
            log.Info($"关卡战后首次读到 {StageNodeRecognizer.ProgressLabel(node.Kind, work.Track)} {node.Number} 锁定，在当前选关页等待解锁动画并复核。");
            var until = Environment.TickCount64 + GameTiming.ShortRecognitionTimeoutMs;
            do
            {
                await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
                // 只读取新帧。复用选中节点的多帧确认，不点击 NEXT 或重新进入作品。
                node = await ObserveProgressAsync(serial, work, ct);
                if (node is { NextTrackUnlocked: true }) return node;
                if (node?.Position is not null && !node.NextExpertLocked && node.State is WorkStageNodeState.Incomplete
                    or WorkStageNodeState.Cleared or WorkStageNodeState.Completed) break;
            } while (Environment.TickCount64 < until);
            var label = node is null ? null : StageNodeRecognizer.ProgressLabel(node.Kind, work.Track);
            log.Info($"关卡战后复核：{label} {node?.Number}，状态 {node?.State ?? WorkStageNodeState.Unknown}。");
        }
        if (node is { NextTrackUnlocked: true }) return node;
        if (node is { NextExpertLocked: true }) return node;
        if (work.HasExpert && node?.Position is null)
        {
            if (nodes is StageNodeRecognizer failed) await failed.SaveLastFailureAsync(serial);
            throw new InvalidOperationException(work.IncludeExpert
                ? L.Text("未确认当前主线关卡或 EXPERT 1 状态，已停止出击。")
                : L.Text("未确认当前主线关卡或最终 HARD 通关状态，已停止出击。"));
        }
        // 挑战模式与普通主线共用出击按钮。未读到关卡或状态时，不能沿用普通主线的入口回退。
        if (Challenge && (node?.Position is null || node.State == WorkStageNodeState.Unknown))
        {
            if (nodes is StageNodeRecognizer failed) await failed.SaveLastFailureAsync(serial);
            throw new InvalidOperationException(L.Format($"主线挑战选关超时，{ChallengeIssue(serial, node)}，已停止出击。"));
        }
        if (node is not null && (node.Position is not null || node.HasPassed || node.State == WorkStageNodeState.Locked))
        {
            // 结算后仍在原关可能是过渡帧，也可能游戏明确要求重打。只接受本轮的 NEXT 证据。
            var sameUncleared = node.State == WorkStageNodeState.Incomplete &&
                settled?.Position is not null && settled.Position == node.Position;
            // 历史轨道的 NEW 可能被过场光效遮挡。只借本轮 NEXT 复核实际选择，不靠未知状态选别的关卡。
            var verifyHistory = History && node.State == WorkStageNodeState.Unknown;
            if (verifyHistory || sameUncleared || node.HasPassed && !IsFinalNode(node, work))
                return await SelectNextForProgressAsync(serial, work, node, ct,
                    requireConfirmation: sameUncleared || node.Position is null);
            return node;
        }
        // 游戏负责自动选中下一关。观察失败不能触发 NEXT 重选，更不能阻止后续识别实际出击按钮。
        if (nodes is StageNodeRecognizer failedRecognizer)
            await failedRecognizer.SaveLastFailureAsync(serial);
        log.Info(work.Track == HistoryTrack.Default ? "当前关卡编号未识别，沿用游戏当前选择，继续检查出击入口。"
            : $"尚未确认 {work.Track} 页签内的关卡编号，等待选中状态。");
        return StageNodeRecognition.Unidentified;
    }

    /// <summary>队列已确认本关结算后仍选着同一关时，重新确认当前编号，再以真实 NEXT 推进；不靠 CLEAR 字样触发。</summary>
    public async Task<StageNodeRecognition> AdvanceAfterBattleAsync(string serial, HardStageEntry work,
        StageNodeRecognition completed, CancellationToken ct)
    {

        ct.ThrowIfCancellationRequested();
        // 给结算转场留出一次重绘机会，再判断旧节点是否确实滞留。
        await GameTiming.DelayIfPositiveAsync(GameTiming.ConfirmationIntervalMs, ct);
        var current = await StableObservation.FirstAsync(async () =>
        {
            var observed = await ReadProgressNodeAsync(serial, work, ct);
            return observed?.Position is not null || observed?.HasPassed == true || observed?.State == WorkStageNodeState.Locked ? observed : null;
        }, GameTiming.MinimumRecognitionWindowMs, ct);
        if (current is null) return StageNodeRecognition.Unidentified;
        if (completed.Position is null) return current;
        // 游戏可能在读取间隙完成自动选关；此时保留其真实选择，不能额外跳过一关。
        if (current.Position != completed.Position || current.State == WorkStageNodeState.Locked ||
            (IsFinalNode(current, work))) return current;
        return await SelectNextForProgressAsync(serial, work, current, ct, requireConfirmation: true);
    }

    /// <summary>已通关状态或本轮结算证据触发 NEXT 选关；同关恢复必须复核新编号，避免识别缺失引起重复出击。</summary>
    private async Task<StageNodeRecognition> SelectNextForProgressAsync(string serial, HardStageEntry work,
        StageNodeRecognition current, CancellationToken ct, bool requireConfirmation = false)
    {
        if (nodes is not IStageNextNodeRecognizer nextRecognizer) return current;
        StageNextNodeRecognition? previous = null;
        var verifyOnly = current.State == WorkStageNodeState.Unknown;
        var until = ActiveTickCount + ProgressTimeoutMs;
        var handleReward = CreateRewardHandler(serial, ct);
        var allowanceUsed = false;
        var attempts = 0;
        while (true)
        {
            StageNextNodeRecognition? next;
            if (handleReward is not null && nodes is StageNodeRecognizer recognizer)
            {
                var (png, screen) = await automation.CaptureValidatedAsync(serial, ct);
                if (await handleReward(screen))
                {
                    // 遮挡帧不计入 NEXT 搜索次数。末帧才出现奖励时，也只补一次转场时间。
                    previous = null;
                    if (!allowanceUsed)
                    {
                        allowanceUsed = true;
                        until = Math.Max(until, ActiveTickCount + GameTiming.MinimumRecognitionWindowMs);
                    }
                    if (!await GameTiming.WaitForNextObservationAsync(until, GameTiming.ConfirmationIntervalMs, ct, ActiveTickCount))
                        throw await recognizer.RewardTimeoutAsync(serial, png, screen);
                    continue;
                }
                next = await Task.Run(() => nextRecognizer.RecognizeNext(screen, work, ct), ct);
            }
            else
            {
                bool unlocked;
                (next, unlocked) = await PageObservation.ReadAsync(async () =>
                {
                    var screen = await automation.CaptureScreenAsync(serial, ct);
                    return await Task.Run(() => nextRecognizer is HistoryStageNodeRecognizer history
                        ? history.ObserveNext(screen, work, ct)
                        : (nextRecognizer.RecognizeNext(screen, work, ct), false), ct);
                }, ct);
                if (unlocked) return StageNodeRecognition.AnotherUnlocked;
            }
            if (next is not null)
            {
                var first = previous;
                previous = next;
                // 历史与挑战的 NEXT 会闪烁。历史适配器在同帧核对作品、唯一 NEXT 和当前选中项。
                // 主线滚动时编号仍可能移动，沿用原有的落点位移检查。
                // EXPERT 自带本帧字形、真实编号和相邻末关的证据。仅在明确启用时使用当前帧落点。
                var expert = next.Position.Kind == WorkStageKind.Expert;
                if (expert && (!work.IncludeExpert || !work.HasExpert)) return current;
                if ((expert || Challenge || History || first is not null && first.Position == next.Position &&
                    Math.Abs(first.NumberRegion.CenterX - next.NumberRegion.CenterX) <= 8 &&
                    Math.Abs(first.NumberRegion.CenterY - next.NumberRegion.CenterY) <= 12) &&
                    WorkStageSequencePlanner.TryGetPosition(work, next.Position.Kind, next.Position.Number,
                        out var expected) && expected == next.Position)
                {
                    ct.ThrowIfCancellationRequested();
                    if ((History || work.HasExpert) && current.Position is { } observed && next.Position.OverallIndex < observed.OverallIndex)
                        return current;
                    if (verifyOnly || next.AlreadySelected && next.Position != current.Position)
                    {
                        if (!next.AlreadySelected && next.Position != current.Position) return current;
                        // 不用旧帧或 NEXT 单独授权出击。同关重打仍须由下轮明确的未通过状态触发。
                        var actual = await ReadProgressNodeAsync(serial, work, ct);
                        if (actual is { NextTrackUnlocked: true }) return actual;
                        return actual?.Position == next.Position && actual.State != WorkStageNodeState.Unknown
                            ? actual : current;
                    }
                    if (next.Position == current.Position)
                    {
                        if (current.State != WorkStageNodeState.Incomplete)
                        {
                            if (Challenge) break;
                            return current;
                        }
                        // NEXT 自带未通关台座证据。再读取当前选择，避免解锁动画期间游戏已经自动切关。
                        var fresh = await ReadProgressNodeAsync(serial, work, ct);
                        if (fresh?.Position == current.Position && fresh.State == WorkStageNodeState.Incomplete)
                            return fresh with { SelectedByNext = true };
                        if (Challenge && fresh?.Position is null)
                            throw new InvalidOperationException(L.Format($"主线挑战选关超时，{ChallengeIssue(serial, fresh)}，已停止出击。"));
                        return fresh ?? StageNodeRecognition.Unidentified;
                    }
                    var fromLabel = StageNodeRecognizer.ProgressLabel(current.Kind, work.Track);
                    var nextLabel = StageNodeRecognizer.ProgressLabel(next.Position.Kind, work.Track);
                    var reason = requireConfirmation ? $"结算后仍选中 {fromLabel} {current.Number}" : $"当前 {fromLabel} {current.Number} 已通过";
                    log.Info($"{reason}，识别到 NEXT {nextLabel} {next.Position.Number}，原页点击编号 ({next.CenterX},{next.CenterY})。");
                    await automation.TapAsync(serial, next.CenterX, next.CenterY, ct);
                    await GameTiming.DelayIfPositiveAsync(options.PageSettleMs, ct);
                    // 点击只发送一次。持续观察过渡帧，直到目标被选中，或明确留在旧关后重新定位 NEXT。
                    var confirmUntil = ActiveTickCount + ProgressTimeoutMs;
                    for (var confirmation = 0; ; confirmation++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var selected = await ReadProgressNodeAsync(serial, work, ct);
                        if (selected is { NextTrackUnlocked: true }) return selected;
                        if (expert && selected is { Kind: WorkStageKind.Expert, State: WorkStageNodeState.Locked }) return selected;
                        if (work.HasExpert && selected?.HasPassed == true && IsFinalNode(selected, work)) return selected;
                        if (selected?.Position == next.Position && (selected.State == WorkStageNodeState.Incomplete || selected.HasPassed))
                            return selected;
                        if (!Challenge && confirmation >= 4 && current.Position is not null && selected?.Position == current.Position)
                            return current;
                        if (selected?.Position is { } moved && current.Position is { } old &&
                            moved.OverallIndex > old.OverallIndex && selected.State == WorkStageNodeState.Incomplete)
                            return selected;
                        if (confirmation == 4) log.Info("已点击 NEXT，等待新帧确认下一关。");
                        if (!await GameTiming.WaitForNextObservationAsync(confirmUntil,
                            Math.Max(GameTiming.ConfirmationIntervalMs, options.TitlePollIntervalMs), ct, ActiveTickCount))
                        {
                            var last = selected?.Message ?? (Challenge ? ChallengeIssue(serial, selected) : L.Text("无选中节点"));
                            throw new TimeoutException(L.Format($"已点击 NEXT，等待 {nextLabel} {next.Position.Number} 选中超时，最后观察到 {last}，已停止出击。"));
                        }
                    }
                }
                if (first is not null) log.Info("NEXT 目标或编号位置已变化，重新核对当前目标。");
            }
            // 已有编号时将未知状态交回外层统一计时，不能每轮再等待一个完整的 NEXT 窗口。
            if (verifyOnly) return current;
            if (!Challenge && ++attempts >= 10 || !await GameTiming.WaitForNextObservationAsync(until,
                previous is null ? options.TitlePollIntervalMs : GameTiming.ConfirmationIntervalMs, ct, ActiveTickCount)) break;
        }
        // NEXT 消失可能是游戏已自动切关。用最后一帧的实际选择收尾，不把进入等待前的旧关当成超时现场。
        var final = await ReadProgressNodeAsync(serial, work, ct);
        if (final is { NextTrackUnlocked: true }) return final;
        if (final?.Position is { } movedTo && current.Position is { } from && movedTo.OverallIndex > from.OverallIndex &&
            (!Challenge || final.State == WorkStageNodeState.Incomplete || final.HasPassed))
            return final;
        if (Challenge) throw new TimeoutException(L.Format($"挑战模式等待 NEXT 超时，最后观察到 {final?.Message ?? ChallengeIssue(serial, final)}，停止出击。"));
        log.Info("当前页未找到可确认的 NEXT 目标，不执行恢复点击。");
        return current;
    }

    private string ChallengeIssue(string serial, StageNodeRecognition? node) =>
        (nodes as StageNodeRecognizer)?.LastFailureReason(serial) ?? StageNodeRecognizer.DescribeChallengeIssue(node);

    // 奖励可能晚于轨道出现。仅系列通关奖励允许有限补点，初始部队等其他提示仍只点一次。
    private Func<ScreenImage, Task<bool>>? CreateRewardHandler(string serial, CancellationToken ct)
    {
        if (nodes is not StageNodeRecognizer { IsMainTrack: true }) return null;
        var sent = false;
        var clear = new SeriesClearReward();
        var offer = new SeriesCompleteOffer();
        return async screen =>
        {
            // 结算交回选关后仍可能补弹限时奖励包，不能隔着弹窗拼接前后两帧的关卡证据。
            if (await offer.HandleAsync(serial, screen, automation, ct)) return true;
            var reward = await clear.HandleAsync(serial, screen, automation.GlobalScreens, ct);
            if (reward != GlobalScreenResult.None)
            {
                // 只出现标题或设备仍在冷却时没有发送输入，保留下一帧首次点击的机会。
                sent |= reward == GlobalScreenResult.ActionSent;
                return true;
            }
            var prompt = await Task.Run(() => automation.TapToNext.RecognizeFullText(screen, ct), ct);
            if (prompt is null)
            {
                sent = false;
                return false;
            }
            if (!sent)
                sent = await automation.GlobalScreens.SendTapToNextAsync(serial, prompt, ct) == GlobalScreenResult.ActionSent;
            return true;
        };
    }

    // 终点证据可结束推图，但不能冒充 AP 略过所需的实际选中项。
    private Task<StageNodeRecognition?> ObserveProgressAsync(string serial, HardStageEntry work, CancellationToken ct) =>
        nodes is StageNodeRecognizer recognizer
            ? recognizer.ReadNodeAsync(serial, work, ct, forProgress: work.HasExpert, handleReward: CreateRewardHandler(serial, ct))
            : nodes.RecognizeSelectedAsync(serial, work, ct);

    private async Task<StageNodeRecognition?> ReadProgressNodeAsync(string serial, HardStageEntry work, CancellationToken ct)
    {
        await clearContinuations(serial, ct);
        return await ObserveProgressAsync(serial, work, ct);
    }

    /// <summary>共享继续遮罩处理后读取节点，避免动画或奖励遮挡授权选关。</summary>
    internal async Task<StageNodeRecognition?> ReadSelectedNodeAsync(string serial, HardStageEntry work, CancellationToken ct)
    {
        await clearContinuations(serial, ct);
        return await nodes.RecognizeSelectedAsync(serial, work, ct);
    }
}
