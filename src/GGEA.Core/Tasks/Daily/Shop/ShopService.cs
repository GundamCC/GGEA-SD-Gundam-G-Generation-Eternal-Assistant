using GGEA.App.Automation;
using GGEA.App.Logging;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>
/// 商店服务：目前实现“每日任务 - 于任一商店购物”。
/// 流程：主界面 → 商店 → 按需切换到高级分类 → 购买免费培育包 → 确认购买 → 关闭结果弹窗。
/// 商品价格与按钮在固定 ROI 内同帧确认，通过后才允许点击实际命中的购买位置。
/// </summary>
public sealed class ShopService
{
    private readonly AutomationService _automation;
    private readonly DiamondSafetyChecker _diamondChecker;
    private readonly IGgeaLog _log;
    private readonly TaskNavigationActions _navigation;

    public ShopService(AutomationService automation, DiamondSafetyChecker diamondChecker, IGgeaLog log)
    {
        _automation = automation;
        _diamondChecker = diamondChecker;
        _log = log;
        _navigation = new TaskNavigationActions(automation, log);
    }

    /// <summary>
    /// 购买高级商店中的免费商品（完成每日任务“于任一商店购物”）。
    /// </summary>
    /// <param name="serial">设备序列号。</param>
    /// <param name="mainLayout">主界面布局（用于商店入口 navShop）。</param>
    /// <param name="shopLayout">商店布局（高级入口、免费商品购买、确认购买、结果关闭）。</param>
    /// <param name="freeBuyTemplatePath">免费商品“购买”按钮模板。</param>
    /// <param name="freeTextTemplatePath">完整“钻石＋免费”价格栏模板，不能使用单独文字图片。</param>
    /// <param name="confirmBuyTemplatePath">确认弹窗“购买”按钮模板。</param>
    /// <param name="resultCloseTemplatePath">结果弹窗“关闭”按钮模板。</param>
    /// <param name="diamondIconTemplatePath">钻石图标模板（安全锁第一步检测）。</param>
    /// <param name="stepDelayMs">点击后的页面切换等待时长。</param>
    /// <param name="networkSettleDelayMs">网络请求加载完成的稳定等待时长。</param>
    /// <param name="waitTimeoutMs">等待按钮出现的总超时。</param>
    /// <param name="threshold">模板匹配置信度阈值。</param>
    /// <returns>流程是否正常结束；没有可购买的免费礼包时会安全略过并返回 true。</returns>
    public async Task<bool> BuyFreePremiumItemAsync(
        string serial,
        UiLayout mainLayout,
        UiLayout shopLayout,
        string freeBuyTemplatePath,
        string freeTextTemplatePath,
        string confirmBuyTemplatePath,
        string resultCloseTemplatePath,
        string diamondIconTemplatePath,
        int stepDelayMs = 2500,
        int networkSettleDelayMs = 2500,
        int waitTimeoutMs = GameTiming.RecognitionTimeoutMs,
        double threshold = 0.85,
        CancellationToken ct = default)
        => await BuyWithOutcomeAsync(serial, mainLayout, shopLayout, freeBuyTemplatePath, freeTextTemplatePath,
            confirmBuyTemplatePath, resultCloseTemplatePath, diamondIconTemplatePath, stepDelayMs, networkSettleDelayMs,
            waitTimeoutMs, threshold, ct) == ShopOutcome.Completed;

    internal enum ShopOutcome { Completed, ConfirmationUnresolved, ReceiptUnconfirmed }

