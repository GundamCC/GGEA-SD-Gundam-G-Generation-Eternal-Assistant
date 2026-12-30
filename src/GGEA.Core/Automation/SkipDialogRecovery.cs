using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.App.Automation;

/// <summary>一次主动恢复中的关卡略过确认窗口。只给出取消位置，旧帧仍遮挡下方导航。</summary>
internal sealed class SkipDialogRecovery
{
    private readonly SkipExecutionDialogRecognizer _dialog = new();
    internal bool CancelSent { get; private set; }
    internal sealed record Observation(TemplateMatchResult? Cancel);

    internal Observation? Observe(ScreenImage screen, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // 「执行」「取消」也用于其他业务。必须同时看到标准次数控件和 AP 下降箭头才允许取消。
        if (screen.Width != 1920 || screen.Height != 1080 ||
            !SkipExecutionDialogRecognizer.HasQuantityControls(screen)) return null;
        if (CancelSent || SkipExecutionDialogRecognizer.ProjectedApStart(screen) is null ||
            !File.Exists(ConfigService.ResolvePath("resources/templates/dialog/execute.png")) ||
            !File.Exists(ConfigService.ResolvePath("resources/templates/dialog/cancel.png")) ||
            _dialog.Recognize(screen, ct) is not { } dialog) return new(Cancel: null);
        CancelSent = true;
        return new(dialog.Cancel);
    }
}
