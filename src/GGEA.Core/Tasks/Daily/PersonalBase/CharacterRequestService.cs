using GGEA.App.Automation;
using GGEA.App.Localization;
using GGEA.App.Logging;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed record CharacterRequestResult(int Accepted, int Reported, IReadOnlyList<string> FailedRoles)
{
    public IReadOnlyList<string> Notices { get; init; } = [];
}

/// <summary>按本轮解锁栏位逐人承接。按委托类型核对交付、强化或开发条件，结算后再处理下一栏。</summary>
public sealed class CharacterRequestService(AutomationService automation, IGgeaLog log, OnnxTextRecognizer? ocr = null, DeliveryProtection? protection = null, DevelopRequest? development = null) : IDisposable
{
    internal Func<string, DevelopmentTarget, Func<bool>, CancellationToken, Task<bool>>? RestockFromList { get; init; }
    internal Func<string, DeliveryOffer, Func<bool>, CancellationToken, Task<ObtainResult>>? RestockFromMethods { get; init; }
    // 以整轮开始时的刷新期约束消费和报告；回放可重现跨点时刻。
    internal static long RefreshPeriod => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / (8 * 3600);
    internal Func<long> ReadRefreshPeriod { get; init; } = () => RefreshPeriod;
    internal Func<string, CancellationToken, Task<bool>>? ReopenRequestList { get; init; }
    internal Action<string>? NotifyManualRequest { get; init; }
    internal SortieRequestService? Sortie { get; init; }
    private const double RequestTitleThreshold = .90;
    private const string Root = "resources/templates/base/character_requests/";
    private static readonly Roi ActionLabelArea = new(1540, 800, 170, 110);
    private readonly CharacterRequestPage _page = new(ocr);
    public void Dispose() => _page.Dispose();
    private readonly TemplateMatcher _matcher = new();
    private readonly CharacterRequestCatalog? _catalog = ocr is null ? null : new(ocr);
    private readonly UnitUpgradeService? _upgrade = ocr is null ? null : new(automation, ocr);
    private readonly ScreenImage _acceptLabel = LoadAcceptLabel();
    private readonly TemplateImages _challenge = new(Root + "button_challenge.png");
    private readonly TemplateImages _report = new(Root + "button_report.png");
    private readonly TemplateImages _complete = new(Root + "title_report_complete.png");
    private readonly TemplateImages _deliveryComplete = new(Root + "title_delivery_complete.png");
    private readonly TemplateImages _reward = new(Root + "title_claim_result.png");
    private readonly TemplateImages _unlockTitle = new(Root + "title_character_unlock.png");
    private static readonly Roi DialogOkArea = new(744, 908, 440, 152);
    private readonly TemplateImages _ok = new("resources/templates/dialog/button_ok.png");
    private readonly TemplateImages _next = new(Root + "button_next_character.png");
    private readonly TemplateImages _info = new(Root + "button_request_info.png");
    private readonly TemplateImages _deliver = new(Root + "button_deliver.png");
    private readonly TemplateImages _obtain = new(Root + "button_obtain.png");
    private readonly TemplateImages _developmentTitle = new(Root + "title_development.png", includeLowResolution: true);
    private readonly TemplateImages _specialLabel = new(Root + "label_special_request.png", includeLowResolution: true);
    private readonly TemplateImages _specialTitle = new(Root + "title_special_request.png", includeLowResolution: true);
    private readonly TemplateImages _captureTitle = new(Root + "title_capture_unit.png", includeLowResolution: true);
    private readonly TemplateImages _sortieTitle = new(Root + "title_sortie_request.png", includeLowResolution: true);
    private readonly TemplateImages _strengthTitle = new(Root + "title_strengthen_troops.png", includeLowResolution: true);
    private readonly TemplateImages _unitTitle = new(Root + "title_deliver_unit.png", includeLowResolution: true);
    private readonly TemplateImages _fundingTitle = new(Root + "title_funding.png", includeLowResolution: true);
    private readonly TemplateImages _weeklyReward = new(Root + "title_weekly_reward.png");
    private static readonly Roi WeeklyContinueArea = new(806, 916, 307, 82);
    private readonly TemplateImages _weeklyNext = new(Root + "weekly_tap_to_next.png");
    private readonly FundingRequest _funding = new();
    private readonly TemplateImages _back = new("resources/templates/common/back.png");

    private enum Control { None, Accept, Challenge, Report, Deliver, Obtain }
    private enum ArrivalKind { List, Advance, Detail, Reward, WeeklyReward, ReturnFromDetail, ReportConfirmed }
    internal enum RequestKind { Unknown, DeferredSpecial, ManualSpecialFive, Funding, Strength, UnitDelivery, Development, Sortie, Capture }
    internal readonly record struct Title(RequestKind Kind, Roi Region, DeliveryOffer? SpecialDelivery = null, string? SkipReason = null);
    private sealed record DeliveryReturn(Detail? Detail, Roi? Cancel);
    private sealed record Detail(Control Action, Roi Back, Roi Button, Title Title);
    private sealed record UnlockOrPage<T>(Roi? Ok, T? Page) where T : class;
    private sealed record Arrival(ArrivalKind Kind, Detail? Detail = null, Roi Button = default, bool Settled = false);
    private sealed record OfferScreen(Detail Detail, StrengthRequest? Request);
    private sealed record DevelopmentScreen(Detail Detail, DevelopmentOrder? Order);
    private sealed record SortieScreen(Detail Detail, SortieOrder? Order);
    private sealed record UnitOfferScreen(Detail Detail, DeliveryOffer? Offer);

    private static ScreenImage LoadAcceptLabel()
    {
        var source = new TemplateImages(Root + "button_accept.png").Primary;
        const int width = 78, height = 41;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            Buffer.BlockCopy(source.Bgra, ((39 + y) * source.Width + 142) * 4, pixels, y * width * 4, width * 4);
        return new ScreenImage { Width = width, Height = height, Bgra = pixels };
    }

    public async Task<int> AcceptFromListAsync(string serial, CancellationToken ct = default) =>
        (await RunFromListAsync(serial, ct)).Accepted;

    public Task<CharacterRequestResult> RunFromListAsync(string serial, CancellationToken ct = default) =>
        RunFromListAsync(serial, ct, null);

