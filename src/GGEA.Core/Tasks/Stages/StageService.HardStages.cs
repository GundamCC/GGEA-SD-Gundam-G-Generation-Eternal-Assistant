using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed partial class StageService
{
    internal readonly record struct HardStageObservation(bool Success, int? HardIndex, string Message, StageNodeRecognition? Node = null);

    /// <summary>
    /// 进入作品关卡页后优先识别当前 HARD STAGE 标题，含 EXPERT 的主线按轨道光圈确认。
    /// 首次进入可能停在 HARD 1，也可能选中末关；标题只代表当前选择。
    /// 标题未命中时改为具体关卡识别并向调用方报告，不再擅自返回或点击其他节点。
    /// </summary>
    internal async Task<HardStageObservation> ReadCurrentHardStageAsync(
        string serial,
        UiLayout stageLayout,
        HardStageEntry work,
        CancellationToken ct,
        int? expectedHardIndex = null)
    {
        var trackReader = work.HasExpert ? _nodeRecognizer as IHardStageTrackReader : null;
        if (work.HasExpert && trackReader is null)
            return new(false, null, L.Format($"无法确定 {work.Work} 当前 HARD 关卡"));
        if (trackReader is null) await ClearStageContinuationsAsync(serial, ct);
        if (_titleRecognizer is null && trackReader is null)
        {
            return new(true, null, "未启用标题识别");
        }

        var title = stageLayout.Require("stageTitle", "关卡布局缺少 stageTitle 锚点");
        // 作品详情页已经由“选择”按钮确认；标题连续未命中时不必等待完整 15 秒，
        // 及时切换到用户校准过的左侧关卡轨道识别流程。
        var titleWaitMs = _nodeRecognizer is null || trackReader is not null
            ? _options.TitleWaitTimeoutMs
            : Math.Min(_options.TitleWaitTimeoutMs, _options.TitleNodeFallbackWaitMs);
        var deadline = Environment.TickCount64 + Math.Max(0, titleWaitMs);
        StageTitleMatch? match = null;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var png = await ClearStageContinuationsAsync(serial, ct);
            if (trackReader is not null)
            {
                // 进场可能停在 EXPERT，看到真实 HARD 编号即可交给选关。结算后只能确认原目标。
                var selected = await ReadMainHardTrackAsync(serial, ImageCodec.DecodePng(png), title.Roi, work,
                    expectedHardIndex ?? work.HardCount, trackReader, ct);
                if (expectedHardIndex.HasValue ? selected.Matches : !selected.Conflict && selected.Track.First.HasValue)
                    return new(true, selected.Current, selected.Describe());
            }
            else
            {
                match = await _titleRecognizer!.RecognizeAsync(serial, title.Roi, ct: ct);
                if (match is not null) break;
            }

            await Task.Delay(Math.Max(0, _options.TitlePollIntervalMs), ct);
        }

        if (trackReader is not null && expectedHardIndex is int expected)
            return new(false, null, L.Format($"无法确认 {HardStageEntry.StageLabel(expected)} 已通关，已停止选关。"));

        if (match is not null && match.HardIndex is >= 1 && match.HardIndex <= work.HardCount)
        {
            return new(true, match.HardIndex, $"识别到 HARD STAGE {match.HardIndex}");
        }

        if (_progressReader is not null)
        {
            var node = await _progressReader.ReadSelectedNodeAsync(serial, work, ct);
            if (node is
                {
                    Kind: WorkStageKind.Hard,
                    Number: int hardIndex,
                    Position: not null,
                    // 只有已通过 HARD 才可能进入略过流程；未通过节点即使标签误识别也必须停止，
                    // 防止把普通关卡当成 HARD 后继续消耗 AP。
                    State: WorkStageNodeState.Completed or WorkStageNodeState.Cleared,
                } && hardIndex is >= 1 and <= 5 && hardIndex <= work.HardCount)
            {
                _log.Info($"标题识别失败，已由左侧关卡轨道确认 HARD {hardIndex}: {node.Message}");
                return new(true, hardIndex, $"左侧关卡轨道识别确认 HARD {hardIndex}", node);
            }

            Context.Invalidate();
            return node is null
                ? new(false, null, "未识别到 HARD STAGE 标题，且无法确认当前具体关卡；已停止自动操作")
                : new(false, null, $"未识别到 HARD STAGE 标题；{node.Message}。已停止自动操作，请确认通关进度", node);
        }

        if (match is null)
        {
            return new(false, null, "未识别到 HARD STAGE 标题，无法确认当前具体关卡");
        }

        return new(false, null, $"识别到无效 HARD STAGE {match.HardIndex}，作品仅配置 HARD 1~{work.HardCount}");
    }

    /// <summary>关卡识别授权关闭完整底部继续文字；复用会话冷却和安全规则，未知帧、略过按钮均不点击。</summary>
    private async Task<byte[]> ClearStageContinuationsAsync(string serial, CancellationToken ct, bool mainProgress = false)
    {
        // 入场时已出现的通关奖励与节点读取期间迟到的奖励使用同样的补点上限。
        var clear = mainProgress ? new SeriesClearReward() : null;
        var window = Math.Max(0, _options.TitleWaitTimeoutMs);
        var deadline = Environment.TickCount64 + window;
        var firstActionSent = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (png, screen) = await _automation.CaptureValidatedAsync(serial, ct);
            var result = clear is null ? GlobalScreenResult.None :
                await clear.HandleAsync(serial, screen, _automation.GlobalScreens, ct);
            var seriesClear = result != GlobalScreenResult.None;
            if (!seriesClear)
                result = await _automation.GlobalScreens.HandleContinuationAsync(serial, png, ct,
                    waitingMessage: "确认当前作品关卡", allowSkip: false);
            if (result == GlobalScreenResult.None) return png;
            // 连续奖励共用设备冷却。首击后再计一次观察时限，避免首帧识别耗时挤掉第二次点击机会。
            // 后续点击或冷却阻塞都不能续期，以免卡住的遮罩无限延长等待。
            if (!firstActionSent && result == GlobalScreenResult.ActionSent)
            {
                firstActionSent = true;
                deadline = Environment.TickCount64 + window;
            }
            // 动作发送或冷却阻塞都不能交给节点识别器；必须用新截图确认遮罩已经消失。
            if (Environment.TickCount64 >= deadline)
            {
                var (fresh, observed) = await _automation.CaptureValidatedAsync(serial, ct);
                if (!(seriesClear && await Task.Run(() => SeriesClearReward.HasTitle(observed, _automation.GlobalScreens.TextOcr, ct), ct)) &&
                    !await _automation.GlobalScreens.IsTapToNextVisibleAsync(fresh, ct)) return fresh;
                Context.Invalidate();
                throw new InvalidOperationException("关卡继续遮罩未在限定时间内关闭，停止当前关卡导航；请检查游戏画面。");
            }
            var poll = seriesClear ? GameTiming.ConfirmationIntervalMs : _options.TitlePollIntervalMs;
            await GameTiming.DelayIfPositiveAsync(Math.Max(1, poll), ct);
        }
    }

    /// <summary>
    /// 主要关卡已选中目标时只核对实际编号，切关时按视口定位并复核点击结果。
    /// 活动轨道停靠末端只决定槽位映射，不能据此认定已选中末关。
    /// </summary>
    public async Task<StageNavigationResult> SelectHardStageAsync(
        string serial,
        UiLayout stageLayout,
        IReadOnlyList<HardStageEntry> works,
        int workId,
        int targetHardIndex,
        CancellationToken ct = default)
    {
        var work = works.FirstOrDefault(item => item.Id == workId);
        if (work is null)
        {
            return StageNavigationResult.Fail(
                StageNavigationFailure.WorkNotConfigured,
                $"作品未配置: id={workId}");
        }

        // 主线只有一个 HARD 时也要检查是否已通关，不能凭入场编号授权略过。
        if (!_endAligned && _nodeRecognizer is IHardStageTrackReader track)
            return await SelectOnHardTrackAsync(serial, stageLayout, work, targetHardIndex, track, ct);

        // 末端含 EXPERT 时，旧槽位公式会将整排 HARD 坐标向右错移。
        if (work.HasExpert)
            return StageNavigationResult.Fail(StageNavigationFailure.InvalidContext,
                L.Format($"无法确定 {work.Work} 当前 HARD 关卡"));

        // 兼容无法使用五槽位映射的旧单关入口。
        if (work.HardCount == 1)
        {
            if (targetHardIndex != 1)
            {
                return StageNavigationResult.Fail(
                    StageNavigationFailure.InvalidContext,
                    "作品仅一个 HARD 关卡，目标无效");
            }

            await ClearStageContinuationsAsync(serial, ct);
            if (Context.CurrentHardIndex is not int singleHardIndex)
            {
                var singleTitle = await ReadCurrentHardStageAsync(serial, stageLayout, work, ct);
                if (!singleTitle.Success || singleTitle.HardIndex != 1)
                {
                    return StageNavigationResult.Fail(
                        StageNavigationFailure.TitleNotRecognized,
                        singleTitle.Message);
                }

                singleHardIndex = singleTitle.HardIndex.Value;
            }

            if (singleHardIndex != 1)
            {
                return StageNavigationResult.Fail(
                    StageNavigationFailure.InvalidContext,
                    $"当前 HARD {singleHardIndex}，与唯一 HARD 1 不一致");
            }

            Context.SetWorkStageList(serial, Context.Mode, workId, 1);
            _log.Info("作品仅 1 个 HARD 关卡，无需槽位切换，直接使用当前选中状态");
            return StageNavigationResult.Ok("已确认 HARD 1");
        }

        int currentHardIndex = Context.CurrentHardIndex ?? 0;
        if (_endAligned)
        {
            // 单次手势可能只移动数个节点；每次选择均复核实际编号，拖动本身不能授权消耗。
            await _automation.SwipeAsync(serial, 900, 540, 50, 540, 320, ct);
            await _automation.SwipeAsync(serial, 900, 540, 50, 540, 320, ct);
            await GameTiming.DelayIfPositiveAsync(_options.PageSettleMs, ct);
            currentHardIndex = work.HardCount;
        }
        else if (currentHardIndex == 0 || currentHardIndex == targetHardIndex)
        {
            // 进场时游戏通常已选中末关。重复点第 5 槽可能切到前一关，缓存也不能直接授权略过。
            if (currentHardIndex != 0 && (!Context.IsReliable || Context.Serial != serial ||
                Context.CurrentWorkId != workId || Context.PageState != StagePageState.WorkStageList))
            {
                return StageNavigationResult.Fail(StageNavigationFailure.InvalidContext,
                    L.Text("当前设备或作品与选关记录不一致，已停止选关。"));
            }

            var titleResult = await ReadCurrentHardStageAsync(serial, stageLayout, work, ct);
            if (!titleResult.Success || titleResult.HardIndex is not int readHardIndex)
            {
                Context.Invalidate();
                return StageNavigationResult.Fail(
                    StageNavigationFailure.TitleNotRecognized,
                    titleResult.Message);
            }

            Context.SetWorkStageList(serial, Context.Mode, workId, readHardIndex);
            if (readHardIndex == targetHardIndex)
            {
                _log.Info(L.Format($"已确认选中 HARD {targetHardIndex}，无需重复点击。"));
                return StageNavigationResult.Ok($"已选中 HARD {targetHardIndex}");
            }

            // 新帧与入场记录矛盾时保留实际编号，交给调用方安全返回，不能沿用旧槽位继续操作。
            if (currentHardIndex == targetHardIndex)
                return StageNavigationResult.Fail(StageNavigationFailure.TitleNotRecognized,
                    L.Format($"复核时选中的是 HARD {readHardIndex}，预期 HARD {targetHardIndex}。"));

            currentHardIndex = readHardIndex;
        }

        // 兼容无轨道读取器的旧调用方，不能凭槽位推定后面的关卡已经通关。
        if (!_endAligned && !StageSlotPlanner.ShouldExecute(work.NormalCount, currentHardIndex, targetHardIndex, work.SideStories))
            return StageNavigationResult.Fail(StageNavigationFailure.InvalidContext,
                L.Format($"无法确认 HARD {targetHardIndex} 已通关，已停止选关。"));

        var tapResult = await TapHardStageSlotAsync(
            serial,
            stageLayout,
            work,
            currentHardIndex,
            targetHardIndex,
            ct);
        if (!tapResult.Success)
        {
            return tapResult;
        }

        // 点击后必须重新读取标题，不能只凭内存推断已切换成功。
        if (_titleRecognizer is not null)
        {
            var confirmed = await ReadCurrentHardStageAsync(serial, stageLayout, work, ct);
            if (confirmed.Success && confirmed.HardIndex == targetHardIndex)
            {
                Context.SetWorkStageList(serial, Context.Mode, workId, targetHardIndex);
                return StageNavigationResult.Ok($"已选中 HARD {targetHardIndex}");
            }

            // 右上角标题与点击前完全相同时，通常是入场动画吞掉了第一次点击。
            // 此时用左侧黄色选中节点重新确认真实位置，再按识别结果计算槽位重试一次。
            if (confirmed.Success &&
                (_endAligned || confirmed.HardIndex == currentHardIndex) &&
                (_endAligned || confirmed.Message.StartsWith("识别到 HARD STAGE", StringComparison.Ordinal)) &&
                _progressReader is not null)
            {
                var node = await _progressReader.ReadSelectedNodeAsync(serial, work, ct);
                // 末端活动槽位的位置不随当前选中项变化；标题已确认时，即使呼吸光圈变暗也可重选。
                int? observedHard = node is { Kind: WorkStageKind.Hard, Position: not null, HasPassed: true }
                    ? node.Number : _endAligned ? confirmed.HardIndex : null;
                if (observedHard is int recognizedHardIndex && recognizedHardIndex >= 1 && recognizedHardIndex <= work.HardCount)
                {
                    _log.Warn($"点击后复核为 HARD {recognizedHardIndex}，重新点击 HARD {targetHardIndex}");
                    var retryTap = await TapHardStageSlotAsync(
                        serial,
                        stageLayout,
                        work,
                        _endAligned ? work.HardCount : recognizedHardIndex,
                        targetHardIndex,
                        ct);
                    if (!retryTap.Success)
                    {
                        Context.SetWorkStageList(serial, Context.Mode, workId, recognizedHardIndex);
                        return retryTap;
                    }

                    confirmed = await ReadCurrentHardStageAsync(serial, stageLayout, work, ct);
                    if (confirmed.Success && confirmed.HardIndex == targetHardIndex)
                    {
                        Context.SetWorkStageList(serial, Context.Mode, workId, targetHardIndex);
                        return StageNavigationResult.Ok($"重试后已选中 HARD {targetHardIndex}");
                    }
                }
            }

            // 未能辨认落点时，点击前的编号不能继续授权按关卡页坐标返回。
            if (!confirmed.Success) Context.Invalidate();
            else Context.SetWorkStageList(serial, Context.Mode, workId, confirmed.HardIndex);
            return StageNavigationResult.Fail(
                StageNavigationFailure.TitleNotRecognized,
                confirmed.Success
                    ? $"点击后仍为 HARD {confirmed.HardIndex}，预期 HARD {targetHardIndex}"
                    : confirmed.Message);
        }

        Context.SetWorkStageList(serial, Context.Mode, workId, targetHardIndex);
        return StageNavigationResult.Ok($"已选中 HARD {targetHardIndex}");
    }

    internal StageNextNodeRecognition? FindUnclearedNormal(ScreenImage frame, HardStageEntry work, CancellationToken ct) =>
        (_nodeRecognizer as StageNodeRecognizer)?.FindUnclearedNormal(frame, work, ct);

    internal int? FindUnclearedHard(ScreenImage frame, HardStageEntry work, CancellationToken ct) =>
        _nodeRecognizer is IStageNextNodeRecognizer reader &&
        reader.RecognizeNext(frame, work, ct) is { Position.Kind: WorkStageKind.Hard } next
            ? next.Position.Number : null;

    internal Task<StageNodeRecognition?> ReadRequestNodeAsync(string serial, HardStageEntry work, CancellationToken ct) =>
        (_progressReader ?? throw new InvalidOperationException("请求出击需要关卡识别。")).ReadSelectedNodeAsync(serial, work, ct);

    // 主线短轨道会居中。请求出击补次数时按当前画面的实际编号定位，错选只能重做导航，不能重放已结算的略过。
    internal async Task<StageNodeRecognition?> SelectRequestStageAsync(string serial, HardStageEntry work,
        int target, CancellationToken ct, Func<bool>? isRequestCurrent = null)
    {
        if (_nodeRecognizer is not StageNodeRecognizer reader) throw new InvalidOperationException("请求出击需要关卡识别。");
        var deadline = _automation.ActiveTickCount + _options.TitleWaitTimeoutMs;
        int taps = 0;
        bool revealed = false;
        long retryAt = 0;
        int? observed = null;
        do
        {
            if (isRequestCurrent?.Invoke() == false) return null;
            var screen = ImageCodec.DecodePng(await ClearStageContinuationsAsync(serial, ct));
            var selected = reader.RecognizeSelected(screen, work, ct);
            observed = selected?.Position?.OverallIndex;
            if (observed != target)
            {
                // 留出切换动画时间。只有新画面明确选中了其他关卡，才允许按新坐标重选一次。
                if (taps > 0 && (selected?.Position is null || _automation.ActiveTickCount < retryAt)) continue;
                if (taps >= 2) break;
                if (reader.FindVisiblePosition(screen, work, target, ct, requirePassed: true) is not { } digits)
                {
                    // BOSS 用尽后也可能贴在左侧，只在实际选中的是目标的右邻时短拖一次。
                    if (!revealed && observed == target + 1 && selected is not null && selected.CenterX < StagePedestalMargin + 190 &&
                        isRequestCurrent?.Invoke() != false)
                    {
                        await RevealLeftStageAsync(serial, ct);
                        revealed = true;
                    }
                    continue;
                }
                if (isRequestCurrent?.Invoke() == false) return null;
                _log.Info(L.Format($"请求出击点选已通关的序号 {target} ({digits.CenterX},{digits.CenterY})。"));
                await _automation.TapAsync(serial, digits.CenterX, digits.CenterY, ct);
                taps++;
                retryAt = _automation.ActiveTickCount + _options.PageSettleMs;
            }
            var confirmed = await ReadRequestNodeAsync(serial, work, ct);
            observed = confirmed?.Position?.OverallIndex;
            if (confirmed is { HasPassed: true, Kind: WorkStageKind.Normal or WorkStageKind.Boss or WorkStageKind.SideStory }
                && observed == target) return confirmed;
        } while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct, _automation.ActiveTickCount));
        var last = observed?.ToString() ?? L.Text("未识别");
        throw new InvalidOperationException(L.Format($"请求出击未确认序号 {target} 已选中且已通关，最后选中序号 {last}。"));
    }

    // 现有识别器的台座外圈最大宽度为 260px。槽位可能可点，但其两边未必都在轨道内。
    internal const int StagePedestalMargin = 130;
    internal static bool IsPedestalVisible(int centerX) =>
        centerX >= StagePedestalMargin && centerX <= StageNodeRecognizer.StageNodesRoi.Width - StagePedestalMargin;

    internal async Task RevealLeftStageAsync(string serial, CancellationToken ct)
    {
        _log.Info(L.Text("向右短拖关卡轨道，等待停稳后复核选中关卡。"));
        await _automation.SwipeAsync(serial, 180, 540, 420, 540, 650, ct);
        await GameTiming.DelayIfPositiveAsync(_options.PageSettleMs, ct);
    }

    internal void LogRevealedStage(StageNodeRecognition node) =>
        _log.Info(L.Format($"右拖后确认选中序号 {node.Position!.OverallIndex}，轨道中心 X={node.CenterX}。"));

    internal async Task SelectLastEventNormalAsync(string serial, HardStageEntry work, CancellationToken ct)
    {
        var previous = work.NormalCount;
        await ClearStageContinuationsAsync(serial, ct);
        if (_nodeRecognizer is not StageNodeRecognizer reader) throw new InvalidOperationException("缺少活动关卡节点识别器。");
        // 入场保持游戏当前选择。直接寻找已通关的 NORMAL 末关；支线与 HARD 不能代替它。
        var selected = await _progressReader!.ReadSelectedNodeAsync(serial, work, ct);
        if (selected is { HasPassed: true } && selected.Position?.OverallIndex == previous) return;
        var targetToRight = selected?.Position?.OverallIndex < previous;
        var maxShifts = targetToRight ? previous : work.SideStories + work.HardCount;
        for (var shift = 0; shift <= maxShifts; shift++)
        {
            var current = await _automation.CaptureScreenAsync(serial, ct);
            if (reader.FindVisiblePosition(current, work, previous, ct, requirePassed: true) is not null) break;
            if (shift == maxShifts) break;
            if (targetToRight)
            {
                await _automation.SwipeAsync(serial, 420, 540, 180, 540, 650, ct);
                await GameTiming.DelayIfPositiveAsync(_options.PageSettleMs, ct);
            }
            else await RevealLeftStageAsync(serial, ct);
        }
        var source = await StableObservation.FirstAsync(async () =>
        {
            var frame = await _automation.CaptureScreenAsync(serial, ct);
            return reader.FindVisiblePosition(frame, work, previous, ct, requirePassed: true) is { } digits
                ? new VisibleEventNode(digits, frame) : null;
        },
            GameTiming.ShortRecognitionTimeoutMs, ct)
            ?? throw new InvalidOperationException($"活动轨道未能定位已通关的前一关（序号 {previous}）。");

        var skip = ConfigService.ResolvePath("resources/templates/stage/event/button_skip.png");
        var wait = new WaitOptions { Roi = new(1505, 645, 345, 140), Threshold = .90 };
        var limit = ConfigService.ResolvePath("resources/templates/stage/skip/count_limit.png");
        var wasLimited = await _automation.MatchImageAsync(source.Frame, limit, wait, ct) is not null &&
            await _automation.MatchImageAsync(source.Frame, skip, wait, ct) is null;
        await _automation.TapAsync(serial, source.Digits.CenterX, source.Digits.CenterY, ct);
        var destination = await StableObservation.FirstAsync(async () =>
        {
            var frame = await _automation.CaptureScreenAsync(serial, ct);
            if ((!wasLimited && PreviewDifference(source.Frame, frame) < .25) ||
                await _automation.MatchImageAsync(frame, skip, wait, ct) is null) return null;
            return frame;
        }, GameTiming.ShortRecognitionTimeoutMs, ct);
        if (destination is not null)
        {
            var change = wasLimited ? "次数上限已切换为可用略过" : "战场预览已切换且略过按钮可用";
            _log.Info($"已点选已通关的序号 {previous}，{change}。");
            return;
        }
        // 关卡共用同一张战场插图时，沿用独立的节点选中与通关校验。
        await ConfirmBeforeHardAsync(serial, work, ct, expectedIndex: previous);
    }

    private sealed record VisibleEventNode(Roi Digits, ScreenImage Frame);

    // 仅比较右侧战场插图内部，排除关名、轨道动画、按钮及背景。抽样统计发生明显色差的像素比例。
    private static double PreviewDifference(ScreenImage a, ScreenImage b)
    {
        int changed = 0, total = 0;
        for (var y = 205; y < 510; y += 6)
        for (var x = 1170; x < 1770; x += 6)
        {
            var i = (y * a.Width + x) * 4;
            if (Math.Abs(a.Bgra[i] - b.Bgra[i]) + Math.Abs(a.Bgra[i+1] - b.Bgra[i+1]) +
                Math.Abs(a.Bgra[i+2] - b.Bgra[i+2]) > 72) changed++;
            total++;
        }
        return (double)changed / total;
    }

    internal async Task ConfirmBeforeHardAsync(string serial, HardStageEntry work, CancellationToken ct,
        bool requireVisiblePedestal = false, int? expectedIndex = null)
    {
        int previous = expectedIndex ?? StageSlotPlanner.GetOverallIndex(work.NormalCount, 1, work.SideStories) - 1;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            var node = await _progressReader!.ReadSelectedNodeAsync(serial, work, ct);
            if (node is { HasPassed: true } && node.Position?.OverallIndex == previous &&
                (!requireVisiblePedestal || IsPedestalVisible(node.CenterX)))
            {
                if (requireVisiblePedestal) LogRevealedStage(node);
                return;
            }
            if (attempt == 1 && _endAligned && requireVisiblePedestal && _nodeRecognizer is StageNodeRecognizer recognizer)
            {
                var first = recognizer.FindVisiblePosition(await _automation.CaptureScreenAsync(serial, ct), work, previous, ct);
                if (first is { } candidate)
                {
                    _log.Info($"活动轨道已定位序号 {previous}，重新点选 ({candidate.CenterX},{candidate.CenterY})。");
                    await _automation.TapAsync(serial, candidate.CenterX, candidate.CenterY, ct);
                    await GameTiming.DelayIfPositiveAsync(_options.PageSettleMs, ct);
                }
            }
            await GameTiming.DelayIfPositiveAsync(GameTiming.ConfirmationIntervalMs, ct);
        }
        if (_nodeRecognizer is StageNodeRecognizer failed) await failed.SaveLastFailureAsync(serial);
        throw new InvalidOperationException("未确认 HARD 1 前一关的选中编号与通关状态。");
    }

    /// <summary>根据当前 HARD 位置计算目标槽位并点击；用于首次选择和动画阻挡后的单次重试。</summary>
    private async Task<StageNavigationResult> TapHardStageSlotAsync(
        string serial,
        UiLayout stageLayout,
        HardStageEntry work,
        int currentHardIndex,
        int targetHardIndex,
        CancellationToken ct)
    {
        UiAnchor slot;
        string slotDescription;
        if (work.HardCount == 5 && targetHardIndex == 1)
        {
            // 五个 HARD 的作品会把 HARD 1 固定显示在屏幕左边缘，不能按当前关卡推算普通槽位。
            slot = stageLayout.Require("fiveHardStage1",
                "关卡布局缺少 fiveHardStage1 锚点");
            slotDescription = "五 HARD 专用位置";
        }
        else
        {
            if (!StageSlotPlanner.TryGetSlotIndex(
                    work.NormalCount,
                    work.HardCount,
                    currentHardIndex,
                    targetHardIndex,
                    out var slotIndex,
                    work.SideStories))
            {
                return StageNavigationResult.Fail(
                    StageNavigationFailure.InvalidContext,
                    $"目标 HARD {targetHardIndex} 不在当前五槽位视口内");
            }

            slot = stageLayout.Require($"stageSlot{slotIndex}",
                $"关卡布局缺少 stageSlot{slotIndex} 锚点");
            slotDescription = $"槽位 {slotIndex}";
        }

        await ClearStageContinuationsAsync(serial, ct);
        _log.Info($"点击 HARD {targetHardIndex} {slotDescription}: ({slot.CenterX},{slot.CenterY})");
        await _automation.TapAsync(serial, slot.CenterX, slot.CenterY, ct);
        await GameTiming.DelayIfPositiveAsync(_options.PageSettleMs, ct);
        return StageNavigationResult.Ok($"已点击 HARD {targetHardIndex}");
    }

    /// <summary>
    /// 略过结算返回关卡页后再次确认仍处于预期 HARD。
    /// 这一步防止网络延迟、入场动画或漏点导致流程误以为略过已经完成。
    /// </summary>
    public async Task<StageNavigationResult> ConfirmCurrentHardStageAsync(
        string serial,
        UiLayout stageLayout,
        HardStageEntry work,
        int expectedHardIndex,
        CancellationToken ct = default)
    {
        var confirmed = await ReadCurrentHardStageAsync(serial, stageLayout, work, ct, expectedHardIndex);
        if (!confirmed.Success && !work.HasExpert)
            confirmed = await ReadCurrentHardStageAsync(serial, stageLayout, work, ct);
        if (!confirmed.Success || confirmed.HardIndex != expectedHardIndex)
        {
            Context.Invalidate();
            return StageNavigationResult.Fail(
                StageNavigationFailure.TitleNotRecognized,
                confirmed.Success
                    ? $"略过后关卡为 {HardStageEntry.StageLabel(confirmed.HardIndex ?? 0)}，预期 {HardStageEntry.StageLabel(expectedHardIndex)}"
                    : confirmed.Message);
        }

        Context.SetWorkStageList(serial, Context.Mode, work.Id, expectedHardIndex);
        return StageNavigationResult.Ok($"已确认仍处于 {HardStageEntry.StageLabel(expectedHardIndex)}");
    }
}
