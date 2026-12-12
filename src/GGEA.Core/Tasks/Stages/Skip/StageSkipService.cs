using GGEA.App.Automation;
using GGEA.App.Logging;
using GGEA.App.Localization;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>
/// 独立略过服务：负责“略过 → 执行 → SKIP RESULT → OK → 处理升级 → 确认次数上限暗态”。
/// 不依赖具体业务场景，后续奖励、活动等位置都可以复用。
/// </summary>
public sealed partial class StageSkipService
{
    private readonly AutomationService _automation;
    private readonly IGgeaLog _log;
    private readonly StageSkipOptions _options;
    private readonly RecognitionEvidence? _evidence;
    private readonly ApStopSignal? _apStopSignal;
    private readonly SkipExecutionDialogRecognizer? _executionDialog;
    // 同一服务会连续略过多个关卡；模板按需解码一次，正常返回时不加载升级素材。
    private readonly Dictionary<string, TemplateImages> _postSkipTemplates = new();

    public StageSkipService(
        AutomationService automation,
        IGgeaLog log,
        StageSkipOptions? options = null,
        RecognitionEvidence? evidence = null, ApStopSignal? apStopSignal = null)
    {
        _automation = automation;
        _log = log;
        _options = options ?? new StageSkipOptions();
        _evidence = evidence;
        _apStopSignal = apStopSignal;
        _executionDialog = _options.RecoverUnchangedExecutionDialog ? new SkipExecutionDialogRecognizer(_options.EventQuantityLayout) : null;
    }

    /// <summary>只有完整配置回复 AP 标题与按钮时才允许识别，通用关闭按钮不能提供业务证据。</summary>
    private bool DetectApRecovery => !string.IsNullOrWhiteSpace(_options.ApRecoveryPromptTemplatePath) &&
        !string.IsNullOrWhiteSpace(_options.ApRecoveryCloseTemplatePath);

    /// <summary>
    /// 判断“略过”按钮当前是否可用。
    /// 在略过按钮区域识别“次数上限”暗态模板：识别到表示今日次数已用尽，不可略过。
    /// </summary>
    public async Task<bool> IsSkipEnabledAsync(
        string serial,
        UiLayout stageLayout,
        CancellationToken ct = default)
    {
        return await IsSkipEnabledAsync(serial, stageLayout, null, ct);
    }

