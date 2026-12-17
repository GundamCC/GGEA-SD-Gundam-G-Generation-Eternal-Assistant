using GGEA.App.Automation;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>只处理交付数为一的弹窗。选择可撤销，最终交付只发送一次。</summary>
internal sealed class UnitDeliveryService(AutomationService automation, OnnxTextRecognizer ocr, DeliveryProtection protection, int minimumLevel)
{
    private readonly DeliveryPage _page = new(ocr, protection, minimumLevel);

    internal async Task<bool> SubmitAsync(string serial, Func<Task> reopenInventory, CancellationToken ct, Func<bool>? isCurrent = null)
        => await SelectAsync(serial, reopenInventory, ct, isCurrent, openMethods: false) == Outcome.Submitted;

    internal enum Outcome { Returned, Submitted, MethodsOpened }

    internal DeliveryPage.View? ReadInventory(ScreenImage frame, CancellationToken ct) => _page.Read(frame, ct);

    internal async Task<Outcome> SelectAsync(string serial, Func<Task> reopenInventory, CancellationToken ct,
        Func<bool>? isCurrent, bool openMethods)
    {
        try
        {
            return await SelectCoreAsync(serial, reopenInventory, ct, isCurrent, openMethods);
        }
        catch (InventoryObservationTimeout ex) when (isCurrent?.Invoke() != false)
        {
            // 只有库存观察能抛此异常；最终交付发送后的异常不会进入这里。
            var frame = await automation.CaptureScreenAsync(serial, ct);
            await automation.GlobalScreens.CheckAbnormalScreenAsync(frame, ct);
            if (_page.FindCancel(frame, ct) is not { } cancel) throw;
            automation.Log.Warn(L.Format($"交付库存观察超时，已确认仍在库存，取消后重开同一委托一次：{ex.Message}"));
            await automation.TapAsync(serial, cancel.CenterX, cancel.CenterY, ct);
            await reopenInventory();
            return await SelectCoreAsync(serial, reopenInventory, ct, isCurrent, openMethods);
        }
    }

    private async Task<Outcome> SelectCoreAsync(string serial, Func<Task> reopenInventory, CancellationToken ct,
        Func<bool>? isCurrent, bool openMethods)
    {
        var view = await ObserveAsync(serial, "打开交付库存", ct);
        // 弹窗若已选中一台，先重开同一委托的库存，再按本轮等级与突破保护从 0/1 选起。
        if (view.Count == 1)
        {
            await automation.TapAsync(serial, view.Cancel.CenterX, view.Cancel.CenterY, ct);
            await reopenInventory();
            view = await ObserveAsync(serial, "重新打开库存并清除选择", ct, expectedCount: 0);
        }

        view = await ScrollToBottomAsync(serial, view, ct);
        DeliveryPage.View? unreadable = null;
        while (view.Candidate is null)
        {
            if (view.UncertainCards)
            {
                // 动画可能遮住等级或星数。等待当前卡位可读，其他已确认的卡仍可使用。
                var deadline = Environment.TickCount64 + GameTiming.RecognitionTimeoutMs;
                do
                {
                    view = await ObserveAsync(serial, "复核库存卡位", ct, expectedCount: 0);
                    if (!view.UncertainCards || view.Candidate is not null) break;
                    await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
                } while (Environment.TickCount64 < deadline);
                if (view.Candidate is not null) break;
                if (view.UncertainCards) unreadable ??= view;
            }
            if (view.AtTop) break;
            view = await ScrollAsync(serial, view, towardBottom: false, ct);
        }
        if (view.Candidate is null && unreadable?.Issue is { } issue)
        {
            await CancelAsync(serial, view, ct);
            if (unreadable.IssueFrame is { } frame)
                await automation.RecognitionEvidence.SaveContextAsync("unit-delivery", serial, frame,
                    new { step = "复核库存卡位", issue, minimumLevel, protection });
            throw new DeliveryCardUnreadableException(issue);
        }
        if (view.Candidate is not { } card)
        {
            if (openMethods && view.Methods is { } methods && isCurrent?.Invoke() != false)
            {
                automation.Log.Info(L.Text("交付库存未找到合格机体，打开获得方法。"));
                await automation.TapAsync(serial, methods.CenterX, methods.CenterY, ct);
                return Outcome.MethodsOpened;
            }
            return await CancelAsync(serial, view, ct);
        }

        automation.Log.Info(L.Format($"交付库存选择卡位 ({card.X},{card.CenterY})，等级 {card.Level}，等待选择数量 1/1。"));
        await automation.TapAsync(serial, card.X, card.CenterY, ct);
        view = await ObserveAsync(serial, $"点击卡位 ({card.X},{card.CenterY}) 后确认交付", ct, expectedCount: 1, accept: v => v.Submit.HasValue);
        var submit = view.Submit!.Value;
        if (isCurrent?.Invoke() == false) return await CancelAsync(serial, view, ct);
        await automation.TapAsync(serial, submit.CenterX, submit.CenterY, ct);
        return Outcome.Submitted;
    }

