using GGEA.App.Automation;
using GGEA.App.Localization;
using GGEA.App.Logging;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>
/// 礼物服务：收取礼物箱中的全部礼物。
/// 流程：主界面 → 礼物 → 全部领取 → 确认、可选的获得演出及领取结果 → 关闭礼物页。
/// </summary>
public sealed class GiftService
{
    private readonly AutomationService _automation;
    private readonly IGgeaLog _log;
    private readonly TaskNavigationActions _navigation;

    public GiftService(AutomationService automation, IGgeaLog log)
    {
        _automation = automation;
        _log = log;
        _navigation = new TaskNavigationActions(automation, log);
    }

    /// <summary>
    /// 收取礼物箱中的全部礼物。
    /// </summary>
    /// <param name="serial">设备序列号。</param>
    /// <param name="mainLayout">主界面布局（用于礼物入口 navGift）。</param>
    /// <param name="giftLayout">礼物页布局（全部领取、结果 OK、关闭）。</param>
    /// <param name="collectAllTemplatePath">“全部领取”按钮模板。</param>
    /// <param name="collectAllDisabledTemplatePath">“全部领取”灰色禁用状态模板（礼物已领完）。</param>
    /// <param name="okTemplatePath">领取结果弹窗 OK 模板。</param>
    /// <param name="closeTemplatePath">礼物页关闭按钮模板。</param>
    /// <param name="networkSettleDelayMs">网络请求加载完成的稳定等待时长。</param>
    /// <returns>是否完成收取。</returns>
    public async Task<bool> CollectGiftsAsync(
        string serial,
        UiLayout mainLayout,
        UiLayout giftLayout,
        string collectAllTemplatePath,
        string collectAllDisabledTemplatePath,
        string okTemplatePath,
        string closeTemplatePath,
        int stepDelayMs = 2500,
        int networkSettleDelayMs = 2500,
        int waitTimeoutMs = GameTiming.RecognitionTimeoutMs,
        double threshold = 0.85,
        CancellationToken ct = default)
    {
        var navGift = mainLayout.Require("navGift", "主界面布局缺少 navGift 锚点");
        // 全宽底部搜索不能沿用窄文字锚点的 .85：真实关卡页灰色背景可产生 .857 的假暗态。
        // 与其它完整底部按钮共用既有门槛。
        threshold = Math.Min(threshold, RecognitionRegions.MaximumButtonThreshold);
        var stateThreshold = RecognitionRegions.BottomButtonThreshold;
        // 结果 OK 保留调用方阈值（默认 .85）：真实按钮约 .893，不能沿用状态按钮的 .90。
        // 三种完整按钮都在底部搜索；布局的旧文字锚点不再限制模板尺寸。
        var bottom = RecognitionRegions.Resolve(RecognitionRegion.BottomButtons, giftLayout.ScreenWidth, giftLayout.ScreenHeight);

        // 1. 从主界面进入礼物页
        _log.Info($"进入礼物页: ({navGift.CenterX}, {navGift.CenterY})");
        await _automation.TapAsync(serial, navGift.CenterX, navGift.CenterY, ct);
        await Task.Delay(stepDelayMs, ct);

        // 2. 判断礼物状态：
        //    亮色“全部领取”= 有礼物可领；灰色“全部领取”= 已领完，直接进入关闭
        var checkWait = new WaitOptions
        {
            PollIntervalMs = GameTiming.RecognitionIntervalMs,
            Threshold = stateThreshold,
            Roi = bottom,
        };
        var deadline = Environment.TickCount64 + waitTimeoutMs;
        var claimed = false;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();

            var enabled = await _automation.FindImageAsync(serial, collectAllTemplatePath, checkWait, ct);
            if (enabled is not null)
            {
                await _automation.TapAsync(serial, enabled.CenterX, enabled.CenterY, ct);
                _log.Info($"已点击全部领取: ({enabled.CenterX},{enabled.CenterY})");
                await Task.Delay(networkSettleDelayMs, ct);

                // 3. 首次确认之后可能播放获得机体演出，再出现居中的领取结果。
                if (!await FinishClaimAsync(serial, okTemplatePath, closeTemplatePath, bottom, threshold,
                        waitTimeoutMs, networkSettleDelayMs, ct)) return false;
                claimed = true;
                break;
            }

            var disabled = await _automation.FindImageAsync(serial, collectAllDisabledTemplatePath, checkWait, ct);
            if (disabled is not null)
            {
                _log.Info("礼物已领取完毕（全部领取为灰色），跳过领取");
                if (!await _navigation.ClickWhenAppearsAsync(
                        serial, closeTemplatePath, bottom, "礼物页关闭按钮", waitTimeoutMs, stateThreshold, ct))
                    return false;
                claimed = true;
                break;
            }

            await Task.Delay(checkWait.PollIntervalMs, ct);
        }

