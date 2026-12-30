using GGEA.App.Automation;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>直接开发时处理原型警告。只有两层取消均已发出，调用方才可重新寻找「全部开发」。</summary>
internal static class DevelopmentWarningActions
{
    internal static async Task<DevelopResult> CancelConfirmationAsync(this DevelopmentWarningRecognizer reader,
        AutomationService automation, string serial, int timeoutMs, CancellationToken ct,
        ScreenImage? initialFrame = null, bool multiple = false)
    {
        var cancel = await StableObservation.FirstAsync(async () =>
        {
            var frame = initialFrame ?? await automation.CaptureScreenAsync(serial, ct);
            initialFrame = null;
            return reader.ReadCancel(frame, false, ct);
        }, timeoutMs, ct);
        if (cancel is null) return DevelopResult.Failed;
        await automation.TapAsync(serial, cancel.CenterX, cancel.CenterY, ct);
        return multiple ? DevelopResult.MultiplePrototypesCanceled : DevelopResult.LockedPrototypeCanceled;
    }

    internal static async Task<DevelopResult?> HandleAsync(this DevelopmentWarningRecognizer reader,
        AutomationService automation, string serial, DevelopRequest request, Action<string> report,
        CancellationToken ct, ScreenImage? initialFrame = null)
    {
        bool checkedOnce = false;
        var seen = PrototypeWarningKind.None;
        while (true)
        {
            var action = await StableObservation.FirstAsync(async () =>
            {
                // 结果等待命中的警告可能只亮一帧。首次直接使用它，点击后必须取新帧。
                var frame = initialFrame ?? await automation.CaptureScreenAsync(serial, ct);
                initialFrame = null;
                var kind = reader.ReadKind(frame, ct);
                if (kind == PrototypeWarningKind.None) return null;
                // 一旦见到多台原型，即使后续残帧只剩一枚锁，也不能再授权。
                if (seen != kind && seen != PrototypeWarningKind.Multiple)
                {
                    seen = kind;
                    report(kind == PrototypeWarningKind.Multiple
                        ? L.Text("本次开发需要多台库存机体，正在取消警告和直接开发确认。")
                        : request.ProtectLockedDevelopment
                            ? L.Text("默认开发素材已上锁，正在取消警告和直接开发确认。")
                            : L.Text("允许使用上锁机体，正在确认警告页的勾选框与执行按钮。"));
                }
                if (seen == PrototypeWarningKind.Multiple || request.ProtectLockedDevelopment)
                    return reader.ReadCancel(frame, true, ct) is { } cancel ? new Button(cancel.Region, ActionKind.Cancel) : null;
                if (reader.ReadAuthorization(frame, true, ct) is { } execute) return new Button(execute.Region, ActionKind.Execute);
                return !checkedOnce && reader.ReadAuthorization(frame, false, ct) is { } box
                    ? new Button(box.Region, ActionKind.Check) : null;
            }, request.DevelopWaitTimeoutMs, ct);
            if (action is null || (action.Kind != ActionKind.Cancel && request.IsRequestCurrent?.Invoke() == false))
                return DevelopResult.Failed;
            await automation.TapAsync(serial, action.Area.CenterX, action.Area.CenterY, ct);
            if (action.Kind == ActionKind.Cancel)
                return await reader.CancelConfirmationAsync(automation, serial, request.DevelopWaitTimeoutMs, ct,
                    multiple: seen == PrototypeWarningKind.Multiple);
            if (action.Kind == ActionKind.Execute) return null;
            checkedOnce = true;
        }
    }

    private enum ActionKind { Cancel, Check, Execute }
    private sealed record Button(Roi Area, ActionKind Kind);
}