    internal Task<CharacterRequestResult> RunFromListAsync(string serial, CancellationToken ct, Func<CancellationToken, Task<bool>>? retryEntry) =>
        Task.Run(async () =>
        {
            var accepted = 0;
            var reported = 0;
            var failures = new List<string>();
            var notices = new List<string>();
            bool stageExitPending = false;
            long period = ReadRefreshPeriod();
            bool IsCurrent() => period == ReadRefreshPeriod();
            void RequireCurrent()
            {
                if (!IsCurrent()) throw new InvalidOperationException(L.Text("委托已刷新。"));
            }

            while (true)
            {
                // 仅首次导航可回退到基地。承接、交付或刷新后均不能重放开场操作。
                var state = await WaitForListAsync(serial, ct, retryEntry);
                retryEntry = null;
                var limit = state.Count;
                bool cancelPreviewOnRefresh = false;
                log.Info(L.Format($"角色要求列表已确认，本刷新期有 {limit} 个可用栏位。"));
                for (var slot = 0; slot < limit && IsCurrent(); slot++)
                {
                    var previousFailures = failures.Count;
                    try
                    {
                        if (slot > 0) state = await WaitForListAsync(serial, ct);
                        limit = Math.Min(limit, state.Count);
                        if (slot >= limit) break;
                        if ((state.ActiveMask & (1 << slot)) == 0)
                        {
                            log.Info(L.Format($"第 {slot + 1} 栏没有可处理的角色要求。"));
                            continue;
                        }
                        RequireCurrent();
                        log.Info(L.Format($"开始核对第 {slot + 1} 栏角色要求。"));
                        await ProcessSlotAsync(slot);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
                    {
                        // 机体查找的独立预算到期只影响本栏。取消、设备和连接异常仍交给上层。
                        ct.ThrowIfCancellationRequested();
                        var previewFailure = ex is UpgradeMaterialService.PreviewFailure;
                        if (!IsCurrent())
                        {
                            cancelPreviewOnRefresh = previewFailure;
                            break;
                        }
                        var reason = L.Format($"第 {slot + 1} 栏未完成：{ex.Message}");
                        log.Warn(reason);
                        // 只撤回可识别的页面，不重放可能已经生效的承接、开发或交付。
                        if (!await RestoreListAsync(previewFailure)) throw;
                        if (failures.Count == previousFailures) failures.Add(reason);
                        log.Info(L.Text("已恢复角色要求列表，继续检查后续栏位。"));
                    }
                }
                if (IsCurrent())
                {
                    await WaitForListAsync(serial, ct);
                    if (IsCurrent()) return new CharacterRequestResult(accepted, reported, failures) { Notices = notices };
                }
                // 跨刷新时也可能停在库存、开发详情或路线图上。先撤回旧操作再开始新一期。
                if (!await RestoreListAsync(cancelPreviewOnRefresh)) throw Unknown();
                period = ReadRefreshPeriod();
                log.Info(L.Format($"三栏委托已刷新，从第一栏重新检查。此前已完成 {reported} 项。"));
            }

            async Task<bool> RestoreListAsync(bool allowMaterialCancel)
            {
                bool allowStageBack = stageExitPending;
                stageExitPending = false;
                if (await RecoverSlotListAsync(serial, ct, allowMaterialCancel, allowStageBack)) return true;
                if (ReopenRequestList is null || !await ReopenRequestList(serial, ct)) return false;
                await WaitForListAsync(serial, ct);
                return true;
            }

            async Task CollectAsync(int slot, bool delivering = false)
            {
                if (await FinishReportAsync(serial, slot, IsCurrent, ct, delivering))
                {
                    reported++;
                    log.Info(L.Format($"第 {slot + 1} 栏已领取委托奖励，本轮累计 {reported} 项。"));
                }
            }

            async Task ProcessSlotAsync(int slot)
            {
                await automation.TapAsync(serial, 427 + 535 * slot, 410, ct);
                ScreenImage? detailFrame = null;
                var detail = await WaitForRequestDataAsync(serial, f => ReadDetail(detailFrame = f, ct), HasResolvedTitle, ct);
                // 打开栏位是导航。等待后仍明确停在同一刷新期的可用栏位，才允许补点一次。
                if (detail is null && IsCurrent())
                {
                    var frame = await automation.CaptureScreenAsync(serial, ct);
                    detailFrame = frame;
                    detail = ReadDetail(frame, ct);
                    if (detail is not null && !HasResolvedTitle(detail))
                        detail = await WaitForRequestDataAsync(serial, f => ReadDetail(detailFrame = f, ct), HasResolvedTitle, ct);
                    if (detail is null && _page.ReadList(frame, ct) is { } list &&
                        slot < list.Count && (list.ActiveMask & (1 << slot)) != 0 && IsCurrent())
                    {
                        log.Info(L.Format($"仍在角色要求列表，重新打开第 {slot + 1} 栏。"));
                        await automation.TapAsync(serial, 427 + 535 * slot, 410, ct);
                        detail = await WaitForRequestDataAsync(serial, f => ReadDetail(detailFrame = f, ct), HasResolvedTitle, ct);
                    }
                }
                if (detail is null || detail.Title.Kind == RequestKind.Unknown)
                {
                    ct.ThrowIfCancellationRequested();
                    if (detailFrame is not null)
                        await automation.RecognitionEvidence.SaveContextAsync($"character-request-slot-{slot + 1}", serial, detailFrame,
                            new { slot = slot + 1, step = detail is null ? "确认角色要求详情页" : "识别委托标题", reason = detail?.Title.SkipReason });
                    if (detail is null) throw Unknown();
                }
                detailFrame = null;
                RequireCurrent();
                if (detail.Title.Kind == RequestKind.Unknown)
                {
                    Fail(detail.Title.SkipReason ?? L.Text("未识别到已支持的委托标题"));
                    await TapAsync(serial, detail.Back, ct);
                    return;
                }
                if (detail.Title.Kind == RequestKind.ManualSpecialFive)
                {
                    var message = L.Format($"第 {slot + 1} 栏「特殊委托 5」已跳过，请在游戏中手动处理。");
                    log.Info(message);
                    NotifyManualRequest?.Invoke(message);
                    await TapAsync(serial, detail.Back, ct);
                    return;
                }
                if (detail.Title.Kind == RequestKind.DeferredSpecial)
                {
                    log.Info(L.Format($"第 {slot + 1} 栏跳过特殊委托：{detail.Title.SkipReason}"));
                    await TapAsync(serial, detail.Back, ct);
                    return;
                }
                if (detail.Title.SpecialDelivery is {} special)
                    log.Info(L.Format($"第 {slot + 1} 栏特殊委托 {special.Number}：交付{special.Unit}（机体 ID {special.UnitId}，最低 LV{special.MinimumLevel}）。"));
                if (detail.Action == Control.Accept)
                {
                    var original = detail.Title;
                    await TapAsync(serial, detail.Button, ct);
                    var arrival = await FollowDialogueAsync(serial, original, ct, isCurrent: IsCurrent);
                    RequireCurrent();
                    accepted++;
                    if (arrival.Kind == ArrivalKind.List)
                    {
                        if (_catalog is null) return;
                        var list = await WaitForListAsync(serial, ct);
                        if ((list.ActiveMask & (1 << slot)) == 0)
                        {
                            log.Info(L.Format($"第 {slot + 1} 栏承接后已进入刷新状态。"));
                            return;
                        }
                        await automation.TapAsync(serial, 427 + 535 * slot, 410, ct);
                        detail = await WaitForRequestDataAsync(serial, f => ReadAcceptedDetail(f, original, ct),
                            HasResolvedTitle, ct) ?? throw Unknown();
                    }
                    else detail = arrival.Detail ?? throw Unknown();
                }

                if (_catalog is null)
                {
                    await TapAsync(serial, detail.Back, ct);
                    return;
                }
                RequireCurrent();
                if (detail.Title.Kind == RequestKind.Funding && detail.Action == Control.Deliver)
                {
                    await TapAsync(serial, detail.Button, ct);
                    var confirmation = await FirstAsync(serial, frame => _funding.ReadConfirmation(frame, ct), ct)
                        ?? throw new InvalidOperationException(L.Text("未能确认调度资金交付窗口或可用的交付按钮，已停止本轮。"));
                    if (!IsCurrent())
                    {
                        await _funding.CancelAsync(automation, serial, ct);
                        RequireCurrent();
                    }
                    await TapAsync(serial, confirmation.Button, ct);
                    await CollectAsync(slot, delivering: true);
                    return;
                }
                if (detail.Title.Kind == RequestKind.UnitDelivery && detail.Action is Control.Deliver or Control.Obtain)
                {
                    var evidence = await WaitForRequestDataAsync(serial, frame =>
                    {
                        if (ReadDetail(frame, ct) is not { Action: Control.Deliver or Control.Obtain, Title.Kind: RequestKind.UnitDelivery } current ||
                            current.Title.SpecialDelivery != detail.Title.SpecialDelivery)
                            return null;
                        return new UnitOfferScreen(current, current.Title.SpecialDelivery ?? _catalog!.ReadDelivery(frame, current.Title.Region, ct));
                    }, s => s.Offer is not null, ct) ?? throw Unknown();
                    RequireCurrent();
                    detail = evidence.Detail;
                    if (evidence.Offer is { } delivery)
                    {
                        try
                        {
                            var (remaining, failure) = await DeliverOrRestockAsync(serial, slot, detail, delivery, IsCurrent, ct);
                            if (remaining is null)
                            {
                                await CollectAsync(slot, delivering: true);
                                return;
                            }
                            detail = remaining;
                            Fail(failure!);
                        }
                        catch (DeliveryCardUnreadableException ex)
                        {
                            // 仅在取消后重新核对同一委托详情，才沿用本栏失败后的返回路径。
                            detail = await WaitSameDeliveryAsync(serial, delivery, ct);
                            Fail(L.Format($"「{delivery.Unit}」交付库存：{ex.Message}，继续下一栏。"));
                        }
                    }
                    else
                        Fail(_catalog!.FailureReason ?? L.Text("交付委托未能与表格核对"));
                }
                else if (detail.Title.Kind == RequestKind.Development && development is not null)
                {
                    var screen = await WaitForDevelopmentAsync(serial, ct);
                    RequireCurrent();
                    detail = screen.Detail;
                    if (screen.Order is not { } order)
                        Fail(_catalog!.FailureReason ?? L.Text("开发委托未能与表格核对"));
                    else
                    {
                        if (detail.Action == Control.Challenge && order.Progress < order.Offer.Amount)
                        {
                            await TapAsync(serial, detail.Button, ct);
                            var submitted = await new DevelopService(automation, log, fixedUnitScales: true)
                                .DevelopForCharacterAsync(serial, order, development with { IsRequestCurrent = IsCurrent }, ct);
                            RequireCurrent();
                            if (!submitted)
                            {
                                Fail(L.Text("执行开发按钮未亮起，未执行本批开发。"));
                                await ReturnToRequestListAsync(serial, ct);
                                return;
                            }
                            detail = await WaitForDevelopmentReportAsync(serial, order.Offer, development.DevelopWaitTimeoutMs, IsCurrent, ct);
                        }
                        else if (detail.Action != Control.Report || order.Progress != order.Offer.Amount) throw Unknown();
                        RequireCurrent();
                        await TapAsync(serial, detail.Button, ct);
                        await CollectAsync(slot);
                        return;
                    }
                }
                else if (detail.Title.Kind is RequestKind.Sortie or RequestKind.Capture && Sortie is not null)
                {
                    var kind = detail.Title.Kind;
                    var capture = kind == RequestKind.Capture;
                    var screen = await WaitSortieAsync(serial, kind, ct);
                    RequireCurrent();
                    detail = screen.Detail;
                    if (screen.Order is {} order)
                    {
                        var completed = order.Progress;
                        if (detail.Action == Control.Challenge && completed < order.Offer.Amount)
                        {
                            await TapAsync(serial, detail.Button, ct);
                            // 只有挑战已发出且出击流程未正常返回时，才允许本栏恢复退出选关页。
                            stageExitPending = true;
                            int gained, spentAp = 0;
                            if (capture)
                                (gained, spentAp) = await Sortie.CaptureAsync(serial, order, period, ct, IsCurrent);
                            else
                                gained = await Sortie.RunAsync(serial, order, ct, isRequestCurrent: IsCurrent);
                            stageExitPending = false;
                            RequireCurrent();
                            completed = capture ? Math.Min(order.Offer.Amount, completed + gained) : completed + gained;
                            screen = await WaitSortieAsync(serial, kind, ct);
                            if (screen.Order?.Offer != order.Offer || screen.Order.Progress != completed) throw Unknown();
                            detail = screen.Detail;
                            if (capture && detail.Action == Control.Challenge && completed < order.Offer.Amount)
                            {
                                var notice = L.Format($"第 {slot + 1} 栏：在规定的 AP 范围内未完成夺取单位任务。本轮使用 {spentAp}/{Sortie.CaptureApLimit} AP，委托进度 {completed}/{order.Offer.Amount}。");
                                notices.Add(notice);
                                log.Info(notice);
                                await TapAsync(serial, detail.Back, ct);
                                return;
                            }
                        }
                        if (detail.Action == Control.Report && completed == order.Offer.Amount)
                        {
                            RequireCurrent();
                            await TapAsync(serial, detail.Button, ct);
                            await CollectAsync(slot);
                            return;
                        }
                    }
                    Fail(screen.Order is null ? _catalog!.FailureReason ?? L.Text("委托未能与表格核对") :
                        L.Format($"委托进度 {screen.Order.Progress}/{screen.Order.Offer.Amount}，未能报告"));
                }
                else if (detail.Title.Kind == RequestKind.Strength)
                {
                    var (offer, failure) = await RunStrengthAsync(serial, slot, IsCurrent, ct);
                    detail = offer.Detail;
                    if (failure is not null)
                    {
                        Fail(failure);
                    }
                    else
                    {
                        RequireCurrent();
                        await TapAsync(serial, detail.Button, ct);
                        await CollectAsync(slot);
                        return;
                    }
                }
                else Fail(L.Text("当前委托动作没有可执行的流程"));
                await TapAsync(serial, detail.Back, ct);
                return;

                void Fail(string reason)
                {
                    var message = L.Format($"第 {slot + 1} 栏未完成：{reason}");
                    failures.Add(message);
                    log.Warn(message);
                }
            }
        }, ct);

    private async Task<(OfferScreen Screen, string? Failure)> RunStrengthAsync(string serial, int slot, Func<bool> isCurrent, CancellationToken ct)
    {
        var screen = await WaitOfferAsync(serial, ct);
        if (screen.Request is not { } original)
            return (screen, _catalog!.FailureReason ?? L.Text("强化委托未能与表格核对"));
        bool restocked = false;
        while (screen.Detail.Action == Control.Challenge && screen.Request!.Progress < original.Offer.Amount)
        {
            if (!isCurrent()) throw Unknown();
            await TapAsync(serial, screen.Detail.Button, ct);
            var remaining = original.Offer.Amount - screen.Request.Progress;
            ScreenImage? returned = null;
            var result = await _upgrade!.ApplyFromFilteredListAsync(serial, remaining, ct, isCurrent, frame =>
            {
                // 标题只用于阻止继续返回，不能单独授权报告或再次消耗材料。
                if (!_page.HasTitle(frame, ct)) return false;
                returned = frame;
                return true;
            });
            if (!isCurrent()) throw Unknown();
            screen = await SameOfferAsync(returned);
            if (result == UpgradeOutcome.Applied) break;
            if (result == UpgradeOutcome.NoMaterials) return (screen, L.Format($"{original.Name}：可用强化材料不足"));
            if (screen.Detail.Action != Control.Challenge || screen.Request != original) throw Unknown();
            // 补开发没有增加强化进度。列表尚未更新或等级误读时，原委托不能再次授权消费。
            if (restocked) return (screen, L.Format($"{original.Name}：补开发后首台仍为满级，本轮不再补开发"));
            if (RestockFromList is null || DevelopmentRequestIndex.ForStrength(original) is not { } target)
                return (screen, L.Format($"{original.Name}：首台已满级，无法继续强化"));

            // 从原栏位进入开发；回到列表后重新识别同一委托，才允许再次点击挑战。
            await TapAsync(serial, screen.Detail.Back, ct);
            await RequireActiveSlotAsync(serial, slot, ct);
            if (!isCurrent()) throw Unknown();
            log.Info(L.Format($"升序首台已满级，准备补开发作品 {target.Route.SeriesId} 的基准机体 {target.UnitId}。"));
            var made = await RestockFromList(serial, target, isCurrent, ct);
            await RequireActiveSlotAsync(serial, slot, ct);
            if (!isCurrent()) throw Unknown();
            await automation.TapAsync(serial, 427 + 535 * slot, 410, ct);
            screen = await SameOfferAsync();
            if (screen.Detail.Action != Control.Challenge || screen.Request != original) throw Unknown();
            if (!made) return (screen, L.Format($"{original.Name}：未能补开发系列基准机体"));
            restocked = true;
        }
        if (screen.Detail.Action != Control.Report || screen.Request!.Progress != original.Offer.Amount) throw Unknown();
        return (screen, null);

        async Task<OfferScreen> SameOfferAsync(ScreenImage? first = null)
        {
            var current = await WaitOfferAsync(serial, ct, first);
            if (!isCurrent() || current.Request?.RoleId != original.RoleId ||
                current.Request.Offer != original.Offer) throw Unknown();
            return current;
        }
    }

    // 返回详情表示本栏仍未完成。只有确认交付已发送才进入领奖，补开发本身不计为完成。
    private async Task<(Detail? Remaining, string? Failure)> DeliverOrRestockAsync(string serial, int slot, Detail detail, DeliveryOffer offer, Func<bool> isCurrent, CancellationToken ct)
    {
        var guards = protection ?? new DeliveryProtection();
        var inventory = new UnitDeliveryService(automation, ocr!, guards, offer.MinimumLevel);
        // 库存筛选返回详情后按钮可能变化，以下分支使用最新核对的状态。
        bool fromInventory = false;
        if (detail.Action == Control.Deliver)
        {
            await TapAsync(serial, detail.Button, ct);
            var outcome = await inventory.SelectAsync(serial, ReopenInventoryAsync, ct, isCurrent, openMethods: RestockFromMethods is not null);
            if (outcome == UnitDeliveryService.Outcome.Submitted) return (null, null);
            fromInventory = outcome == UnitDeliveryService.Outcome.MethodsOpened;
            if (!isCurrent()) throw Unknown();
            if (!fromInventory) detail = await WaitSameDeliveryAsync(serial, offer, ct);
        }
        bool made;
        if (fromInventory || detail.Action == Control.Obtain)
        {
            if (RestockFromMethods is null) return (detail, L.Format($"未配置「{offer.Unit}」的获取途径补开发入口。"));
            if (!fromInventory) await TapAsync(serial, detail.Button, ct);
            var result = await RestockFromMethods(serial, offer, isCurrent, ct);
            if (!isCurrent()) throw Unknown();
            if (fromInventory)
            {
                // 两个入口共用开发流程。游戏若回到交付弹窗，先取消，再复核同一委托及最新库存。
                var arrival = await WaitRoadmapReturnAsync(serial, frame =>
                    inventory.ReadInventory(frame, ct) is { } view ? new DeliveryReturn(null, view.Cancel) :
                    SameDelivery(frame, offer, ct) is { } d ? new DeliveryReturn(d, null) : null, isCurrent, ct)
                    ?? throw Unknown();
                if (arrival.Cancel is { } cancel)
                {
                    await TapAsync(serial, cancel, ct);
                    detail = await WaitSameDeliveryAsync(serial, offer, ct);
                }
                else detail = arrival.Detail ?? throw Unknown();
            }
            else detail = await WaitRoadmapReturnAsync(serial, frame => SameDelivery(frame, offer, ct), isCurrent, ct) ?? throw Unknown();
            if (result == ObtainResult.UnitNotRecognized) return (detail, L.Format($"在开发路线图未识别到目标机体「{offer.Unit}」，继续下一栏。"));
            made = result == ObtainResult.Produced;
        }
        else
        {
            var target = DevelopmentRequestIndex.ForDelivery(offer, guards);
            if (target is null || RestockFromList is null) return (detail, L.Format($"未找到可用于补开发「{offer.Unit}」的路线或入口。"));
            await TapAsync(serial, detail.Back, ct);
            await RequireActiveSlotAsync(serial, slot, ct);
            made = await RestockFromList(serial, target, isCurrent, ct);
            if (!isCurrent()) throw Unknown();
            await RequireActiveSlotAsync(serial, slot, ct);
            if (!isCurrent()) throw Unknown();
            await automation.TapAsync(serial, 427 + 535 * slot, 410, ct);
            detail = await WaitSameDeliveryAsync(serial, offer, ct);
        }
        if (!made) return (detail, L.Format($"本轮未完成「{offer.Unit}」的补开发流程。"));
        if (detail.Action != Control.Deliver) return (detail, L.Format($"已离开开发结果页，但「{offer.Unit}」的委托仍显示获取途径，未确认入库。"));
        log.Info(L.Format($"已离开开发结果页，正在库存中核对可交付的「{offer.Unit}」。"));

        // 重开库存，只重选一次，仍然执行全部等级与突破保护。
        await TapAsync(serial, detail.Button, ct);
        if (!await inventory.SubmitAsync(serial, ReopenInventoryAsync, ct, isCurrent))
            return (await WaitSameDeliveryAsync(serial, offer, ct), L.Format($"补开发后复查库存，未找到可安全交付的「{offer.Unit}」。"));
        log.Info(L.Format($"已在库存中选中「{offer.Unit}」并点击交付，正在核对委托结算。"));
        return (null, null);

        async Task ReopenInventoryAsync()
        {
            var same = await WaitSameDeliveryAsync(serial, offer, ct);
            if (!isCurrent() || same.Action != Control.Deliver) throw Unknown();
            await TapAsync(serial, same.Button, ct);
        }

    }

    private async Task RequireActiveSlotAsync(string serial, int slot, CancellationToken ct)
    {
        var list = await WaitForListAsync(serial, ct);
        if ((list.ActiveMask & (1 << slot)) == 0) throw Unknown();
    }

    private async Task<Detail> WaitSameDeliveryAsync(string serial, DeliveryOffer expected, CancellationToken ct) =>
        await FirstAsync(serial, frame => SameDelivery(frame, expected, ct), ct) ?? throw Unknown();

    private Detail? SameDelivery(ScreenImage frame, DeliveryOffer expected, CancellationToken ct)
    {
        var detail = ReadDetail(frame, ct);
        return detail is { Action: Control.Deliver or Control.Obtain, Title.Kind: RequestKind.UnitDelivery } &&
            (detail.Title.SpecialDelivery ?? _catalog!.ReadDelivery(frame, detail.Title.Region, ct)) == expected ? detail : null;
    }

    // 首次返回已经发出，旧画面可能停留数秒。仅在路线图和返回键仍明确时补点一次。
    internal async Task<T?> WaitRoadmapReturnAsync<T>(string serial, Func<ScreenImage, T?> destination,
        Func<bool> isCurrent, CancellationToken ct) where T : class
    {
        var started = Environment.TickCount64;
        var retried = false;
        var title = new TemplateImages("resources/templates/develop/title_develop.png");
        var back = new TemplateImages("resources/templates/develop/button_back.png");
        return await StableObservation.FirstAsync<T>(async () =>
        {
            var frame = await automation.CaptureScreenAsync(serial, ct);
            if (destination(frame) is { } arrived) return arrived;
            if (!retried && Environment.TickCount64 - started >= GameTiming.RecognitionTimeoutMs &&
                title.Match(_matcher, frame, development?.TitleThreshold ?? .84, new(200, 0, 370, 125), ct) is not null &&
                back.Match(_matcher, frame, RecognitionRegions.MaximumButtonThreshold, new(0, 0, 225, 120), ct) is { } button)
            {
                if (!isCurrent()) throw Unknown();
                await TapAsync(serial, button.Region, ct);
                retried = true;
                log.Info(L.Text("仍在开发路线图，已重新识别并补点一次返回。"));
            }
            return null;
        }, 3 * GameTiming.RecognitionTimeoutMs, ct);
    }

    private async Task<SortieScreen> WaitSortieAsync(string serial, RequestKind kind, CancellationToken ct) =>
        await WaitForRequestDataAsync(serial, f => ReadDetail(f, ct) is { Action: Control.Challenge or Control.Report } detail && detail.Title.Kind == kind
            ? new SortieScreen(detail, _catalog!.ReadSortie(f, detail.Title.Region, ct, kind == RequestKind.Capture)) : null, s => s.Order is not null, ct) ?? throw Unknown();

    private async Task<DevelopmentScreen> WaitForDevelopmentAsync(string serial, CancellationToken ct) =>
        await WaitForRequestDataAsync(serial, frame => ReadDevelopmentScreen(frame, ct), s => s.Order is not null, ct) ?? throw Unknown();

    // 返回时可能先画出旧进度。只等原委托刷新，不再进入挑战，也不拼接两帧的进度和报告按钮。
    private async Task<Detail> WaitForDevelopmentReportAsync(string serial, DevelopmentOffer expected,
        int timeoutMs, Func<bool> isCurrent, CancellationToken ct)
    {
        ScreenImage? last = null;
        var screen = await WaitRoadmapReturnAsync(serial, frame =>
            ReadDevelopmentScreen(last = frame, ct) is { Order: not null } arrived ? arrived : null, isCurrent, ct);
        var deadline = automation.ActiveTickCount + timeoutMs;
        int? progress = null;
        if (screen is not null)
        {
            while (true)
            {
                if (!isCurrent()) throw new InvalidOperationException(L.Text("委托已刷新。"));
                if (screen?.Order is { } order)
                {
                    if (order.Offer != expected) break;
                    progress = order.Progress;
                    if (progress == expected.Amount && screen.Detail.Action == Control.Report) return screen.Detail;
                }
                if (!await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct,
                        automation.ActiveTickCount)) break;
                last = await automation.CaptureScreenAsync(serial, ct);
                screen = ReadDevelopmentScreen(last, ct);
            }
        }
        if (last is not null)
            await automation.RecognitionEvidence.SaveContextAsync("development-request-report", serial, last,
                new { expected.Id, expected.Amount, progress, observed = screen?.Order?.Offer.Id, action = screen?.Detail.Action.ToString() });
        throw new InvalidOperationException(progress.HasValue && screen?.Order?.Offer == expected
            ? L.Format($"已提交开发，原委托进度 {progress}/{expected.Amount}，未能确认满额并报告。未重复开发。")
            : L.Text("已提交开发，未能核对原委托。请先查看游戏内的委托进度。"));
    }

