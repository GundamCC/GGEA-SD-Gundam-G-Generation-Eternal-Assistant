using GGEA.App.Automation;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed partial class SortieFlowService
{
    internal async Task<AutoFarmResult> RunFarmAsync(string serial, AutoFarmOptions options,
        Action<string> report, CancellationToken ct)
    {
        var result = await AutoFarmRunner.RunAsync(options.Rounds,
            token => TryStartFarmAsync(serial, options, report, token),
            (more, token) => ExecuteAfterSortieAsync(serial, options.AllowDownload, options.AllowEmptySlotSortie,
                more, options.AllowTerrainUnsuitableSortie, ct: token, recoverySortieTemplate: options.SortieTemplate),
            (more, token) => ExecuteNextRoundAsync(serial, more, ct: token, allowDownload: options.AllowDownload,
                allowEmptySlotSortie: options.AllowEmptySlotSortie, allowTerrainUnsuitableSortie: options.AllowTerrainUnsuitableSortie,
                recoverySortieTemplate: options.SortieTemplate), report, _log, ct);
        if (!result.Succeeded) return result;
        return await WaitForFarmExitAsync(serial, ct) ? result : new(false, L.Text("刷取已结算，未确认返回选择关卡页。"));
    }

    internal async Task<bool> WaitForFarmExitAsync(string serial, CancellationToken ct)
    {
        var title = new SelectStageTitleRecognizer("resources/templates/stage/sortie/title_select_stage.png");
        var exit = new SettlementExit();
        var arrived = await StableObservation.FirstAsync(async () =>
        {
            var frame = await _automation.CaptureScreenAsync(serial, ct);
            if (await HandleSettlementExitAsync(serial, frame, exit, false, ct)) return null;
            return title.Recognize(frame, ct) || IsProgressStageReady(frame, ct) ? frame : null;
        }, 60000, ct);
        return arrived is not null;
    }

    // 首次进入时按钮可能还在加载。只重试识别，命中即取当帧坐标，出击命令不在轮询内重发。
    private async Task<bool> TryStartFarmAsync(string serial, AutoFarmOptions options,
        Action<string> report, CancellationToken ct)
    {
        ScreenImage? last = null;
        var sortie = await StableObservation.FirstAsync(async () =>
        {
            var screen = last = await _automation.CaptureSortieScreenAsync(serial, ct);
            var roi = new Roi(screen.Width * 3 / 4, screen.Height * 3 / 4, screen.Width / 4, screen.Height / 4);
            return await Task.Run(() => Match(screen, options.SortieTemplate, roi, StageSortieTemplateThreshold), ct);
        }, GameTiming.MinimumRecognitionWindowMs, ct);
        if (sortie is null)
        {
            ct.ThrowIfCancellationRequested();
            _log.Warn($"等待首轮出击按钮 {GameTiming.MinimumRecognitionWindowMs}ms 超时，最后一帧右下角未识别到出击按钮，未发送出击指令。");
            if (last is not null)
                await _automation.RecognitionEvidence.SaveContextAsync("farm-entry", serial, last,
                    new { step = "等待首轮出击按钮", timeoutMs = GameTiming.MinimumRecognitionWindowMs, sortieSent = false });
            return false;
        }
        _log.Info(L.Format($"识别到出击按钮: 中心 ({sortie.CenterX},{sortie.CenterY})，置信度 {sortie.Confidence:P1}"));
        report(L.Format($"第 {1}/{options.Rounds} 轮：已识别出击按钮，正在点击…"));
        ct.ThrowIfCancellationRequested();
        await _automation.TapAsync(serial, sortie.CenterX, sortie.CenterY, ct);
        return true;
    }
}