        if (!claimed)
        {
            _log.Warn("未能确认礼物页状态（全部领取按钮未出现），流程中断");
            return false;
        }

        await Task.Delay(networkSettleDelayMs, ct);
        _log.Info("收取礼物完成");
        return true;
    }

    /// <summary>每次操作后重新取图。初次确认、演出和结果只能各延长一次等待，残留帧不能重发领取或确认。</summary>
    private async Task<bool> FinishClaimAsync(string serial, string okPath, string closePath, Roi bottom,
        double threshold, int timeoutMs, int settleMs, CancellationToken ct)
    {
        var result = new GiftResultDialogRecognizer();
        // 第一次确认可能居中或靠右。两侧的演出高光会超过旧 OK 模板阈值，不参与搜索。
        var okWait = new WaitOptions { Roi = new Roi(670, bottom.Y, 940, bottom.Height), Threshold = threshold };
        var closeWait = new WaitOptions { Roi = bottom, Threshold = RecognitionRegions.BottomButtonThreshold };
        var deadline = _automation.ActiveTickCount + timeoutMs;
        var firstOkSent = false;
        var animationSent = false;
        var resultVisible = false;
        do
        {
            var screen = await _automation.CaptureScreenAsync(serial, ct);
            var receipt = await Task.Run(() => result.Observe(screen, okPath, ct), ct);
            resultVisible = receipt is not null;
            if (receipt?.Button is { } ok)
            {
                await _automation.TapAsync(serial, ok.CenterX, ok.CenterY, ct);
                _log.Info(L.Text("已确认礼物领取结果，点击 OK 后重新检查礼物页。"));
                firstOkSent = true;
                await GameTiming.DelayIfPositiveAsync(settleMs, ct);
                deadline = _automation.ActiveTickCount + timeoutMs;
                continue;
            }
            if (!resultVisible)
            {
                // 演出可以先于首次确认出现。处理继续提示后直接等专属结果，不能再匹配通用 OK。
                // 必须保留点击后的第一张截图，领取结果的按钮可能只在这一帧完整可见。
                if (!animationSent && await Task.Run(() => _automation.TapToNext.RecognizeFullText(screen, ct), ct) is { } prompt)
                {
                    if (await _automation.GlobalScreens.SendTapToNextAsync(serial, prompt, ct) == GlobalScreenResult.ActionSent)
                    {
                        animationSent = true;
                        deadline = _automation.ActiveTickCount + timeoutMs;
                        continue;
                    }
                }
                else if (!firstOkSent && !animationSent &&
                         await _automation.MatchImageAsync(screen, okPath, okWait, ct) is { } first)
                {
                    await _automation.TapAsync(serial, first.CenterX, first.CenterY, ct);
                    _log.Info($"已点击领取结果 OK 按钮: ({first.CenterX},{first.CenterY})");
                    firstOkSent = true;
                    await GameTiming.DelayIfPositiveAsync(settleMs, ct);
                    deadline = _automation.ActiveTickCount + timeoutMs;
                    continue;
                }
                else if (firstOkSent && await _automation.MatchImageAsync(screen, closePath, closeWait, ct) is { } close)
                {
                    await _automation.TapAsync(serial, close.CenterX, close.CenterY, ct);
                    _log.Info($"已点击礼物页关闭按钮: ({close.CenterX},{close.CenterY})");
                    return true;
                }
            }
            if (!await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct,
                    _automation.ActiveTickCount)) break;
        } while (true);
        _log.Warn(resultVisible
            ? L.Text("领取礼物后等待超时，最后仍停留在领取结果弹窗，已停止本次领取。")
            : L.Text("领取礼物后等待超时，最后未能确认礼物页关闭按钮，已停止本次领取。"));
        return false;
    }
}