    internal async Task<ShopOutcome> BuyWithOutcomeAsync(
        string serial,
        UiLayout mainLayout,
        UiLayout shopLayout,
        string freeBuyTemplatePath,
        string freeTextTemplatePath,
        string confirmBuyTemplatePath,
        string resultCloseTemplatePath,
        string diamondIconTemplatePath,
        int stepDelayMs = 2500,
        int networkSettleDelayMs = 2500,
        int waitTimeoutMs = GameTiming.RecognitionTimeoutMs,
        double threshold = 0.85,
        CancellationToken ct = default)
    {
        var navShop = mainLayout.Require("navShop", "主界面布局缺少 navShop 锚点");
        Roi? premiumTab = shopLayout.Require("premiumTab", "商店布局缺少 premiumTab 锚点").Roi;
        var freeBuy = shopLayout.Require("freeItemBuy", "商店布局缺少 freeItemBuy 锚点");
        var freePriceRegion = shopLayout.Require("freeItemPriceRegion", "商店布局缺少 freeItemPriceRegion 锚点");
        // 通用完整关闭按钮在底部搜索，旧文字锚点不再限制模板尺寸。
        var resultClose = RecognitionRegions.Resolve(RecognitionRegion.BottomButtons, shopLayout.ScreenWidth, shopLayout.ScreenHeight);

        // 1. 从主界面进入商店
        _log.Info($"进入商店: ({navShop.CenterX}, {navShop.CenterY})");
        await _automation.TapAsync(serial, navShop.CenterX, navShop.CenterY, ct);
        await Task.Delay(stepDelayMs, ct);

        // 新版进店即展示高级商品，旧版可能需要切换分类。看到免费价格或已切换后不再点分类。
        var recognizer = new ShopFreePurchaseRecognizer(
            freeTextTemplatePath, freeBuyTemplatePath);
        bool previouslyFree = false;
        var lastObservation = "尚未取得商店画面";
        TemplateMatchResult? authorizedBuy = null;
        // 商品列表等待加载。进入购买确认后改用独立的取证上限，价格和商品不符时立即停止。
        var detectionTimeoutMs = Math.Max(0, waitTimeoutMs);
        var deadline = Environment.TickCount64 + detectionTimeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var png = await _automation.ScreenshotAsync(serial, ct);
            var observed = await Task.Run(() => recognizer.Observe(png, freePriceRegion.Roi, freeBuy.Roi, threshold, premiumTab), ct);
            ct.ThrowIfCancellationRequested();
            if (observed.Tab is { } tab)
            {
                premiumTab = null;
                lastObservation = "已点击高级分类，等待商品列表";
                _log.Info($"点击高级商店: ({tab.CenterX}, {tab.CenterY})");
                await _automation.TapAsync(serial, tab.CenterX, tab.CenterY, ct);
                await Task.Delay(stepDelayMs, ct);
                continue;
            }
            if (observed.Free) premiumTab = null;
            if (previouslyFree && observed.Button is { } match)
            {
                authorizedBuy = match;
                break;
            }
            lastObservation = !observed.Free ? "未识别到完整免费价格栏" :
                observed.Button is null ? "已识别免费价格，未找到购买按钮" : "等待复核免费价格";
            previouslyFree = observed.Free;
            await Task.Delay((int)Math.Clamp(deadline - Environment.TickCount64, 0, previouslyFree ? GameTiming.ConfirmationIntervalMs : GameTiming.RecognitionIntervalMs), ct);
        }
        if (authorizedBuy is null)
        {
            // 免费礼包可能已经领取或当前没有上架；只要安全返回主界面，任务流程就算正常结束。
            _log.Info($"等待免费培育包的价格与购买按钮超时（{detectionTimeoutMs} ms），{lastObservation}，安全略过并继续后续任务");
            await ReturnToMainAsync(serial, mainLayout, networkSettleDelayMs, ct);
            return ShopOutcome.Completed;
        }

        await _automation.TapAsync(serial, authorizedBuy.CenterX, authorizedBuy.CenterY, ct);
        _log.Info($"已确认钻石价格为免费，点击购买: ({authorizedBuy.CenterX},{authorizedBuy.CenterY})");
        await Task.Delay(networkSettleDelayMs, ct);

