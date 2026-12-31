using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed partial class StageService
{
    /// <summary>同一作品的 HARD 和 EXPERT 可能在入场动画中切换。略过前依据按钮所在帧核对目标和通关标记。</summary>
    internal bool IsPassedMainTargetSelected(ScreenImage screen, HardStageEntry work, int target, UiLayout layout, CancellationToken ct)
    {
        if (!work.HasExpert || _nodeRecognizer is not IHardStageTrackReader reader ||
            !Context.IsReliable || Context.PageState != StagePageState.WorkStageList ||
            Context.CurrentWorkId != work.Id || Context.CurrentHardIndex != target) return false;
        var track = reader.ReadHardTrack(screen, work, target, ct);
        if (track.Selected != target || track.UnmappedHalo || track.PassedTarget is null) return false;
        var title = (_titleRecognizer as OnnxStageTitleRecognizer)?.Recognize(screen,
            layout.Require("stageTitle", "关卡布局缺少 stageTitle 锚点").Roi, ct);
        return new HardTrackSelection(work.Id, title?.HardIndex, track, work.HardCount, target, HasExpert: true).Matches;
    }

    /// <summary>主线进场、选关与结算共用同一帧的轨道和标题，避免把切关前的标题配给新节点。</summary>
    private async Task<HardTrackSelection> ReadMainHardTrackAsync(string serial, ScreenImage screen, Roi titleRoi,
        HardStageEntry work, int target, IHardStageTrackReader reader, CancellationToken ct)
    {
        var track = await Task.Run(() => reader.ReadHardTrack(screen, work, target, ct), ct);
        var title = _titleRecognizer is OnnxStageTitleRecognizer ocr
            ? await Task.Run(() => ocr.Recognize(screen, titleRoi, ct), ct)
            : _titleRecognizer is null ? null : await _titleRecognizer.RecognizeAsync(serial, titleRoi, ct: ct);
        return new(work.Id, title?.HardIndex, track, work.HardCount, target, HasExpert: work.HasExpert);
    }

    /// <summary>默认选择和轨道偏移相互独立。只点当帧已通关的目标，用操作后新帧确认实际选择。</summary>
    internal async Task<StageNavigationResult> SelectOnHardTrackAsync(string serial, UiLayout layout,
        HardStageEntry work, int target, IHardStageTrackReader reader, CancellationToken ct,
        HistoryStageVision? history = null)
    {
        // 两个目录可能有相同的作品编号。历史轨道独立复核同帧 Logo，不读写主线的定位或标题。
        var context = history is null ? Context : null;
        var expert = target == HardStageEntry.ExpertIndex && work.HasExpert && history is null;
        if (target < 1 || target > work.HardCount && !expert || context is not null &&
            (!context.IsReliable || context.Serial != serial || context.CurrentWorkId != work.Id ||
             context.PageState != StagePageState.WorkStageList))
            return StageNavigationResult.Fail(StageNavigationFailure.InvalidContext,
                L.Text("当前设备或作品与选关记录不一致，已停止选关。"));

        var label = HardStageEntry.StageLabel(target);
        var titleRoi = history is null ? layout.Require("stageTitle", "关卡布局缺少 stageTitle 锚点").Roi : default;
        var window = Math.Max(0, _options.TitleWaitTimeoutMs);
        var deadline = _automation.ActiveTickCount + window;
        var passed = false;
        var taps = 0;
        var swipes = 0;
        long retryAt = 0;
        (int? First, int? Last) beforeSwipe = default;
        long swipeRetryAt = 0;
        while (true)
        {
            var png = await ClearStageContinuationsAsync(serial, ct);
            var screen = ImageCodec.DecodePng(png);
            var selection = history is not null
                ? await Task.Run(() => HardTrackSelection.ReadHistory(screen, work, target, reader,
                    history, _automation.GlobalScreens.TextOcr, ct), ct)
                : await ReadMainHardTrackAsync(serial, screen, titleRoi, work, target, reader, ct);
            if (selection.WorkId.HasValue && selection.WorkId != work.Id)
                return StageNavigationResult.Fail(StageNavigationFailure.InvalidContext,
                    L.Text("历史作品身份或当前页面不符，停止后续点击。"));
            // 标题和光圈在切换动画中可能暂时不同。此时既不能确认已选中，也不能按旧位置补点。
            var track = selection.Track;
            var current = selection.Current;
            if (!selection.Conflict && (current.HasValue || track.First.HasValue || track.Locked || track.NormalOnly))
            {
                context?.SetWorkStageList(serial, context.Mode, work.Id, current);
                if (track.Locked)
                    return StageNavigationResult.Fail(StageNavigationFailure.WorkStageLocked,
                        L.Format($"{label} 尚未通关。"));
                if (expert && selection.Matches)
                    return StageNavigationResult.Ok($"已选中 {label}");

                // 主线保留点击前的通关证据。历史关卡的详情可能还在显示屏外节点，必须同帧复核目标。
                if (!expert && current == target && passed && (history is null || selection.Matches))
                {
                    if (taps == 0) _log.Info(L.Format($"已确认选中 {label}，无需重复点击。"));
                    return StageNavigationResult.Ok($"已选中 {label}");
                }

                // 默认选中末关时，标题与光圈可能随入场动画一起转到其他关。未发出切关动作时
                // 留出一次重绘机会再独立读编号；若已漂移，按新位置选关。
                if (selection.Matches)
                {
                    passed = true;
                    await GameTiming.DelayIfPositiveAsync(Math.Min(_options.PageSettleMs, GameTiming.ConfirmationIntervalMs), ct);
                    continue;
                }

                if (track.PassedTarget is { } point && taps < 2 &&
                    (!passed || current.HasValue && _automation.ActiveTickCount >= retryAt))
                {
                    _log.Info(L.Format($"点击已通关的 {label} 节点 ({point.CenterX},{point.CenterY})。"));
                    await _automation.TapAsync(serial, point.CenterX, point.CenterY, ct);
                    passed = true;
                    taps++;
                    retryAt = _automation.ActiveTickCount + GameTiming.RecognitionIntervalMs;
                    await GameTiming.DelayIfPositiveAsync(_options.PageSettleMs, ct);
                    deadline = _automation.ActiveTickCount + window;
                    continue;
                }

                // 仅在可见编号范围之外拖动。范围内缺失的编号或通关标志需要等新帧，不能猜槽位。
                if (swipes < StageSlotPlanner.SlotCount - 1 && _automation.ActiveTickCount >= retryAt &&
                    (beforeSwipe != (track.First, track.Last) || _automation.ActiveTickCount >= swipeRetryAt) &&
                    (target < track.First || target > track.Last || track.NormalOnly))
                {
                    if (track.NormalOnly)
                    {
                        // 只见普通关时，右侧详情可能仍显示屏外选中的 HARD。先拖至末段，再按新帧实读编号。
                        await _automation.SwipeAsync(serial, 946, 564, 129, 564, 510, ct);
                        await GameTiming.DelayIfPositiveAsync(_options.PageSettleMs, ct);
                    }
                    else if (target < track.First)
                        await RevealLeftStageAsync(serial, ct);
                    else
                    {
                        _log.Info(L.Text("向左短拖关卡轨道，等待停稳后复核选中关卡。"));
                        await _automation.SwipeAsync(serial, 420, 540, 180, 540, 650, ct);
                        await GameTiming.DelayIfPositiveAsync(_options.PageSettleMs, ct);
                    }
                    swipes++;
                    beforeSwipe = (track.First, track.Last);
                    swipeRetryAt = _automation.ActiveTickCount + GameTiming.RecognitionIntervalMs;
                    deadline = _automation.ActiveTickCount + window;
                    continue;
                }
            }

            if (await GameTiming.WaitForNextObservationAsync(deadline,
                    Math.Min(_options.TitlePollIntervalMs, GameTiming.ConfirmationIntervalMs), ct, _automation.ActiveTickCount)) continue;

            if (!current.HasValue && !track.First.HasValue) context?.Invalidate();
            else context?.SetWorkStageList(serial, context.Mode, work.Id, current);
            await _automation.GlobalScreens.CheckAbnormalScreenAsync(screen, ct);
            if (reader is StageNodeRecognizer nodes)
                await nodes.SaveHardTrackFailureAsync(serial, png, screen, new
                {
                    workId = work.Id, observedWorkId = selection.WorkId, target, title = selection.Title,
                    halo = track.Selected, multipleHalos = track.MultipleHalos, unmappedHalo = track.UnmappedHalo,
                    targetVisible = track.TargetVisible, passed = track.PassedTarget.HasValue, conflict = selection.Conflict,
                    first = track.First, last = track.Last, taps, swipes
                });
            return StageNavigationResult.Fail(StageNavigationFailure.TitleNotRecognized,
                L.Format($"等待选中已通关的 {label} 超时，{selection.Describe()}。"));
        }
    }
}
