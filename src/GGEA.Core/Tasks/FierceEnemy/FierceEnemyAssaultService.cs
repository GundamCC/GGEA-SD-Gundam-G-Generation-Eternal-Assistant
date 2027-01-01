using GGEA.App.Localization;
using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Logging;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>事件导航结果；成功仅表示已点击左侧活动，不代表已进入战斗。</summary>
public sealed record FierceEnemyAssaultResult(bool Success, string Message);

/// <summary>确认关卡、事件标题后识别左侧活动；任何证据缺失都禁止后续点击。</summary>
public sealed class FierceEnemyAssaultService
{
    public const string TitleTemplate = "resources/templates/stage/event/title_event.png";
    public const string EntryTemplate = "resources/templates/stage/event/fierce_enemy_assault/fierce_enemy_assault.png";
    private readonly AutomationService _automation;
    private readonly IGgeaLog _log;
    private readonly int _timeoutMs;
    private readonly int _pollIntervalMs;
    private readonly string _titlePath;
    private readonly string _entryPath;
    private FierceEnemyAssaultRecognizer? _recognizer;
    internal Func<CancellationToken, Task>? RecoverMenuHome { get; init; }

    /// <summary>素材和等待预算可替换，便于验证超时与缺失资源的安全边界。</summary>
    public FierceEnemyAssaultService(AutomationService automation, IGgeaLog log,
        int timeoutMs = GameTiming.RecognitionTimeoutMs, int pollIntervalMs = GameTiming.RecognitionIntervalMs, string? titlePath = null, string? entryPath = null)
    {
        _automation = automation;
        _log = log;
        _timeoutMs = timeoutMs;
        _pollIntervalMs = pollIntervalMs;
        _titlePath = titlePath ?? ConfigService.ResolvePath(TitleTemplate);
        _entryPath = entryPath ?? ConfigService.ResolvePath(EntryTemplate);
    }

    /// <summary>导航前解码所有素材；大 Logo 只按左侧活动缩略图尺寸缩放，不搜索右侧海报。</summary>
    public void Validate()
    {
        ImageCodec.DecodePng(File.ReadAllBytes(_titlePath));
        _recognizer ??= new FierceEnemyAssaultRecognizer(_entryPath);
    }

    /// <summary>从已确认的主界面进入关卡，再按用户指定坐标打开事件。</summary>
    public async Task<FierceEnemyAssaultResult> OpenFromHomeAsync(string serial, UiLayout mainLayout,
        int settleDelayMs = GameTiming.RecognitionIntervalMs, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Validate();
        var menu = await new StageMenuEntryService(_automation, _log, timeoutMs: _timeoutMs,
            pollIntervalMs: _pollIntervalMs).OpenFromHomeAsync(serial, mainLayout, settleDelayMs, ct, RecoverMenuHome);
        if (!menu.Success) return new(false, menu.Message);
        await OpenEventListAsync(_automation, serial, ct);
        return await SelectFromEventAsync(serial, ct);
    }

    /// <summary>入场时确认事件标题，保留命中帧用于首次定位，避免漏掉仅短暂清晰的普通卡。</summary>
    public async Task<FierceEnemyAssaultResult> SelectFromEventAsync(string serial, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Validate();
        var options = new WaitOptions { Region = RecognitionRegion.PageTitle, Threshold = .85,
            TimeoutMs = _timeoutMs, PollIntervalMs = _pollIntervalMs, AllowGlobalContinuation = false };
        ScreenImage? first = null;
        if (!await WaitEventListAsync(_automation, serial, _titlePath, options, ct, (frame, token) =>
        {
            first = frame;
            return _automation.MatchImageAsync(frame, _titlePath, options, token);
        }))
            return Fail(L.Text("未识别到事件标题，已停止强敌来袭导航。"));
        if (!await SelectEventBannerAsync(_automation, serial, _titlePath, options,
            (screen, token) => Task.Run(() => _recognizer!.Match(screen, token), token), ct, first))
            return Fail(L.Text("事件左栏未确认带英文副标题的普通「强敌来袭」，已停止，未点击。"));
        return new(true, L.Text("已确认事件界面，并点击左侧强敌来袭活动。"));
    }

    internal static async Task<bool> SelectEventBannerAsync(AutomationService automation, string serial,
        string title, WaitOptions options, Func<ScreenImage,CancellationToken,Task<TemplateMatchResult?>> recognize,
        CancellationToken ct, ScreenImage? confirmedList = null)
    {
        // 普通卡在确认入场后直接按独有副标题和完整字形定位，首次未命中就换新帧。限时活动沿用原检查。
        var entered = confirmedList is not null;
        var entry = await StableObservation.FirstAsync(async () =>
        {
            var frame = confirmedList ?? await automation.CaptureScreenAsync(serial, ct);
            confirmedList = null;
            if (!entered && await automation.MatchImageAsync(frame, title, options, ct) is null) return null;
            return await recognize(frame, ct);
        }, options.TimeoutMs, ct);
        if (entry is null) return false;
        await automation.TapAsync(serial, entry.CenterX, entry.CenterY, ct);
        automation.Log.Info($"已点击事件列表活动：({entry.CenterX},{entry.CenterY})，置信度 {entry.Confidence:P1}");
        return true;
    }

    internal static Task OpenEventListAsync(AutomationService automation, string serial, CancellationToken ct)
        => automation.TapAsync(serial, 1165, 400, ct);

    internal static async Task<bool> WaitEventListAsync(AutomationService automation, string serial,
        string title, WaitOptions options, CancellationToken ct,
        Func<ScreenImage, CancellationToken, Task<TemplateMatchResult?>>? matchTitle = null)
    {
        if (await automation.WaitForImageAsync(serial, title, options, ct, matchTitle) is not null) return true;
        await automation.HandleTapToNextAsync(serial, ct);
        return await automation.WaitForImageAsync(serial, title, options, ct, matchTitle) is not null;
    }

    /// <summary>预期识别失败保留画面，由界面显示停止范围。</summary>
    private FierceEnemyAssaultResult Fail(string message)
    {
        _log.Warn(message);
        return new(false, message);
    }
}
