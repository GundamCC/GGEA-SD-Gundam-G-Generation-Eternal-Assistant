using GGEA.App.Vision;
using GGEA.App.Automation;
using GGEA.App.Localization;

namespace GGEA.App.Tasks;

/// <summary>已识别调度资金委托后，按确认窗口的交付按钮亮态决定是否提交。</summary>
internal sealed class FundingRequest
{
    private const string Root = "resources/templates/base/character_requests/";
    private readonly TemplateImages _confirmation = new(Root + "title_confirm_delivery.png");
    private readonly TemplateImages _submit = new(Root + "button_submit_delivery.png");
    private readonly TemplateMatcher _matcher = new();

    internal async Task CancelAsync(AutomationService automation, string serial, CancellationToken ct)
    {
        var cancel = new TemplateImages(Root + "button_cancel_delivery.png");
        var button = await StableObservation.WaitAsync(async () =>
        {
            var frame = await automation.CaptureScreenAsync(serial, ct);
            return ReadConfirmation(frame, ct) is null ? null : cancel.Match(_matcher, frame, RecognitionRegions.MaximumButtonThreshold, new(550, 765, 390, 175), ct);
        }, (a, b) => a.Region == b.Region, GameTiming.RecognitionTimeoutMs, ct)
            ?? throw new InvalidOperationException(L.Text("未能确认交付窗口的取消按钮。"));
        await automation.TapAsync(serial, button.CenterX, button.CenterY, ct);
    }

    internal sealed record Confirmation(Roi Button);

    internal Confirmation? ReadConfirmation(ScreenImage frame, CancellationToken ct)
    {
        if (_confirmation.Match(_matcher, frame, .90, new(857, 201, 207, 75), ct) is null) return null;
        var button = _submit.Match(_matcher, frame, RecognitionRegions.MaximumButtonThreshold, new(1086, 806, 130, 88), ct);
        return button is not null && StageEntryButtonRecognizer.HasEnabledBlueFill(frame, button)
            ? new(button.Region) : null;
    }
}