    private DevelopmentScreen? ReadDevelopmentScreen(ScreenImage frame, CancellationToken ct)
    {
        var detail = ReadDetail(frame, ct);
        return detail is { Title.Kind: RequestKind.Development, Action: Control.Challenge or Control.Report }
            ? new DevelopmentScreen(detail, _catalog!.ReadDevelopment(frame, detail.Title.Region, ct)) : null;
    }

    private async Task<OfferScreen> WaitOfferAsync(string serial, CancellationToken ct, ScreenImage? first = null)
    {
        OfferScreen? Read(ScreenImage frame)
        {
            var detail = ReadDetail(frame, ct);
            if (detail is not { Title.Kind: RequestKind.Strength, Action: Control.Challenge or Control.Report }) return null;
            return new OfferScreen(detail, _catalog!.Read(frame, detail.Title.Region, ct));
        }

        // 直接返回的首帧可能是唯一能识别「报告」的画面。内容尚未加载时再等新帧，不拼接跨帧数据。
        if (first is not null && Read(first) is { Request: not null } arrived) return arrived;
        return await WaitForRequestDataAsync(serial, Read, s => s.Request is not null, ct) ?? throw Unknown();
    }

    // 每种退出动作只发送一次。只有重新看到列表才允许处理下一栏。
    internal async Task<bool> RecoverSlotListAsync(string serial, CancellationToken ct, bool allowMaterialCancel = false,
        bool allowStageBack = false)
    {
        var inventory = ocr is null ? null : new DeliveryPage(ocr, protection ?? new(), 1);
        var methods = new ObtainMethodsNavigator(automation);
        var develop = development is null ? null : new RequestDevelopmentExit(automation, log, development);
        var pendingSkip = allowStageBack ? new SkipDialogRecovery() : null;
        var dialogue = new CharacterRequestDialogue();
        bool methodsClosed = false, canceled = false, returned = false;
        bool materialCancelSent = false, unitBackSent = false, upgradeListBackSent = false;
        bool stageBackSent = false;
        bool unlockDismissed = false;
        string? upgradePage = null;
        ScreenImage? frame;
        string page;
        var deadline = Environment.TickCount64 + GameTiming.RecognitionTimeoutMs;
        do
        {
            frame = await automation.CaptureScreenAsync(serial, ct);
            await automation.GlobalScreens.CheckAbnormalScreenAsync(frame, ct);
            Roi? exit = null;
            if (dialogue.Observe(frame, ct) is { } communication)
            {
                page = "角色通讯";
                exit = communication.Skip;
                if (exit is not null) log.Info(L.Text("已确认角色通讯，点击略过后重新核对页面。"));
            }
            else if (!stageBackSent && !returned && !canceled && pendingSkip?.Observe(frame, ct) is { } skip)
            {
                page = "略过确认窗口";
                if (skip.Cancel is { } skipCancel)
                {
                    log.Info(L.Text("恢复时发现略过确认窗口，点击取消后重新确认当前页面。"));
                    exit = skipCancel.Region;
                }
            }
            else if (_unlockTitle.Match(_matcher, frame, .90, new(820, 50, 280, 90), ct) is not null)
            {
                page = "新角色解放";
                if (!unlockDismissed && _ok.Match(_matcher, frame, .87, DialogOkArea, ct) is { } ok)
                {
                    exit = ok.Region;
                    unlockDismissed = true;
                }
            }
            else if (!returned && !canceled && develop?.ReadConfirmation(frame, ct) is { } confirmation)
            {
                page = confirmation.Page;
                exit = confirmation.Button;
            }
            // 弹窗下方可能透出单位资料。只有本栏提交前的材料核对失败才允许取消，旧帧不能再次点击。
            else if (_upgrade is not null && !unitBackSent && !upgradeListBackSent && !returned && !canceled &&
                _upgrade.TryReadPreview(frame, ct, out var cancelPreview))
            {
                page = "强化材料窗口";
                upgradePage = null;
                if (allowMaterialCancel && !materialCancelSent && cancelPreview is { } buttonArea)
                {
                    exit = buttonArea;
                    materialCancelSent = true;
                }
            }
            else if (methods.Read(frame, ct) is { } panel)
            {
                page = "主要获得方式";
                if (!methodsClosed)
                {
                    exit = panel.Close;
                    methodsClosed = true;
                }
            }
            else if (inventory?.FindCancel(frame, ct) is { } cancel)
            {
                page = "交付库存";
                if (!canceled && !returned)
                {
                    exit = cancel;
                    canceled = true;
                }
            }
            else if (_page.ReadList(frame, ct) is not null) return true;
            else if (ReadDetail(frame, ct) is { } detail)
            {
                page = "角色要求详情";
                if (!returned)
                {
                    exit = detail.Back;
                    returned = true;
                }
            }
            else if (allowStageBack && !returned && !canceled && Sortie?.FindStageBack(frame, ct) is { } stageBack)
            {
                page = "关卡选择";
                // 抬手后可能再次看到旧的选关页。只退一层，再按新画面处理委托详情或列表。
                if (!stageBackSent)
                {
                    exit = stageBack.Region;
                    stageBackSent = true;
                }
            }
            else if (develop is not null && !returned && !canceled && await develop.ReadAsync(frame, ct) is { } layer)
            {
                // 从作品列表进入的补开发会退回作品列表，由宿主核对主页后重新进入基地。
                if (layer.SeriesList) return false;
                page = layer.Page;
                exit = layer.Button;
            }
            else if (_upgrade is not null && !returned && !canceled && !upgradeListBackSent)
            {
                // 先确认页身份，再等待该页的返回箭头。点击后清除身份，旧帧不能触发第二次返回。
                if (upgradePage is null)
                {
                    if (!unitBackSent && _upgrade.OnUnit(frame, ct)) upgradePage = "单位资料";
                    else if (_upgrade.OnList(frame, ct)) upgradePage = "强化列表";
                }
                page = upgradePage ?? "未识别页面";
                if (upgradePage is not null && _upgrade.MatchBack(frame, ct) is { } back)
                {
                    exit = back.Region;
                    if (upgradePage == "单位资料") unitBackSent = true;
                    else upgradeListBackSent = true;
                    upgradePage = null;
                }
            }
            else page = "未识别页面";
            if (exit is { } button)
            {
                await TapAsync(serial, button, ct);
                // 每层仅可退出一次，慢设备上的后续页面各自保留完整等待时间。
                deadline = Environment.TickCount64 + GameTiming.RecognitionTimeoutMs;
            }
        } while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct));
        log.Warn(L.Format($"恢复角色要求列表超时，最后画面：{L.Text(page)}；已取消库存：{canceled}，已点击详情返回：{returned}。"));
        await automation.RecognitionEvidence.SaveContextAsync("character-request-recovery", serial, frame,
            new { step = "恢复角色要求列表", page, methodsClosed, canceled, returned, materialCancelSent, unitBackSent, upgradeListBackSent,
                skipCancelSent = pendingSkip?.CancelSent ?? false, stageBackSent, unlockDismissed, dialogue.SkipIssued });
        return false;
    }

    private async Task ReturnToRequestListAsync(string serial, CancellationToken ct)
    {
        var arrival = await WaitThroughUnlockAsync(serial, frame =>
        {
            if (_page.ReadList(frame, ct) is not null) return new Arrival(ArrivalKind.List);
            return ReadDetail(frame, ct) is { } detail ? new Arrival(ArrivalKind.Detail, detail) : null;
        }, ct) ?? throw Unknown();
        if (arrival.Detail is { } detail) await TapAsync(serial, detail.Back, ct);
    }

    private async Task<bool> FinishReportAsync(string serial, int slot, Func<bool> isCurrent, CancellationToken ct, bool delivering = false)
    {
        var arrival = await FollowDialogueAsync(serial, accepting: null, ct, delivering, isCurrent, slot);
        // 当期领奖已在处理奖励时核对原栏。跨点后新卡可能已经可承接，只凭旧委托的结算计数。
        if (arrival.Settled || !isCurrent()) return arrival.Settled;
        // 整个等待窗口没看到领取结果，保留第二次独立的原栏核对。
        var list = await WaitThroughUnlockAsync(serial, frame =>
            _page.ReadList(frame, ct) is { } state && (!isCurrent() || SlotCleared(state, slot))
                ? state : null, ct) ?? throw Unknown();
        return SlotCleared(list, slot) && isCurrent();
    }

    private static bool SlotCleared(CharacterRequestPage.ListState list, int slot) =>
        slot < list.Count && (list.ActiveMask & (1 << slot)) == 0;

    private TemplateMatchResult? MatchClaimTitle(ScreenImage frame, CancellationToken ct) =>
        MatchLabel(_reward, frame, new(823, 29, 275, 122), ct);

    private TemplateMatchResult? MatchLabel(TemplateImages labels, ScreenImage frame, Roi area, CancellationToken ct) =>
        labels.Match(image => MatchLabel(image, frame, area, ct), ct);

    // 浅色领奖标题和发光的「承接」都容易仅凭亮度误命中。先过原门槛，再在同一落点核对字形。
    private TemplateMatchResult? MatchLabel(ScreenImage image, ScreenImage frame, Roi area, CancellationToken ct)
    {
        var hit = _matcher.Match(frame.Bgra, frame.Width, frame.Height, image.Bgra, image.Width, image.Height,
            RecognitionRegions.MaximumButtonThreshold, area, ct: ct);
        return hit is not null && TemplateMatcher.MatchesFixedTexture(frame, image, hit.Region, .85) ? hit : null;
    }

    // 只在已确认的承接、报告或交付之后推进。角色页优先停止，奖励按钮优先于背景台词。
    private async Task<Arrival> FollowDialogueAsync(string serial, Title? accepting, CancellationToken ct, bool delivering = false, Func<bool>? isCurrent = null, int? reportedSlot = null)
    {
        var reporting = accepting is null;
        var dialogue = new CharacterRequestDialogue();
        bool settled = false;
        var deadline = Environment.TickCount64 + 2 * GameTiming.RecognitionTimeoutMs;
        var closedReward = false;
        var closedWeekly = false;
        var waitingForSlot = false;
        var slotConfirmed = false;
        var detailReturned = false;
        while (Environment.TickCount64 < deadline)
        {
            var budget = (int)Math.Min(GameTiming.RecognitionTimeoutMs, deadline - Environment.TickCount64);
            var state = await WaitThroughUnlockAsync(serial, frame =>
            {
                if (reporting)
                {
                    var claimTitle = MatchClaimTitle(frame, ct);
                    var weeklyTitle = MatchLabel(_weeklyReward, frame, new(801, 329, 314, 103), ct);
                    if (claimTitle is not null || weeklyTitle is not null)
                    {
                        var ok = claimTitle is null ? null : _ok.Match(_matcher, frame, .87, DialogOkArea, ct);
                        var next = weeklyTitle is null ? null :
                            _weeklyNext.Match(_matcher, frame, RecognitionRegions.MaximumButtonThreshold, WeeklyContinueArea, ct)
                            ?? automation.TapToNext.Recognize(frame, ct);
                        var claimReady = !closedReward && ok is not null;
                        var weeklyReady = !closedWeekly && next is not null && WeeklyContinueArea.Contains(next.CenterX, next.CenterY);
                        // 同帧只能授权一个可见动作。过渡帧两组都完整或都不完整时，下一帧重新核对。
                        if (claimReady == weeklyReady) return null;
                        return claimReady ? new Arrival(ArrivalKind.Reward, Button: ok!.Region)
                            : new Arrival(ArrivalKind.WeeklyReward, Button: next!.Region);
                    }
                    // 完成横幅可能遮在角色页标题之上，先推进结算再等待返回。
                    if (!waitingForSlot && (delivering ? _deliveryComplete : _complete).Match(_matcher, frame, .90, new(765, 287, 390, 168), ct) is not null)
                        return new Arrival(ArrivalKind.Advance, Settled: true);
                }
                if (_page.HasTitle(frame, ct))
                {
                    if (_page.ReadList(frame, ct) is { } list)
                    {
                        if (reporting && isCurrent?.Invoke() == true)
                        {
                            // 列表既可能先于领奖出现，也可能在 OK 后先显示旧 RANK，再弹出周奖励。
                            // 留在当前结算阶段，直至同一期原栏已清空，避免漏掉只出现一帧的继续提示。
                            if (!closedReward) return null;
                            waitingForSlot = true;
                            if (reportedSlot is not int index || !SlotCleared(list, index))
                            {
                                slotConfirmed = false;
                                return null;
                            }
                            // 已清空的列表也可能先于周奖励出现，保留原栏状态，再检查是否有领奖遮罩。
                            if (!closedWeekly && !slotConfirmed)
                            {
                                slotConfirmed = true;
                                return null;
                            }
                        }
                        return new Arrival(ArrivalKind.List);
                    }
                    var current = isCurrent?.Invoke() != false;
                    var detail = current && accepting is { } original ? ReadAcceptedDetail(frame, original, ct) : ReadDetail(frame, ct);
                    if (detail is null) return null;
                    if (!current || !reporting)
                        return new Arrival(ArrivalKind.Detail, detail);
                    // 领奖后若落回详情，只能返回一次。旧详情不能授权再次报告或交付。
                    if (closedReward && !detailReturned)
                        return new Arrival(ArrivalKind.ReturnFromDetail, Button: detail.Back);
                    return null;
                }
                // 完成依据是已核实的原栏，标题短暂消失无需重验。打开下一栏前会独立确认列表。
                if (slotConfirmed) return new Arrival(ArrivalKind.ReportConfirmed, Settled: true);
                if (waitingForSlot || detailReturned || dialogue.SkipIssued) return null;
                // 已进入台词或预告阶段；领奖转场时中央可能已出现可点击的道具。
                return new Arrival(ArrivalKind.Advance);
            }, ct, budget, dialogue);
            if (state is null) continue;
            settled |= state.Settled || state.Kind is ArrivalKind.Reward or ArrivalKind.WeeklyReward;
            if (state.Kind is ArrivalKind.List or ArrivalKind.Detail or ArrivalKind.ReportConfirmed)
                return state with { Settled = settled };
            if (state.Kind == ArrivalKind.Reward)
            {
                await TapAsync(serial, state.Button, ct);
                log.Info(L.Text("已确认领取结果并点击 OK。"));
                closedReward = true;
            }
            else if (state.Kind == ArrivalKind.WeeklyReward)
            {
                await TapAsync(serial, state.Button, ct);
                log.Info(L.Text("已确认周奖励并点击 TAP TO NEXT。"));
                closedWeekly = true;
            }
            else if (state.Kind == ArrivalKind.ReturnFromDetail)
            {
                await TapAsync(serial, state.Button, ct);
                detailReturned = true;
            }
            else
            {
                // 1920×1080 下周奖励道具占据中央，卡底约为 y=625。
                await automation.TapAsync(serial, 960, 675, ct);
            }
        }
        // 已等待完整领奖窗口。仅复核本期刚报告的原栏位，未看到领取结果时再由 FinishReportAsync 复核一次。
        if (reporting && reportedSlot is int slot && isCurrent?.Invoke() == true)
        {
            var frame = await automation.CaptureScreenAsync(serial, ct);
            await automation.GlobalScreens.CheckAbnormalScreenAsync(frame, ct);
            if (MatchClaimTitle(frame, ct) is null &&
                MatchLabel(_weeklyReward, frame, new(801, 329, 314, 103), ct) is null &&
                _page.ReadList(frame, ct) is { } list && SlotCleared(list, slot) && isCurrent())
                return new Arrival(ArrivalKind.List, Settled: closedReward);
        }
        throw Unknown();
    }

    // 详情可能先于通讯短暂出现。只有原委托真正可执行的后续动作才能结束承接等待。
    private Detail? ReadAcceptedDetail(ScreenImage frame, Title original, CancellationToken ct)
    {
        var detail = ReadDetail(frame, ct);
        if (detail is null || detail.Title.Kind != original.Kind || detail.Title.SpecialDelivery != original.SpecialDelivery)
            return null;
        var ready = original.Kind switch
        {
            RequestKind.Funding => detail.Action == Control.Deliver,
            RequestKind.UnitDelivery => detail.Action is Control.Deliver or Control.Obtain,
            RequestKind.Development or RequestKind.Strength or RequestKind.Sortie or RequestKind.Capture =>
                detail.Action is Control.Challenge or Control.Report,
            _ => false
        };
        return ready ? detail : null;
    }

    private Detail? ReadDetail(ScreenImage frame, CancellationToken ct)
    {
        if (!_page.HasTitle(frame, ct)) return null;
        var next = _next.Match(_matcher, frame, RecognitionRegions.MaximumButtonThreshold, new(1830, 463, 90, 157), ct);
        if (next is null && _info.Match(_matcher, frame, RecognitionRegions.MaximumButtonThreshold, new(1610, 10, 310, 113), ct) is null) return null;
        var back = _back.Match(_matcher, frame, .90, new Roi(0, 0, 220, 130), ct);
        if (back is null) return null;
        var title = ReadTitle(frame, ct);
        if (title.Kind == RequestKind.ManualSpecialFive)
            return new(Control.None, back.Region, default, title);
        var report = MatchLabel(_report, frame, ActionLabelArea, ct);
        var challenge = MatchLabel(_challenge, frame, ActionLabelArea, ct);
        var deliver = MatchLabel(_deliver, frame, ActionLabelArea, ct);
        var accept = MatchLabel(_acceptLabel, frame, ActionLabelArea, ct);
        var obtain = MatchLabel(_obtain, frame, ActionLabelArea, ct);
        // 活动与未核对的特殊条目只允许返回，不依赖它们是否具有普通委托的动作按钮。
        var actionCount = (obtain is null ? 0 : 1) + (accept is null ? 0 : 1) + (report is null ? 0 : 1) +
            (challenge is null ? 0 : 1) + (deliver is null ? 0 : 1);
        if (title.Kind is RequestKind.Unknown or RequestKind.DeferredSpecial && (next is not null || actionCount == 1))
            return new(Control.None, back.Region, default, title);
        if (actionCount != 1) return null;
        if (obtain is not null)
            return title.Kind is RequestKind.UnitDelivery or RequestKind.Unknown ? new(Control.Obtain, back.Region, obtain.Region, title) : null;
        if (deliver is not null) return new(Control.Deliver, back.Region, deliver.Region, title);
        if (report is not null) return new(Control.Report, back.Region, report.Region, title);
        return challenge is not null ? new(Control.Challenge, back.Region, challenge.Region, title) :
            new(Control.Accept, back.Region, accept!.Region, title);
    }

    // 同帧标题决定后续流程。调度资金跳过立绘；强化、交付机体和开发按角色查表。
    internal Title ReadTitle(ScreenImage frame, CancellationToken ct)
    {
        var badge = _specialLabel.Match(_matcher, frame, .90, new(1290, 150, 385, 75), ct);
        var special = _specialTitle.Match(_matcher, frame, RequestTitleThreshold, new(1150, 230, 670, 76), ct);
        if (badge is not null || special is not null)
        {
            if (badge is null || special is null)
                return new(RequestKind.Unknown, default, SkipReason: L.Text("特殊要求标签与特殊委托标题未同时确认"));
            if (_catalog is null) return new(RequestKind.Unknown, special.Region);
            var number = _catalog.ReadSpecialNumber(frame, special.Region, ct);
            if (number is null)
                return new(RequestKind.DeferredSpecial, special.Region, SkipReason: L.Text("未读到特殊委托编号，无编号活动要求暂不处理"));
            // 5 号委托留给玩家；仅识别编号即可返回，不进入立绘查表及任何交付或补开发路径。
            if (number == 5) return new(RequestKind.ManualSpecialFive, special.Region);
            if (_catalog.ReadSpecialDelivery(frame, number.Value, ct) is {} delivery)
                return new(RequestKind.UnitDelivery, special.Region, delivery);
            return new(RequestKind.Unknown, special.Region, SkipReason: _catalog.FailureReason);
        }
        var area = new Roi(1340, 225, 300, 80);
        if (_fundingTitle.Match(_matcher, frame, RequestTitleThreshold, area, ct) is { } funds) return new(RequestKind.Funding, funds.Region);
        if (_unitTitle.Match(_matcher, frame, RequestTitleThreshold, area, ct) is { } unit) return new(RequestKind.UnitDelivery, unit.Region);
        if (_captureTitle.Match(_matcher, frame, RequestTitleThreshold, area, ct) is { } capture) return new(RequestKind.Capture, capture.Region);
        if (_sortieTitle.Match(_matcher, frame, RequestTitleThreshold, area, ct) is { } sortie) return new(RequestKind.Sortie, sortie.Region);
        if (_developmentTitle.Match(_matcher, frame, RequestTitleThreshold, area, ct) is { } dev) return new(RequestKind.Development, dev.Region);
        if (_strengthTitle.Match(_matcher, frame, RequestTitleThreshold, area, ct) is { } strength) return new(RequestKind.Strength, strength.Region);
        return default;
    }

    private Task TapAsync(string serial, Roi button, CancellationToken ct) =>
        automation.TapAsync(serial, button.CenterX, button.CenterY, ct);
    private async Task<CharacterRequestPage.ListState> WaitForListAsync(string serial, CancellationToken ct,
        Func<CancellationToken, Task<bool>>? retryEntry = null)
    {
        Task<CharacterRequestPage.ListState?> Wait() => WaitThroughUnlockAsync(serial, frame => _page.ReadList(frame, ct), ct);
        var list = await Wait();
        if (list is null && retryEntry is not null && await retryEntry(ct)) list = await Wait();
        return list ?? throw Unknown();
    }

    // 首次进入列表或返回时，解放提示可能覆盖角色卡。在同帧核对弹窗标题与 OK，关闭后用新截图恢复原来的等待。
    private async Task<T?> WaitThroughUnlockAsync<T>(string serial, Func<ScreenImage, T?> observe, CancellationToken ct,
        int timeoutMs = GameTiming.RecognitionTimeoutMs, CharacterRequestDialogue? dialogue = null) where T : class
    {
        dialogue ??= new CharacterRequestDialogue();
        var deadline = Environment.TickCount64 + timeoutMs;
        var dismissed = false;
        while (true)
        {
            var remaining = (int)(deadline - Environment.TickCount64);
            if (remaining <= 0) return null;
            var state = await FirstAsync<UnlockOrPage<T>>(serial, frame =>
            {
                if (_unlockTitle.Match(_matcher, frame, .90, new Roi(820, 50, 280, 90), ct) is not null)
                {
                    if (dismissed) return null;
                    var ok = _ok.Match(_matcher, frame, .87, DialogOkArea, ct);
                    return ok is null ? null : new(ok.Region, null);
                }
                return observe(frame) is { } page ? new(null, page) : null;
            }, ct, remaining, dialogue);
            if (state?.Ok is not { } button) return state?.Page;
            await TapAsync(serial, button, ct);
            log.Info(L.Text("已点击新角色解放提示的 OK，继续检查角色要求。"));
            dismissed = true;
        }
    }
    private static bool HasResolvedTitle(Detail detail) =>
        detail.Title.Kind is not (RequestKind.Unknown or RequestKind.DeferredSpecial);

    // 标题、立绘和进度可分帧加载。每次用新截图重新核对整项，不拼接不同帧的角色与按钮。
    // 超时只交还最后一帧的未完成状态，让调用方沿用具体失败原因或无编号活动的跳过路径。
    private async Task<T?> WaitForRequestDataAsync<T>(string serial, Func<ScreenImage, T?> read,
        Func<T, bool> ready, CancellationToken ct) where T : class
    {
        T? last = null;
        var complete = await FirstAsync(serial, frame =>
        {
            last = read(frame);
            return last is not null && ready(last) ? last : null;
        }, ct, 30_000, new CharacterRequestDialogue());
        return complete ?? last;
    }

    private Task<T?> FirstAsync<T>(string serial, Func<ScreenImage, T?> observe, CancellationToken ct,
        int timeoutMs = GameTiming.RecognitionTimeoutMs, CharacterRequestDialogue? dialogue = null) where T : class =>
        StableObservation.FirstAsync<T>(async () =>
        {
            var frame = await automation.CaptureScreenAsync(serial, ct);
            // 承接后详情可能先露出一帧，随后通讯才出现。读委托资料和等列表时同样需要拦住遮罩。
            if (dialogue?.Observe(frame, ct) is not { } panel) return observe(frame);
            if (panel.Skip is { } button)
            {
                await TapAsync(serial, button, ct);
                log.Info(L.Text("已确认角色通讯，点击略过后重新核对页面。"));
            }
            return null;
        }, timeoutMs, ct);
    private static InvalidOperationException Unknown() => new(L.Text("未能核对角色要求或报告后的页面，已停止本轮。"));
}
