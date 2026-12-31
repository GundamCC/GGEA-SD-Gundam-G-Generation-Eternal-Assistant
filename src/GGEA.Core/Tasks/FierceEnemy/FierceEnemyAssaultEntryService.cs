using GGEA.App.Localization;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Logging;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>活动选中后的进入与 OCR 次数检查；此阶段不消费次数或发起战斗。</summary>
public sealed class FierceEnemyAssaultEntryService(AutomationService automation, IGgeaLog log,
    FierceEnemyAssaultSkipCountRecognizer counter, int timeoutMs = GameTiming.RecognitionTimeoutMs, int pollIntervalMs = GameTiming.RecognitionIntervalMs)
{
    public const string ButtonTemplate = "resources/templates/stage/event/button_to_event.png";
    public static readonly Roi ButtonRegion = new(1400, 780, 500, 200);
    internal static string EntryFailure => L.Text("未能同时确认普通「强敌来袭」的选中箭头和「前往事件」按钮，已停止导航。");

    /// <summary>预检按钮与模型，使资源错误在完整导航开始前暴露。</summary>
    public void Validate()
    {
        ImageCodec.DecodePng(System.IO.File.ReadAllBytes(ConfigService.ResolvePath(ButtonTemplate)));
        counter.Validate();
    }

    /// <summary>确认普通强敌选中和按钮同帧出现后进入，再核对剩余次数。</summary>
    public async Task<FierceEnemyAssaultSkipCount> EnterAndReadAsync(string serial, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Validate();
        if (!await EnterAsync(serial, ct)) return new(null, EntryFailure);
        return await ReadCountAsync(serial, ct);
    }

    /// <summary>只进入活动；自动战斗不受每日略过次数限制。</summary>
    public async Task<bool> EnterAsync(string serial, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var options = new WaitOptions { Roi = ButtonRegion, Threshold = .85, TimeoutMs = timeoutMs,
            PollIntervalMs = pollIntervalMs, AllowGlobalContinuation = false };
        // 各活动共享标题和跳转按钮，切换期间上一活动的按钮可能仍在。必须在新帧确认箭头指向普通卡。
        var recognizer = new FierceEnemyAssaultRecognizer(ConfigService.ResolvePath(FierceEnemyAssaultService.EntryTemplate));
        var selected = false;
        var entered = await EnterSelectedAsync(automation, serial, options, async (screen, token) =>
            selected = await Task.Run(() => recognizer.IsAssaultSelected(screen, token), token), ct);
        if (!entered)
            log.Warn(L.Text(selected
                ? "等待进入强敌来袭超时，最后一帧已选中普通卡，未确认「前往事件」按钮。"
                : "等待进入强敌来袭超时，最后一帧未确认选中箭头指向普通卡。"));
        return entered;
    }

    internal static async Task<bool> EnterSelectedAsync(AutomationService automation, string serial, WaitOptions options,
        Func<ScreenImage,CancellationToken,Task<bool>> identity, CancellationToken ct)
    {
        var buttonPath = ConfigService.ResolvePath(ButtonTemplate);
        var match = await StableObservation.FirstAsync(async () =>
        {
            var screen = await automation.CaptureScreenAsync(serial, ct);
            return await identity(screen, ct) ? await automation.MatchImageAsync(screen, buttonPath, options, ct) : null;
        }, options.TimeoutMs, ct);
        if (match is null)
            return false;
        await automation.TapAsync(serial, match.CenterX, match.CenterY, ct);
        return true;
    }

    /// <summary>有限观察直到首次可靠识别次数；零次立即作为正常结束结果返回，未知不放行。</summary>
    public async Task<FierceEnemyAssaultSkipCount> ReadCountAsync(string serial, CancellationToken ct = default)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var waitingReported = false;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var screen = await automation.CaptureScreenAsync(serial, ct);
            var count = await Task.Run(() => counter.Recognize(screen, ct), ct);
            if (count.Remaining is not null)
            {
                // 零次作为任务结束原因由调用方统一记录，避免服务与 UI 连续输出同一句提示。
                if (count.CanSkip) log.Info(count.Message);
                return count;
            }
            if (!waitingReported)
            {
                log.Info("等待识别强敌来袭略过次数。");
                waitingReported = true;
            }
            await Task.Delay(pollIntervalMs, ct);
        }
        var message = L.Text("未可靠识别强敌来袭略过次数，已停止任务。");
        log.Warn(message);
        return new(null, message);
    }
}
