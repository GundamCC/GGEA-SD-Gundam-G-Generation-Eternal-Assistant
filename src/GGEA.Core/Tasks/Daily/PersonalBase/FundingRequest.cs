using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>已识别调度资金委托后，按确认窗口的交付按钮亮态决定是否提交。</summary>
internal sealed class FundingRequest
{
    private const string Root = "resources/templates/base/character_requests/";
    private readonly TemplateImages _confirmation = new(Root + "title_confirm_delivery.png");
    private readonly TemplateImages _submit = new(Root + "button_submit_delivery.png");
    private readonly TemplateMatcher _matcher = new();

    internal sealed record Confirmation(Roi Button);

    internal Confirmation? ReadConfirmation(ScreenImage frame, CancellationToken ct)
    {
        if (_confirmation.Match(_matcher, frame, .95, new(857, 201, 207, 75), ct) is null) return null;
        var button = _submit.Match(_matcher, frame, .94, new(1086, 806, 130, 88), ct);
        return button is not null && StageEntryButtonRecognizer.HasEnabledBlueFill(frame, button)
            ? new(button.Region) : null;
    }
}
