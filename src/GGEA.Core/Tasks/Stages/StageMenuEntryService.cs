using GGEA.App.Localization;
using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Logging;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>关卡菜单的共享入口：确认左上角标题后，调用方才可进入具体关卡类型。</summary>
public sealed class StageMenuEntryService
{
    /// <summary>随包分发的关卡菜单左上角标题素材。</summary>
    public const string TitleTemplate = "resources/templates/stage/title_stage.png";
    // 顶层菜单标题位于左端，区域需容纳日文标题，并排除子页长标题末尾的“关卡”。
    internal static readonly Roi TitleRegion = new(0, 0, 330, 120);
    private readonly AutomationService _automation;
    private readonly IGgeaLog _log;
    private readonly string _titleTemplatePath;
    private readonly int _timeoutMs;
    private readonly int _pollIntervalMs;

    /// <summary>默认等待标题最多二十秒；测试可注入素材路径和较短的等待预算。</summary>
    public StageMenuEntryService(AutomationService automation, IGgeaLog log,
        string? titleTemplatePath = null, int timeoutMs = GameTiming.RecognitionTimeoutMs, int pollIntervalMs = GameTiming.RecognitionIntervalMs)
    {
        _automation = automation;
        _log = log;
        _titleTemplatePath = titleTemplatePath ?? ConfigService.ResolvePath(TitleTemplate);
        _timeoutMs = timeoutMs;
        _pollIntervalMs = pollIntervalMs;
    }

    /// <summary>普通任务共享关卡入口的单次补点，不接管调用方的失败恢复。</summary>
    public Task<StageNavigationResult> OpenFromHomeAsync(string serial, UiLayout mainLayout,
        int settleDelayMs, CancellationToken ct = default)
        => OpenFromHomeAsync(serial, mainLayout, settleDelayMs, ct, null);

