using GGEA.App.Automation;
using GGEA.App.Logging;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>点击历史关卡后竞争观察下载弹窗与目标节点页；下载不代表导航成功，最终仍需两帧作品确认。</summary>
internal sealed class HistoryPartEntryWaiter(
    Func<CancellationToken, Task<(HistoryStageObservation Page, DownloadDialogService.DownloadDialogButtons Buttons)>> observe,
    Func<int, int, CancellationToken, Task> tap,
    IGgeaLog log,
    Func<int, CancellationToken, Task> delay, Action? onDownload = null, Func<long>? tickCount = null)
{
    /// <summary>下载只提交一次，最多等待十分钟；节点页出现后，仅用短窗口复核作品身份。</summary>
    public async Task WaitAsync(int workId, bool allowDownload, CancellationToken ct)
    {
        var confirmations = 0;
        var downloadClicked = false;
        var verifyingWork = false;
        var downloadVisible = false;
        long Now() => tickCount?.Invoke() ?? Environment.TickCount64;
        var deadline = Now() + GameTiming.ShortRecognitionTimeoutMs;
        HistoryStageObservation? last = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var (page, buttons) = await observe(timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                last = page;
                downloadVisible = buttons.Download is not null;
                var now = Now();
                if (downloadClicked && now >= deadline) break;
                // 弹窗可能透出背景 Logo，同帧出现时弹窗优先，不能把背景当成已进入。
                if (buttons.Download is not null)
                {
                    confirmations = 0;
                    if (!allowDownload)
                    {
                        if (buttons.Cancel is not null)
                        {
                            await tap(buttons.Cancel.CenterX, buttons.Cancel.CenterY, timeout.Token);
                            log.Warn("历史关卡检测到下载界面，未允许下载，已取消并停止当前目标。");
                            throw new InvalidOperationException("未允许下载游戏数据，历史关卡推进已停止。");
                        }
                    }
                    else if (!downloadClicked)
                    {
                        await tap(buttons.Download.CenterX, buttons.Download.CenterY, timeout.Token);
                        onDownload?.Invoke();
                        downloadClicked = true;
                        deadline = Now() + (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
                        timeout.CancelAfter(TimeSpan.FromMinutes(10));
                        log.Info("历史关卡检测到下载界面，已点击下载，继续等待目标作品 Logo 与关卡页。");
                    }
                }
                else
                {
                    // 已经进入节点页时，缺失或相近的 Logo 属于身份识别问题。只收紧一次，
                    // 后续过渡帧、错误作品或重新闪现的弹窗都不能恢复或延长下载预算。
                    if (downloadClicked && !verifyingWork && page.Page == HistoryPageKind.StageNodes)
                    {
                        verifyingWork = true;
                        if (deadline - now > GameTiming.ShortRecognitionTimeoutMs)
                        {
                            deadline = now + GameTiming.ShortRecognitionTimeoutMs;
                            timeout.CancelAfter(GameTiming.ShortRecognitionTimeoutMs);
                        }
                        log.Info($"下载后已见历史关卡节点页，复核作品 {workId}，剩余 {(deadline - now) / 1000.0:F1} 秒。");
                    }
                    confirmations = page.Page == HistoryPageKind.StageNodes && page.DetailWorkId == workId
                        ? confirmations + 1 : 0;
                    if (confirmations >= 2) return;
                }
                // 无需下载时保留末帧候选的相邻复核。下载后的复核不能越过总时限。
                if (confirmations == 1 && !downloadClicked)
                    await delay(GameTiming.ConfirmationIntervalMs, timeout.Token);
                else
                {
                    var remaining = deadline - Now();
                    if (remaining <= 0) break;
                    var interval = verifyingWork ? GameTiming.ConfirmationIntervalMs : GameTiming.RecognitionIntervalMs;
                    await delay((int)Math.Min(remaining, interval), timeout.Token);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            // 截图或延时耗尽预算时，与正常轮询超时共用最后一帧诊断。
        }
        ct.ThrowIfCancellationRequested();
        var phase = verifyingWork ? "节点页作品复核" : downloadClicked ? "等待下载完成" : "等待下载弹窗或节点页";
        log.Warn($"历史关卡入场超时（{phase}），期望作品 {workId} 的关卡页，最后观察：{last?.Page}，" +
            $"作品 ID {last?.DetailWorkId?.ToString() ?? "未知"}，下载按钮{(downloadVisible ? "可见" : "未见")}。");
        if (downloadClicked && !verifyingWork)
            throw new InvalidOperationException("历史关卡下载后等待目标作品页面超过十分钟，已停止。");
        throw new InvalidOperationException(downloadClicked
            ? "历史关卡下载后未确认目标作品 Logo 与关卡页，已停止。"
            : "等待历史关卡下载按钮或目标作品 Logo 超时，已停止；请检查下载许可或页面状态。");
    }
}