        // 免费价格与最终授权分开核对。商品、价格有变化或存在风险时立即否决，后续免费帧不能覆盖。
        var finalRecognizer = new ShopConfirmationRecognizer(_diamondChecker);
        bool priceVerified = false;
        const int maxConfirmationFrames = 6;
        for (var frame = 0; frame < maxConfirmationFrames; frame++)
        {
            byte[]? png = null;
            var captureStarted = Environment.TickCount64;
            var captureFinished = captureStarted;
            PurchaseEvidence evidence;
            try
            {
                png = await _automation.ScreenshotAsync(serial, ct, retryOnFailure: false);
                captureFinished = Environment.TickCount64;
                evidence = await Task.Run(() => finalRecognizer.Evaluate(png, captureStarted,
                    shopLayout, confirmBuyTemplatePath, diamondIconTemplatePath, priceOnly: !priceVerified), ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (ConnectionErrorException) { throw; }
            catch (Exception ex)
            {
                if (png is null) captureFinished = Environment.TickCount64;
                evidence = new(PurchaseSafety.Unknown, $"最终确认截图失败（{ex.GetType().Name}）", null, captureStarted);
            }
            ct.ThrowIfCancellationRequested();
            _log.Info($"商店最终确认取证 {frame + 1}/{maxConfirmationFrames}：截图及解码 {captureFinished - captureStarted}ms，购买安全识别及调度 {Environment.TickCount64 - captureFinished}ms，有效期 {PurchaseEvidence.LifetimeMs}ms");
            if (!priceVerified && evidence.Safety == PurchaseSafety.SafeFree &&
                Environment.TickCount64 - captureStarted <= PurchaseEvidence.LifetimeMs)
            {
                if (frame == maxConfirmationFrames - 1)
                {
                    SaveRejectedEvidence(png, evidence with { Safety = PurchaseSafety.Unknown, Reason = "取证已达上限，仅确认价格，尚未取得购买授权" });
                    return ShopOutcome.ConfirmationUnresolved;
                }
                priceVerified = true;
                await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
                continue;
            }
            if (!evidence.CanConfirm(Environment.TickCount64))
            {
                if ((evidence.Expired || evidence.Safety == PurchaseSafety.SafeFree || evidence.WaitingForButton) &&
                    frame < maxConfirmationFrames - 1)
                {
                    priceVerified = evidence.WaitingForButton && Environment.TickCount64 - captureStarted <= PurchaseEvidence.LifetimeMs;
                    await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
                    _log.Info("商店最终确认尚未就绪，重新读取价格与按钮。");
                    continue;
                }
                SaveRejectedEvidence(png, evidence with
                {
                    Reason = evidence.Safety == PurchaseSafety.SafeFree ? "最终确认截图证据过期" : evidence.Reason,
                    Safety = evidence.Safety == PurchaseSafety.SafeFree ? PurchaseSafety.Unknown : evidence.Safety,
                });
                // 停在当前页面，不再盲点导航坐标；弹窗变化后导航位置也可能成为购买按钮。
                return ShopOutcome.ConfirmationUnresolved;
            }
            var button = evidence.Button!;
            if (!await _automation.TryTapBeforeAsync(serial, button.CenterX, button.CenterY,
                evidence.CaptureStarted + PurchaseEvidence.LifetimeMs, ct))
            {
                SaveRejectedEvidence(png, new(PurchaseSafety.Unknown, "输入前免费证据已过期，未发送购买", null, captureStarted));
                return ShopOutcome.ConfirmationUnresolved;
            }
            _log.Info($"已按 SafeFree 证据点击确认购买: ({button.CenterX},{button.CenterY})");
            break;
        }
        await Task.Delay(networkSettleDelayMs, ct);

        // 旧确认框上的「取消」与结果「关闭」外框很相似，必须先排除旧框，再匹配关闭字形。
        var close = new DialogCloseRecognizer();
        var dialog = shopLayout.Require("confirmDialog", "商店布局缺少购买弹窗标题");
        var titlePath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(confirmBuyTemplatePath))!, dialog.Template!);
        var titleOptions = new WaitOptions { Roi = dialog.Roi, Threshold = .95, AllowGlobalContinuation = false };
        var receipt = await StableObservation.FirstAsync(async () =>
        {
            var screen = await _automation.CaptureScreenAsync(serial, ct);
            if (await _automation.MatchImageAsync(screen, titlePath, titleOptions, ct) is not null) return null;
            return close.Match(screen, resultCloseTemplatePath, resultClose, Math.Max(.90, threshold), ct);
        }, GameTiming.ReceiptWindow(waitTimeoutMs), ct);
        if (receipt is null)
        {
            _log.Warn("已提交购买，未确认结果弹窗，不再发送购买。");
            return ShopOutcome.ReceiptUnconfirmed;
        }
        await _automation.TapAsync(serial, receipt.CenterX, receipt.CenterY, ct);
        _log.Info($"已点击结果弹窗关闭按钮: ({receipt.CenterX},{receipt.CenterY})");

