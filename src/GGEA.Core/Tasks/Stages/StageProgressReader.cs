using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Logging;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>主线、挑战与历史共用的原页节点推进；页面几何及身份校验由注入的识别器负责，不重新导航作品。</summary>
public sealed class StageProgressReader(AutomationService automation, IStageNodeRecognizer nodes,
    IGgeaLog log, StageNavigationOptions options, Func<string, CancellationToken, Task> clearContinuations)
{
    internal bool Challenge { get; init; } = nodes is StageNodeRecognizer { IsChallenge: true };

    private static bool IsFinalNode(StageNodeRecognition node, HardStageEntry work) =>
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
        var node = await ReadSelectedNodeAsync(serial, work, ct);
        if (afterBattle && node?.State == WorkStageNodeState.Locked)
        {
            log.Info($"关卡战后首次读到 {node.Kind} {node.Number} 锁定，在当前选关页等待解锁动画并复核。");
            var until = Environment.TickCount64 + GameTiming.ShortRecognitionTimeoutMs;
            do
            {
                await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
                // 只读取新帧。复用选中节点的多帧确认，不点击 NEXT 或重新进入作品。
                node = await nodes.RecognizeSelectedAsync(serial, work, ct);
                if (node?.Position is not null && node.State is WorkStageNodeState.Incomplete
                    or WorkStageNodeState.Cleared or WorkStageNodeState.Completed) break;
            } while (Environment.TickCount64 < until);
            log.Info($"关卡战后复核：{node?.Kind} {node?.Number}，状态 {node?.State ?? WorkStageNodeState.Unknown}。");
        }
        // 挑战模式与普通主线共用出击按钮。未读到关卡或状态时，不能沿用普通主线的入口回退。
        if (Challenge && (node?.Position is null || node.State == WorkStageNodeState.Unknown))
        {
            if (nodes is StageNodeRecognizer failed) await failed.SaveLastFailureAsync(serial);
            throw new InvalidOperationException("未确认挑战关卡编号或选中状态，已停止出击。");
        }
        if (node is not null && (node.Position is not null || node.HasPassed || node.State == WorkStageNodeState.Locked))
        {
            // 结算后仍在原关可能是过渡帧，也可能游戏明确要求重打。只接受本轮的 NEXT 证据。
            var sameUncleared = node.State == WorkStageNodeState.Incomplete &&
                settled?.Position is not null && settled.Position == node.Position;
            if (sameUncleared || node.HasPassed && !IsFinalNode(node, work))
                return await SelectNextForProgressAsync(serial, work, node, ct,
                    requireConfirmation: sameUncleared || node.Position is null);
            return node;
        }
        // 游戏负责自动选中下一关。观察失败不能触发 NEXT 重选，更不能阻止后续识别实际出击按钮。
        if (nodes is StageNodeRecognizer failedRecognizer)
            await failedRecognizer.SaveLastFailureAsync(serial);
        log.Info("当前关卡编号未识别，沿用游戏当前选择，继续检查出击入口。");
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
            var observed = await ReadSelectedNodeAsync(serial, work, ct);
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
        var until = automation.ActiveTickCount + (Challenge ? options.TitleWaitTimeoutMs : 0);
        for (var attempt = 0; attempt < 10 || Challenge && automation.ActiveTickCount < until; attempt++)
        {
            var next = await PageObservation.ReadAsync(async () =>
            {
                var screen = await automation.CaptureScreenAsync(serial, ct);
                return await Task.Run(() => nextRecognizer.RecognizeNext(screen, work, ct), ct);
            }, ct);
            if (next is not null)
            {
                var first = previous;
                previous = next;
                // 挑战模式的 NEXT 会闪烁，当前帧已有完整编号、类型及未通关台座即可选关。
                // 选中后的编号独立核对，原主线与历史轨道保留已有的移动检查。
                if ((Challenge || first is not null && first.Position == next.Position &&
                    Math.Abs(first.NumberRegion.CenterX - next.NumberRegion.CenterX) <= 8 &&
                    Math.Abs(first.NumberRegion.CenterY - next.NumberRegion.CenterY) <= 12) &&
                    WorkStageSequencePlanner.TryGetPosition(work.NormalCount, work.SideStories, work.HardCount,
                        next.Position.Kind, next.Position.Number, out var expected, work.InferFinalBoss) && expected == next.Position)
                {
                    ct.ThrowIfCancellationRequested();
                    if (next.Position == current.Position)
                    {
                        if (current.State != WorkStageNodeState.Incomplete)
                        {
                            if (Challenge) break;
                            return current;
                        }
                        // NEXT 自带未通关台座证据。再读取当前选择，避免解锁动画期间游戏已经自动切关。
                        var fresh = await ReadSelectedNodeAsync(serial, work, ct);
                        if (fresh?.Position == current.Position && fresh.State == WorkStageNodeState.Incomplete)
                            return fresh with { SelectedByNext = true };
                        if (Challenge && fresh?.Position is null)
                            throw new InvalidOperationException("战后无法确认挑战关卡编号，停止重复出击。");
                        return fresh ?? StageNodeRecognition.Unidentified;
                    }
                    var reason = requireConfirmation ? $"结算后仍选中 {current.Kind} {current.Number}" : $"当前 {current.Kind} {current.Number} 已通过";
                    log.Info($"{reason}，识别到 NEXT {next.Position.Kind} {next.Position.Number}，原页点击编号 ({next.CenterX},{next.CenterY})。");
                    await automation.TapAsync(serial, next.CenterX, next.CenterY, ct);
                    await GameTiming.DelayIfPositiveAsync(options.PageSettleMs, ct);
                    // 点击只发送一次。持续观察过渡帧，直到目标被选中，或明确留在旧关后重新定位 NEXT。
                    var started = automation.ActiveTickCount;
                    for (var confirmation = 0; ; confirmation++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var selected = await ReadSelectedNodeAsync(serial, work, ct);
                        if (selected?.Position == next.Position && (selected.State == WorkStageNodeState.Incomplete || selected.HasPassed))
                            return selected;
                        if (!Challenge && confirmation >= 4 && current.Position is not null && selected?.Position == current.Position)
                            return current;
                        if (selected?.Position is { } moved && current.Position is { } old &&
                            moved.OverallIndex > old.OverallIndex && selected.State == WorkStageNodeState.Incomplete)
                            return selected;
                        if (Challenge && automation.ActiveTickCount - started >= options.TitleWaitTimeoutMs)
                            throw new TimeoutException($"挑战模式已点击 NEXT，等待 {next.Position.Kind} {next.Position.Number} 选中超时，最后观察到 {selected?.Message ?? "无选中节点"}。");
                        if (confirmation == 4) log.Info("已点击 NEXT，等待新帧确认下一关。");
                        await Task.Delay(Math.Max(GameTiming.ConfirmationIntervalMs, options.TitlePollIntervalMs), ct);
                    }
                }
                if (first is not null) log.Info("NEXT 目标或编号位置已变化，重新核对当前目标。");
            }
            // 标记闪烁时保留最近一次可信目标；只有新帧独立命中同一编号和落点才点击。
            await GameTiming.DelayIfPositiveAsync(previous is null ? options.TitlePollIntervalMs : GameTiming.ConfirmationIntervalMs, ct);
        }
        if (Challenge)
        {
            // 动画期间游戏可能已经自动切到下一关。没有新的已选关卡证据时不能无限等待或重打旧关。
            var fresh = await ReadSelectedNodeAsync(serial, work, ct);
            if (fresh?.Position is { } moved && current.Position is { } old && moved.OverallIndex > old.OverallIndex)
                return fresh;
            throw new TimeoutException($"挑战模式等待 NEXT 超时，最后观察到 {fresh?.Message ?? "无选中节点"}，停止出击。");
        }
        log.Info("当前页未找到可确认的 NEXT 目标，不执行恢复点击。");
        return current;
    }

    /// <summary>共享继续遮罩处理后读取节点，避免动画或奖励遮挡授权选关。</summary>
    internal async Task<StageNodeRecognition?> ReadSelectedNodeAsync(string serial, HardStageEntry work, CancellationToken ct)
    {
        await clearContinuations(serial, ct);
        return await nodes.RecognizeSelectedAsync(serial, work, ct);
    }
}
