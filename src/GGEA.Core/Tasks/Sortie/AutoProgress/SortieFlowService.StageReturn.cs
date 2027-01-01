using GGEA.App.Automation;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed partial class SortieFlowService
{
    private async Task<SortieFlowResult> PreparationStalledAsync(string serial, ScreenImage screen)
    {
        ProgressTrace.Stage("preparation-stalled");
        _log.Warn("出击后持续停留在带 AP 的出击准备页，尝试返回核对原关进度，不重复出击。");
        await _automation.RecognitionEvidence.SaveContextAsync("progress-preparation", serial, screen,
            new { step = "确认出击转场", observation = "仍在带 AP 的出击准备页", sortieSent = true,
                timeoutMs = GameTiming.RecognitionTimeoutMs });
        return SortieFlowResult.ProgressPreparationStalled;
    }

    /// <summary>已发送出击却未见开场时，只沿新帧确认的返回箭头离开。选关页仅交回复核，不计通关。</summary>
    internal async Task<SortieFlowResult> VerifyDepartureAsync(string serial, MainScreenNavigator navigator,
        Func<ScreenImage, CancellationToken, bool> confirmSelectedNode, CancellationToken ct,
        int pollIntervalMs = GameTiming.ConfirmationIntervalMs)
    {
        if (!await navigator.TryLeaveApPreparationAsync(serial, ct)) return SortieFlowResult.ProgressPreparationStalled;
        ProgressTrace.Stage("return-to-stage");
        _log.Info("已从出击准备页点击返回，等待原作品选关页，不计通关。");
        var deadline = _automation.ActiveTickCount + GameTiming.RecognitionTimeoutMs;
        var preparation = new ChallengePreparationPage();
        do
        {
            var screen = await CaptureProgressScreenAsync(serial, ct);
            if (await HandleTerminalStateAsync(serial, screen, ct) is { } terminal) return terminal;
            if (!preparation.IsApPreparation(screen, ct) && IsProgressStageReady(screen, ct, confirmSelectedNode))
                return SortieFlowResult.ProgressResumeStage;
        } while (await GameTiming.WaitForNextObservationAsync(deadline, pollIntervalMs, ct, _automation.ActiveTickCount));
        return SortieFlowResult.ProgressExitUnconfirmed;
    }

    /// <summary>
    /// HARD 推图借用刷本结算，但退出点击不等于选关页已加载；实际入口或可信选中节点出现后交回队列，标题不是唯一门槛。
    /// 普通刷本仍保留原返回语义；失败结果原样传递，不补点、不猜测下一关，也不提前计为通关。
    /// </summary>
    public async Task<SortieFlowResult> ConfirmHardProgressReturnAsync(string serial, SortieFlowResult result,
        string titleTemplate, CancellationToken ct = default, int timeoutMs = 60000, int pollIntervalMs = GameTiming.RecognitionIntervalMs,
        TimeProvider? timeProvider = null,
        Func<ScreenImage, CancellationToken, bool>? confirmSelectedNode = null,
        Func<ScreenImage, CancellationToken, Task<bool>>? confirmPreparation = null, bool mainExpertAttempt = false)
    {
        ct.ThrowIfCancellationRequested();
        if (result != SortieFlowResult.AllRoundsCompleted) return result;
        ProgressTrace.Stage("return-to-stage");
        var title = new SelectStageTitleRecognizer(titleTemplate);
        var clock = timeProvider ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        var exit = new SettlementExit();
        var preparationFrames = 0;
        _log.Info("HARD 结算已发送返回点击，等待实际选择关卡页，确认后再读取下一关。");
        while (clock.GetElapsedTime(started).TotalMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            // 公共截图入口保留网络保护；规格检查与推图主循环一致，过渡画面不交给编号识别器。
            var screen = await CaptureProgressScreenAsync(serial, ct);
            if (await HandleTerminalStateAsync(serial, screen, ct, returningFromExpert: mainExpertAttempt) is { } terminal)
                return terminal;
            ct.ThrowIfCancellationRequested();
            // 与 NORMAL 相同，准备页专属证据优先；连续新帧确认后交回编制会话，不计为通关。
            if (confirmPreparation is not null && await confirmPreparation(screen, ct))
            {
                if (++preparationFrames >= 2) return SortieFlowResult.ProgressResumePreparation;
                await Task.Delay(Math.Clamp(pollIntervalMs, 1, GameTiming.ConfirmationIntervalMs), ct);
                continue;
            }
            preparationFrames = 0;
            // 限次关已发过一次选择关卡。保留奖励推进，不重发旧结算页上的选关动作。
            if (mainExpertAttempt
                ? await HandleSettlementContinuationAsync(serial, screen, ct, true)
                : await HandleSettlementExitAsync(serial, screen, exit, true, ct))
            {
                await Task.Delay(Math.Max(1, pollIntervalMs), ct);
                continue;
            }
            if (IsProgressStageReady(screen, ct, confirmSelectedNode))
            {
                _log.Info(title.Recognize(screen, ct)
                    ? "HARD 结算后已确认选择关卡页，开始读取当前真实节点。"
                    : "HARD 结算后标题暂未识别，已通过实际入口或选中关卡确认返回，开始读取真实节点。");
                return SortieFlowResult.ProgressStageCompleted;
            }
            await Task.Delay(Math.Max(1, pollIntervalMs), ct);
        }
        ct.ThrowIfCancellationRequested();
        _log.Warn($"HARD 结算后等待选择关卡页超时（{timeoutMs}ms），停止本次推图；尚未确认返回，不计为完成。");
        return SortieFlowResult.ProgressTimeout;
    }
}