        // 等待关闭结果弹窗后的页面加载完成，再返回主界面。
        await Task.Delay(networkSettleDelayMs, ct);
        await ReturnToMainAsync(serial, mainLayout, networkSettleDelayMs, ct);

        _log.Info("商店购物完成，已返回主界面");
        return ShopOutcome.Completed;
    }

    /// <summary>在同一新帧确认购买标题与取消按钮，仅取消一次并等待弹窗消失。</summary>
    internal async Task<bool> TryDismissPurchaseAsync(string serial, UiLayout layout, CancellationToken ct)
    {
        var title = layout.Require("confirmDialog", "商店布局缺少购买弹窗标题");
        var titlePath = GGEA.App.Config.ConfigService.ResolvePath("resources/templates/shop/confirmDialog.png");
        var cancelPath = GGEA.App.Config.ConfigService.ResolvePath("resources/templates/common/button_cancel.png");
        var titleWait = new WaitOptions { Roi = title.Roi, Threshold = .95, AllowGlobalContinuation = false };
        var cancelWait = titleWait with { Roi = new Roi(380, 900, 570, 180) };
        var cancel = await StableObservation.FirstAsync(async () =>
        {
            var frame = await _automation.CaptureScreenAsync(serial, ct);
            return await _automation.MatchImageAsync(frame, titlePath, titleWait, ct) is null ? null :
                await _automation.MatchImageAsync(frame, cancelPath, cancelWait, ct);
        }, GameTiming.MinimumRecognitionWindowMs, ct);
        if (cancel is null) return false;
        await _automation.TapAsync(serial, cancel.CenterX, cancel.CenterY, ct);
        return await _automation.WaitImageDisappearAsync(serial, titlePath,
            titleWait with { TimeoutMs = GameTiming.RecognitionTimeoutMs }, ct);
    }

    /// <summary>保留本次被拒绝的原始截图和原因；保存失败也绝不恢复点击。</summary>
    private void SaveRejectedEvidence(byte[]? png, PurchaseEvidence evidence)
    {
        // 证据不足只撤销本次购买，后续任务由调用方决定；不能在此误报整条流程失败。
        _log.Warn($"商店最终确认已停止：{evidence.Safety}，{evidence.Reason}；未执行购买");
        try
        {
            // 证据与普通日志放在同一程序目录下，避免反馈时遗漏用户数据目录中的截图。
            var directory = Path.Combine(GGEA.App.Config.ConfigService.UserDirectory, "logs", "shop");
            Directory.CreateDirectory(directory);
            var prefix = Path.Combine(directory, $"{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}");
            if (png is not null) File.WriteAllBytes(prefix + ".png", png);
            File.WriteAllText(prefix + ".txt", $"{evidence.Safety}: {evidence.Reason}\n截图存在: {png is not null}");
            _log.Warn($"最终确认诊断已保存: {prefix}");
        }
        catch (Exception ex)
        {
            _log.Warn($"最终确认诊断保存失败（{ex.GetType().Name}），购买保持停止");
        }
    }

    /// <summary>点击主界面导航按钮并等待页面加载稳定。</summary>
    private async Task ReturnToMainAsync(
        string serial,
        UiLayout mainLayout,
        int networkSettleDelayMs,
        CancellationToken ct)
    {
        var navHome = mainLayout.Require("navHome", "主界面布局缺少 navHome 锚点");
        await _navigation.TapHomeAsync(serial, navHome, ct);
        await Task.Delay(networkSettleDelayMs, ct);
    }
}