    private async Task<DeliveryPage.View> ScrollToBottomAsync(string serial, DeliveryPage.View view, CancellationToken ct)
    {
        while (!view.AtBottom) view = await ScrollAsync(serial, view, towardBottom: true, ct);
        return view;
    }

    private async Task<DeliveryPage.View> ScrollAsync(string serial, DeliveryPage.View before, bool towardBottom, CancellationToken ct)
    {
        // 左侧避开锁定开关与数量浮层。向上查找时保留重叠行，以读取之前被裁掉的星级和等级。
        if (towardBottom) await automation.SwipeAsync(serial, 630, 757, 630, 516, 280, ct);
        else await automation.DragAsync(serial, 630, 556, 630, 646, 480, ct);
        return await ObserveAsync(serial, $"库存向{(towardBottom ? "底部" : "顶部")}滚动，原滑块 {before.ThumbTop}–{before.ThumbEnd}", ct, before.Count, v => towardBottom
            ? v.ThumbTop > before.ThumbTop || v.AtBottom : v.ThumbTop < before.ThumbTop || v.AtTop);
    }

    private async Task<DeliveryPage.View> ObserveAsync(string serial, string step, CancellationToken ct,
        int? expectedCount = null, Func<DeliveryPage.View, bool>? accept = null)
    {
        ScreenImage? frame = null;
        string observation = "";
        var result = await StableObservation.FirstAsync(async () =>
        {
            frame = await automation.CaptureScreenAsync(serial, ct);
            var view = _page.Read(frame, ct, out observation);
            if (view is null) return null;
            observation += $"，滑块 {view.ThumbTop}–{view.ThumbEnd}，交付按钮{(view.Submit.HasValue ? "可用" : "未确认")}";
            return (!expectedCount.HasValue || view.Count == expectedCount) &&
                (accept is null || accept(view)) ? view : null;
        }, GameTiming.RecognitionTimeoutMs, ct);
        if (result is not null) return result;
        if (frame is not null)
            await automation.RecognitionEvidence.SaveContextAsync("unit-delivery", serial, frame,
                new { step, expectedCount, observation });
        throw new InventoryObservationTimeout(L.Format($"交付库存：{step}超时，期望选择数量 {expectedCount?.ToString() ?? "0 或 1"}/1；最后画面：{observation}。"));
    }

    private sealed class InventoryObservationTimeout(string message) : InvalidOperationException(message);

    private async Task<Outcome> CancelAsync(string serial, DeliveryPage.View view, CancellationToken ct)
    {
        await automation.TapAsync(serial, view.Cancel.CenterX, view.Cancel.CenterY, ct);
        return Outcome.Returned;
    }
}

internal sealed class DeliveryCardUnreadableException(string issue) : InvalidOperationException(issue);