    /// <summary>推图只在打开关卡菜单这一步允许恢复。回调须确认已回到主页，否则终止当前队列。</summary>
    internal async Task<StageNavigationResult> OpenFromHomeAsync(string serial, UiLayout mainLayout,
        int settleDelayMs, CancellationToken ct, Func<CancellationToken, Task>? recoverHome)
    {
        ct.ThrowIfCancellationRequested();
        var nav = mainLayout.Find("navStage")
            ?? throw new InvalidOperationException(L.Text("主界面布局缺少 navStage 锚点"));
        // 素材缺失属于资源问题，不能先点击再误报为主界面卡顿。
        if (!File.Exists(_titleTemplatePath))
            return Fail(L.Text("缺少关卡界面标题素材 title_stage.png，未进入关卡；请检查模板资源是否完整。"));

        var gift = mainLayout.Find("navGift");
        var giftWait = gift is null ? null : new WaitOptions { Roi = gift.Roi, Threshold = .88 };
        var titleWait = new WaitOptions { Roi = TitleRegion, Threshold = .85, AllowGlobalContinuation = false };

        // 使命等子页也可能点亮「主画面」。沿用主页礼物图标核验，并排除暗幕或缺失的底栏文字。
        bool CanOpen(ScreenImage screen) =>
            HasStageLabel(screen, nav) && _automation.NavigationHome.IsMainScreen(screen, ct) &&
            (giftWait is null || _automation.MatchTemplates(screen, "resources/templates/home/nav_gift_icon.png", giftWait, ct) is not null);

        async Task<bool> SendAsync(long expiresAt)
        {
            var started = Environment.TickCount64;
            var sent = await _automation.TryTapNavigationAsync(serial, nav.CenterX, nav.CenterY, expiresAt, CanOpen, ct);
            if (sent) _log.Info($"进入关卡菜单: ({nav.CenterX},{nav.CenterY})");
            else _log.Info(L.Text("关卡入口已变化或操作过期，取消本次点击并重新识别。"));
            if (Environment.TickCount64 - started >= GameTiming.RecognitionIntervalMs)
                _log.Info(L.Format($"关卡入口输入耗时 {Environment.TickCount64 - started} 毫秒。"));
            return sent;
        }

        async Task<bool> TryOpenAsync(bool allowRetry)
        {
            // 调用方已确认主页。真实设备借用输入前的预检帧否决陈旧操作，不凭已发送就进入下一步。
            var started = _automation.ActiveTickCount;
            var taps = await SendAsync(Environment.TickCount64 + GameTiming.RecognitionIntervalMs) ? 1 : 0;
            var sentAt = _automation.ActiveTickCount;
            var deadline = (taps > 0 ? sentAt : started) + Math.Max(0, _timeoutMs);
            if (taps > 0) await GameTiming.DelayIfPositiveAsync(settleDelayMs, ct);
            bool home;
            while (true)
            {
                var capturedAt = Environment.TickCount64;
                var screen = await _automation.CaptureScreenAsync(serial, ct);
                var title = await _automation.MatchImageAsync(screen, _titleTemplatePath, titleWait, ct);
                ct.ThrowIfCancellationRequested();
                if (title is not null)
                {
                    _log.Info($"识别成功: {Path.GetFileName(_titleTemplatePath)} -> {title}");
                    return true;
                }
                home = await Task.Run(() => CanOpen(screen), ct);
                var now = _automation.ActiveTickCount;
                if (now >= deadline) break;
                if (home && (taps == 0 || allowRetry && taps == 1 && now - sentAt >= GameTiming.RecognitionIntervalMs))
                {
                    await _automation.GlobalScreens.CheckAbnormalScreenAsync(screen, ct);
                    var expiresAt = Math.Min(capturedAt + GameTiming.RecognitionIntervalMs,
                        Environment.TickCount64 + deadline - _automation.ActiveTickCount);
                    if (await SendAsync(expiresAt))
                    {
                        taps++;
                        sentAt = _automation.ActiveTickCount;
                        if (taps == 2) _log.Info(L.Text("仍停留在主界面，已补点一次「关卡」，等待菜单标题。"));
                        await GameTiming.DelayIfPositiveAsync(settleDelayMs, ct);
                        continue;
                    }
                }
                if (!await GameTiming.WaitForNextObservationAsync(deadline, _pollIntervalMs, ct, _automation.ActiveTickCount))
                    break;
            }
            _log.Info(home ? L.Text("等待关卡菜单超时，最后一帧仍在主界面。") :
                L.Text("等待关卡菜单超时，最后一帧未确认关卡标题或可操作的主界面。"));
            return false;
        }

        if (await TryOpenAsync(allowRetry: true)) return StageNavigationResult.Ok(L.Text("已确认关卡界面标题"));
        if (recoverHome is not null)
        {
            ct.ThrowIfCancellationRequested();
            await recoverHome(ct);
            ct.ThrowIfCancellationRequested();
            _log.Info(L.Text("已恢复主界面，重新进入当前推图目标的关卡菜单。"));
            if (await TryOpenAsync(allowRetry: false)) return StageNavigationResult.Ok(L.Text("已确认关卡界面标题"));
        }
        return Fail(L.Text("未识别到关卡界面标题，已停止后续关卡流程；请检查主界面是否卡顿。"));
    }

    // 归一化底栏的文字同时适用于中日文。只检查可见亮笔画，不依赖 NEW 标志、背景或流光。
    private static bool HasStageLabel(ScreenImage screen, UiAnchor nav)
    {
        if (screen.Width != 1920 || screen.Height != 1080) return false;
        var white = 0;
        for (var y = Math.Max(0, nav.CenterY - 22); y < Math.Min(screen.Height, nav.CenterY + 23); y++)
        for (var x = Math.Max(0, nav.CenterX - 58); x < Math.Min(screen.Width, nav.CenterX + 58); x++)
        {
            var i = (y * screen.Width + x) * 4;
            if (screen.Bgra[i] >= 180 && screen.Bgra[i + 1] >= 180 && screen.Bgra[i + 2] >= 180 && ++white >= 80)
                return true;
        }
        return false;
    }

    /// <summary>记录入口停止原因，让每日任务和 AP 流程沿用各自的界面与结果提醒。</summary>
    private StageNavigationResult Fail(string message)
    {
        _log.Warn(message);
        return StageNavigationResult.Fail(StageNavigationFailure.StageMenuNotRecognized, message);
    }
}