    private async Task<bool> IsSkipEnabledAsync(string serial, UiLayout stageLayout, ScreenImage? stage, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.SkipCountLimitTemplatePath))
        {
            return true;
        }

        var countLimit = stageLayout.Require("skipCountLimit", "关卡布局缺少 skipCountLimit 锚点");
        var wait = new WaitOptions
        {
            Threshold = _options.SkipCountLimitThreshold,
            Roi = countLimit.Roi,
        };
        var match = stage is null
            ? await _automation.FindImageAsync(serial, _options.SkipCountLimitTemplatePath, wait, ct)
            : await _automation.MatchImageAsync(stage, _options.SkipCountLimitTemplatePath, wait, ct);
        if (match is not null)
        {
            _log.Warn("略过不可用：识别到次数上限暗态");
            return false;
        }

        return true;
    }

    /// <summary>对当前选中的 HARD 关卡执行一次完整略过。</summary>
    public Task<StageSkipResult> SkipCurrentAsync(
        string serial,
        UiLayout stageLayout,
        CancellationToken ct = default, Func<CancellationToken, Task>? configureQuantity = null,
        Func<CancellationToken, Task<bool>>? checkAvailability = null)
        => SkipCurrentCoreAsync(serial, stageLayout, ct, configureQuantity, checkAvailability);

    internal Task<StageSkipResult> SkipCurrentAsync(string serial, UiLayout stageLayout, CancellationToken ct,
        Func<CancellationToken, Task> configureQuantity, Func<CancellationToken, Task<bool>> checkAvailability,
        Func<ScreenImage, CancellationToken, bool>? beforeExecute)
        => SkipCurrentCoreAsync(serial, stageLayout, ct, configureQuantity, checkAvailability, beforeExecute: beforeExecute);

    /// <summary>强敌及逐项强化使用游戏预选值。确认弹窗与超时取消是两个独立权限。</summary>
    internal Task<StageSkipResult> SkipPresetAsync(string serial, UiLayout stageLayout, CancellationToken ct)
        => SkipCurrentCoreAsync(serial, stageLayout, ct, verifyPreset: true);

    private async Task<StageSkipResult> SkipCurrentCoreAsync(string serial, UiLayout stageLayout, CancellationToken ct,
        Func<CancellationToken, Task>? configureQuantity = null, Func<CancellationToken, Task<bool>>? checkAvailability = null,
        ScreenImage? dailyStage = null, Func<ScreenImage, CancellationToken, bool>? beforeExecute = null, bool verifyPreset = false)
    {
        // 先报告当前关卡的不可用状态；素材校验仍在所有消费动作之前完成。
        if (!(checkAvailability is null ? await IsSkipEnabledAsync(serial, stageLayout, dailyStage, ct) : await checkAvailability(ct)))
        {
            return StageSkipResult.Fail("略过不可用（次数上限）", isUnavailable: true);
        }

        // 没有结果识别素材时，长睡眠不能替代成功证据；在消费动作之前拒绝旧兼容路径。
        if (string.IsNullOrWhiteSpace(_options.SkipResultTemplatePath) &&
            (verifyPreset || dailyStage is not null || _options.SkipResultTimeoutMs > 5000 && !DetectApRecovery))
            return StageSkipResult.Fail("未配置略过结果识别素材，不能用固定等待确认执行结果。");

        var stageSkip = stageLayout.Require("stageSkip", "关卡布局缺少 stageSkip 锚点");
        var execute = stageLayout.Require("skipDialogExecute", "关卡布局缺少 skipDialogExecute 锚点");

        _log.Info($"点击略过: ({stageSkip.CenterX},{stageSkip.CenterY})");
        await _automation.TapAsync(serial, stageSkip.CenterX, stageSkip.CenterY, ct);
        if (!verifyPreset) await GameTiming.DelayIfPositiveAsync(_options.SkipDialogWaitMs, ct);

        if (configureQuantity is not null) await configureQuantity(ct);

        // 原确认页是本次消费的身份依据；同帧识别执行和取消控件，不能仅凭固定等待盲点。
        SkipExecutionDialog? originalDialog = null;
        var reader = _executionDialog ?? (verifyPreset || dailyStage is not null ? new SkipExecutionDialogRecognizer() : null);
        // 旧关卡在中间行，完整高度的弹窗在底部；执行和取消必须属于同一行，不跨布局拼接。
        var bottomReader = verifyPreset ? new SkipExecutionDialogRecognizer(eventLayout: true) : null;
        async Task<SkipExecutionDialog?> ObserveDialogAsync()
        {
            var screen = await _automation.CaptureScreenAsync(serial, ct);
            return await Task.Run(() => reader?.Recognize(screen, ct) ?? bottomReader?.Recognize(screen, ct), ct);
        }
        if (reader is not null)
        {
            var dialogDeadline = _automation.ActiveTickCount + _options.ExecutionDialogTimeoutMs;
            while (_automation.ActiveTickCount < dialogDeadline)
            {
                var observed = await ObserveDialogAsync();
                if (observed is not null && (beforeExecute?.Invoke(observed.Screen, ct) ?? true))
                {
                    originalDialog = observed;
                    break;
                }
                await DelayWithinBudgetAsync(dialogDeadline, GameTiming.ConfirmationIntervalMs, ct);
            }
            if (originalDialog is null)
                return StageSkipResult.Fail(verifyPreset
                    ? L.Text("未确认略过弹窗的执行和取消按钮，未发送执行。")
                    : L.Text("未确认略过执行弹窗及 AP/次数，未发送执行，请检查当前画面。"));
        }
        if (dailyStage is not null && originalDialog is not null)
        {
            var budget = new StageSkipBudget(_automation.GlobalScreens.TextOcr, _automation.Resources);
            var preview = budget.ProjectedAp(originalDialog.Screen, ct);
            // 这里只比较游戏显示的结余和关卡单价。普通批次沿用预选，不识别次数或推算余额。
            if (preview is not > 0 || budget.Cost(dailyStage, ct) is int cost && preview < cost)
            {
                var before = budget.ReadStage(dailyStage, true, ct);
                if (before is not null && (preview is not null ||
                    budget.Selected(originalDialog.Screen, ct) is int preset && before.Ap < (long)preset * before.Cost))
                    return await ExecuteBudgetedDialogAsync(serial, stageLayout, budget, before, before.Ap / before.Cost,
                        true, ct, null, originalDialog, daily: true);
            }
        }
        if (beforeExecute is not null && originalDialog is null)
            return StageSkipResult.Fail(L.Text("未确认略过数量和执行弹窗。"));
        var executeX = originalDialog?.Execute.CenterX ?? execute.CenterX;
        var executeY = originalDialog?.Execute.CenterY ?? execute.CenterY;
        _log.Info($"点击执行: ({executeX},{executeY})");
        await _automation.TapAsync(serial, executeX, executeY, ct);

        var result = await CompleteExecutedSkipCoreAsync(serial, stageLayout, _executionDialog is null || verifyPreset ? null : originalDialog, ct,
            keepDialogOnShortage: dailyStage is not null || verifyPreset, daily: dailyStage is not null);
        if (result.IsApInsufficient && verifyPreset)
        {
            // 回复 AP 关闭后可能已经退出略过。只在新帧中找取消，不能沿用标准关卡的固定位置。
            var pending = await StableObservation.FirstAsync(ObserveDialogAsync, _options.ExecutionDialogTimeoutMs, ct);
            if (pending is not null)
                await _automation.TapAsync(serial, pending.Cancel.CenterX, pending.Cancel.CenterY, ct);
            return result;
        }
        if (!result.IsApInsufficient || dailyStage is null) return result;

        // 预览不可读时，游戏的回复 AP 弹窗仍可作为不足证据。其下方就是原略过窗口。
        var fallback = new StageSkipBudget(_automation.GlobalScreens.TextOcr, _automation.Resources);
        var stage = fallback.ReadStage(dailyStage, true, ct, trace: _log.Warn);
        if (stage is null)
            return await FailBudgetReadAsync(serial, L.Text("无法确认关卡体力、单次消耗或可用次数。"), true, ct);
        return await ExecuteBudgetedDialogAsync(serial, stageLayout, fallback, stage, stage.Ap / stage.Cost, true, ct, null, daily: true, rejected: true);
    }

    /// <summary>动作前使用当前新帧复核原选择；取消令牌与公共截图失败原样传播，不复用超时截图点击。</summary>
    private async Task<SkipExecutionDialog?> ConfirmExecutionDialogAsync(string serial, SkipExecutionDialog original, CancellationToken ct)
    {
        var screen = await _automation.CaptureScreenAsync(serial, ct);
        var current = await Task.Run(() => _executionDialog!.Recognize(screen, ct), ct);
        if (current is null || !_executionDialog!.IsSameSelection(original, current, ct)) return null;
        return current;
    }

    /// <summary>轮询睡眠只消费剩余预算，避免短超时被完整轮询间隔拖长；用户取消正常传播。</summary>
    private async Task DelayWithinBudgetAsync(long deadline, int intervalMs, CancellationToken ct)
    {
        var wakeAt = Math.Min(deadline, _automation.ActiveTickCount + Math.Max(0, intervalMs));
        ct.ThrowIfCancellationRequested();
        // 定时器可能略早唤醒；按单调时钟补足同一采样间隔，不能在截止前额外截取一帧。
        while (wakeAt - _automation.ActiveTickCount is var remaining && remaining > 0)
            await Task.Delay((int)Math.Min(int.MaxValue, remaining), ct);
        ct.ThrowIfCancellationRequested();
    }
}
