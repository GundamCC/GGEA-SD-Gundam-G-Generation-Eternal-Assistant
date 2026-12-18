using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Logging;
using GGEA.App.Localization;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>
/// 收获战舰的结果状态。
/// </summary>
public enum BattleshipHarvestStatus
{
    /// <summary>已成功点击回收并关闭结果弹窗。</summary>
    Success,

    /// <summary>初次或独立重新进入巡航时确认无可回收项，未据此推断奖励到账。</summary>
    NotReady,

    /// <summary>等待按钮状态超时。</summary>
    Timeout,
}

/// <summary>
/// 收获战舰结果。
/// </summary>
public sealed record BattleshipHarvestResult(BattleshipHarvestStatus Status, string Message)
{
    /// <summary>流程是否正常结束；出航中无法回收属于可预期的安全略过，不计为失败。</summary>
    public bool Completed => Status is BattleshipHarvestStatus.Success or BattleshipHarvestStatus.NotReady;

    /// <summary>本次是否实际完成了战舰回收。</summary>
    public bool Success => Status == BattleshipHarvestStatus.Success;

    public static BattleshipHarvestResult Ok(string message)
        => new(BattleshipHarvestStatus.Success, message);

    public static BattleshipHarvestResult NotReady(string message)
        => new(BattleshipHarvestStatus.NotReady, message);

    public static BattleshipHarvestResult TimedOut(string message)
        => new(BattleshipHarvestStatus.Timeout, message);
}

/// <summary>
/// 个人基地服务：从主界面进入基地并执行战舰回收或角色要求。
/// 流程：进入个人基地 → 查找“蓝色亮边六边形”战舰区域（找不到则拖动画面）→
/// 点击战舰 → 等待右下角固定位置的“全部回收” → 点击 → 关闭结果弹窗（OK）。
/// 若“全部回收”为暗灰色（战舰出航中），则视为暂不可回收，安全跳过不做点击。
/// </summary>
public sealed class PersonalBaseService
{
    private readonly AutomationService _automation;
    private readonly BattleshipLocator _battleshipLocator;
    private readonly IGgeaLog _log;
    internal RecognitionEvidence? HarvestEvidence { get; init; }
    private const string MapTitle = "resources/templates/base/title_personal_base.png";
    private const string CruiseTitle = "resources/templates/base/battleship_cruise/title_cruise.png";
    private const string BackArrow = "resources/templates/stage/history_back.png";
    private static readonly Roi MapTitleArea = new(28, 4, 289, 89), CruiseTitleArea = new(199, 4, 309, 91),
        BackArea = new(0, 0, 205, 110);

    public PersonalBaseService(
        AutomationService automation,
        BattleshipLocator battleshipLocator,
        IGgeaLog log)
    {
        _automation = automation;
        _battleshipLocator = battleshipLocator;
        _log = log;
    }

    /// <summary>从已确认的主界面进入个人基地，复核地图入口后交给本轮的角色栏位流程。</summary>
    public async Task<int> AcceptCharacterRequestsAsync(string serial, UiLayout mainLayout, CancellationToken ct = default) =>
        (await RunCharacterRequestsAsync(serial, mainLayout, null, ct)).Accepted;

    public Task<CharacterRequestResult> RunCharacterRequestsAsync(string serial, UiLayout mainLayout, OnnxTextRecognizer? ocr,
        CancellationToken ct = default, DeliveryProtection? protection = null, DevelopRequest? development = null,
        SortieRequestService? sortie = null, bool fromHarvest = false, Action<string>? notifyManualRequest = null,
        Func<string, CancellationToken, Task<bool>>? recoverMain = null,
        Func<string, CancellationToken, Task<bool>>? openViaMission = null) =>
        Task.Run(async () =>
        {
            async Task<bool> RetryFromBaseAsync(CancellationToken token)
            {
                if (recoverMain is null || !await recoverMain(serial, token)) return false;
                _log.Info(L.Text("未能通过使命进入角色要求，已回到主页，改从个人基地进入。"));
                await OpenRequestsAsync(serial, mainLayout, token);
                return true;
            }

            async Task<bool> OpenFromHomeAsync(string device, CancellationToken token)
            {
                if (openViaMission is not null)
                {
                    if (await openViaMission(device, token)) return true;
                    if (!await RetryFromBaseAsync(token)) throw new InvalidOperationException(L.Text("未确认使命页"));
                    return false;
                }
                await OpenRequestsAsync(device, mainLayout, token);
                return false;
            }

            using var service = new CharacterRequestService(_automation, _log, ocr, protection, development)
            {
                ReopenRequestList = recoverMain is null ? null : async (device, token) =>
                {
                    if (!await recoverMain(device, token)) return false;
                    await OpenFromHomeAsync(device, token);
                    return true;
                },
                NotifyManualRequest = notifyManualRequest,
                Sortie = sortie,
                RestockFromMethods = development is null || ocr is null ? null : (device, offer, isCurrent, token) =>
                    new DeliveryDevelopmentService(_automation, _log, ocr)
                        .FromMethodsAsync(device, offer, protection ?? new(), development with { IsRequestCurrent = isCurrent }, token),
                RestockFromList = development is null || ocr is null ? null : async (device, target, isCurrent, token) =>
                {
                    var production = new DeliveryDevelopmentService(_automation, _log, ocr);
                    var made = await production.TryProduceAsync(device, target, development with { IsRequestCurrent = isCurrent }, token);
                    await OpenRequestsAsync(device, mainLayout, token);
                    return made;
                }
            };
            bool viaMission = false;
            if (fromHarvest) await OpenRequestsAsync(serial, mainLayout, ct, fromHarvest: true);
            else viaMission = await OpenFromHomeAsync(serial, ct);
            return await service.RunFromListAsync(serial, ct, viaMission ? RetryFromBaseAsync : null);
        }, ct);

    // 开发作品列表和主界面都带底部导航，从已核对的页面重新进入个人基地。
    internal async Task OpenRequestsAsync(string serial, UiLayout mainLayout, CancellationToken ct, bool fromHarvest = false)
    {
        ScreenImage? map = null;
        if (fromHarvest) map = await ConfirmBaseMapAsync(serial, BaseEntry.Cruise, ct);
        else
        {
            var navBase = mainLayout.Require("navBase", "主界面布局缺少 navBase 锚点");
            await _automation.TapAsync(serial, navBase.CenterX, navBase.CenterY, ct);
            await Task.Delay(GameTiming.RecognitionIntervalMs, ct);
        }
        var entry = await _battleshipLocator.FindCharacterRequestsWithPanAsync(serial,
            maxDrags: fromHarvest ? 1 : 16, ct: ct, fromHarvest: fromHarvest, initial: map);
        if (entry is not null)
        {
            // 定位器已经在当前视野确认入口。
            await _automation.TapAsync(serial, entry.CenterX, entry.CenterY, ct);
            return;
        }
        throw new InvalidOperationException(L.Text("未能确认个人基地的角色要求入口。"));
    }

    private sealed record BaseView(ScreenImage Frame, Roi? Back);

    // 双向交接都只在原页面点一次返回。确认个人基地地图后才允许定位和拖动。
    private async Task<ScreenImage> ConfirmBaseMapAsync(string serial, BaseEntry entry, CancellationToken ct)
    {
        var (source, failure, evidence) = entry switch
        {
            BaseEntry.Requests => ("角色要求列表", L.Text("未能确认角色要求已返回个人基地。"), "cruise-from-requests"),
            BaseEntry.Cruise => ("战舰巡航详情", L.Text("未能确认战舰巡航已返回个人基地。"), "character-request-cruise"),
            BaseEntry.HomeAfterRequests => ("主页", L.Text("未能确认已进入个人基地地图。"), "cruise-from-home"),
            _ => throw new ArgumentOutOfRangeException(nameof(entry))
        };
        if (!File.Exists(ConfigService.ResolvePath(MapTitle)) ||
            entry == BaseEntry.Cruise && !File.Exists(ConfigService.ResolvePath(CruiseTitle)))
            throw new InvalidOperationException(failure);
        var map = new TemplateImages(MapTitle, includeLowResolution: true);
        var cruise = entry == BaseEntry.Cruise ? new TemplateImages(CruiseTitle, includeLowResolution: true) : null;
        using var requests = entry == BaseEntry.Requests ? new CharacterRequestPage(_automation.GlobalScreens.TextOcr) : null;
        var back = new TemplateImages(BackArrow, includeLowResolution: true);
        var commonBack = requests is null ? null : new TemplateImages("resources/templates/common/back.png");
        var matcher = new TemplateMatcher();
        ScreenImage? lastFrame = null;
        string lastPage = "";
        void Page(string page)
        {
            if (page == lastPage) return;
            lastPage = page;
            _log.Info($"{source}返回基地：{page}");
        }
        async Task<BaseView?> Observe(bool allowBack)
        {
            var frame = await _automation.CaptureScreenAsync(serial, ct);
            lastFrame = frame;
            var mapTitle = map.Match(matcher, frame, .90, MapTitleArea, ct);
            if (mapTitle is not null)
            {
                Page("个人基地地图");
                return new BaseView(frame, null);
            }
            if (!allowBack)
            {
                Page("返回后等待个人基地地图");
                return null;
            }
            // 委托详情与列表共用标题，必须由列表自身的栏位证据确认可以离开。
            if (requests is not null ? requests.ReadList(frame, ct) is null :
                cruise!.Match(matcher, frame, .90, CruiseTitleArea, ct) is null)
            {
                Page($"未识别{source}或基地地图");
                return null;
            }
            var button = commonBack?.Match(matcher, frame, .90, new(0, 0, 220, 130), ct)
                ?? back.Match(matcher, frame, .90, BackArea, ct);
            Page(button is null ? $"{source}，未识别返回按钮" : $"{source}，已识别返回按钮");
            return button is null ? null : new BaseView(frame, button.Region);
        }
        Task<BaseView?> Wait(bool allowBack) => StableObservation.FirstAsync(
            () => Observe(allowBack), GameTiming.RecognitionTimeoutMs, ct);
        // 隔着其他任务时已从主页点过基地入口，旧帧上的返回箭头不可用。
        var initial = await Wait(entry != BaseEntry.HomeAfterRequests);
        if (initial is not null)
        {
            if (initial.Back is not { } button) return initial.Frame;
            await _automation.TapAsync(serial, button.CenterX, button.CenterY, ct);
            _log.Info($"{source}：已发送返回点击 ({button.CenterX},{button.CenterY})");
            lastPage = "";
            if (await Wait(false) is { } arrived) return arrived.Frame;
        }
        ct.ThrowIfCancellationRequested();
        if (lastFrame is not null)
            await _automation.RecognitionEvidence.SaveContextAsync(evidence, serial, lastFrame,
                new { step = initial is null && entry != BaseEntry.HomeAfterRequests ? $"确认{source}和返回按钮或基地地图" : "确认个人基地地图", page = lastPage });
        throw new InvalidOperationException(failure);
    }

    /// <summary>
    /// 收获战舰（完成每日任务“于战舰巡航中获得20AP”）。
    /// </summary>
    /// <param name="serial">设备序列号。</param>
    /// <param name="mainLayout">主界面布局（用于个人基地入口 navBase）。</param>
    /// <param name="baseLayout">个人基地布局（全部回收、结果 OK）。</param>
    /// <param name="battleshipTemplatePath">蓝色亮边六边形战舰模板。</param>
    /// <param name="battleshipMaskPath">可选战舰模板遮罩；为空表示不使用遮罩。</param>
    /// <param name="recycleTemplatePath">可用状态的“全部回收”模板。</param>
    /// <param name="recycleDisabledTemplatePath">不可用（暗灰）状态的“全部回收”模板。</param>
    /// <param name="okTemplatePath">结果弹窗 OK 模板。</param>
    /// <param name="maxDrags">查找战舰区域时的最大拖动次数。</param>
    /// <param name="dragDurationMs">每次拖动的时长。</param>
    /// <param name="stepDelayMs">点击后的页面切换等待时长。</param>
    /// <param name="networkSettleDelayMs">点击战舰后等待网络请求加载完成的稳定时长。</param>
    /// <param name="waitTimeoutMs">等待按钮状态出现的总超时。</param>
    /// <param name="threshold">模板匹配置信度阈值。</param>
    /// <returns>收获结果（成功 / 暂不可回收 / 超时）。</returns>
    public Task<BattleshipHarvestResult> HarvestBattleshipAsync(
        string serial,
        UiLayout mainLayout,
        UiLayout baseLayout,
        string battleshipTemplatePath,
        string? battleshipMaskPath,
        string recycleTemplatePath,
        string recycleDisabledTemplatePath,
        string okTemplatePath,
        int maxDrags = 16,
        int dragDurationMs = 700,
        int stepDelayMs = 2500,
        int networkSettleDelayMs = 3000,
        int waitTimeoutMs = 30000,
        double threshold = 0.85,
        CancellationToken ct = default,
        int pollIntervalMs = GameTiming.RecognitionIntervalMs,
        bool fromRequests = false, bool preferWest = false)
        // 截图可能同步完成；将整段识别调度到线程池，避免全屏匹配占用 WPF 消息循环。
        => Task.Run(async () =>
    {
        var navBase = mainLayout.Require("navBase", "主界面布局缺少 navBase 锚点");
        var claimAll = baseLayout.Require("claimAll", "个人基地布局缺少 claimAll 锚点");

        ScreenImage? map = null;
        if (fromRequests) map = await ConfirmBaseMapAsync(serial, BaseEntry.Requests, ct);
        else
        {
            _log.Info($"进入个人基地: ({navBase.CenterX}, {navBase.CenterY})");
            await _automation.TapAsync(serial, navBase.CenterX, navBase.CenterY, ct);
            if (preferWest) map = await ConfirmBaseMapAsync(serial, BaseEntry.HomeAfterRequests, ct);
            else await Task.Delay(stepDelayMs, ct);
        }

        // 2. 查找“蓝色亮边六边形”战舰区域；个人基地可拖动，未找到时自动拖动重试
        var battleship = await _battleshipLocator.FindWithPanAsync(
            serial,
            battleshipTemplatePath,
            battleshipMaskPath,
            maxDrags,
            dragDurationMs,
            threshold,
            ct, preferWest: fromRequests || preferWest, initial: map);
        if (battleship is null)
        {
            _log.Warn("未找到战舰区域，收获战舰失败");
            return BattleshipHarvestResult.TimedOut(L.Text("未找到战舰区域"));
        }

        _log.Info($"点击战舰区域: ({battleship.CenterX},{battleship.CenterY})");
        await _automation.TapAsync(serial, battleship.CenterX, battleship.CenterY, ct);

        // 网络请求期间按钮可能尚未渲染，先等加载稳定再开始轮询。
        await Task.Delay(Math.Max(0, networkSettleDelayMs), ct);

        return await ObserveHarvestAsync(serial, claimAll.Roi, battleshipTemplatePath, battleshipMaskPath,
            recycleTemplatePath, recycleDisabledTemplatePath, okTemplatePath, waitTimeoutMs, threshold, pollIntervalMs, ct);
    }, ct);

    private enum HarvestStep { Initial, Receipt, Returning, Dock, Reopening, Review }

    /// <summary>仅初次进入允许回收。没有回执时，退出并重新进入巡航最多一次，复核只读，不推断到账数量。</summary>
    private async Task<BattleshipHarvestResult> ObserveHarvestAsync(string serial, Roi claimRoi,
        string shipPath, string? maskPath, string recyclePath, string disabledPath, string okPath,
        int waitTimeoutMs, double threshold, int pollIntervalMs, CancellationToken ct)
    {
        var matcher = new TemplateMatcher();
        var enabled = new TemplateImages(recyclePath);
        var disabled = new TemplateImages(disabledPath, includeLowResolution: true);
        var ok = new TemplateImages(okPath, includeLowResolution: true);
        var step = HarvestStep.Initial;
        var deadline = _automation.ActiveTickCount + waitTimeoutMs;
        long? disabledReadyAt = null;
        var awaitingOkDisappear = false;
        var observations = 0;
        var lastObservation = "";
        var interval = Math.Min(pollIntervalMs, GameTiming.ConfirmationIntervalMs);
        ScreenImage screen;
        using var dock = new ProgressTemplateMatcher();
        TemplateImages? cruise = null, map = null;

        // 灰色按钮整体很暗，纯深色过渡帧也能通过灰度差阈值。用同一帧、同一位置的文字和边框结构排除空帧。
        bool IsDisabled(ScreenImage frame) =>
            disabled.Match(matcher, frame, threshold, claimRoi, ct) is { } hit &&
            disabled.MatchesTitle(frame, hit.Region, threshold, ct);

        // 没有当前语言的巡航标题时只允许正常确认奖励，不能凭通用箭头退出未知页面。
        TemplateMatchResult? ReviewBack(ScreenImage frame)
        {
            if (!File.Exists(ConfigService.ResolvePath(CruiseTitle)) ||
                !File.Exists(ConfigService.ResolvePath(MapTitle)) ||
                !File.Exists(ConfigService.ResolvePath(BackArrow))) return null;
            cruise = new(CruiseTitle, includeLowResolution: true);
            if (cruise.Match(matcher, frame, .90, CruiseTitleArea, ct) is null) return null;
            map = new(MapTitle, includeLowResolution: true);
            return new TemplateImages(BackArrow, includeLowResolution: true).Match(matcher, frame, .90, BackArea, ct);
        }
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var captureStarted = _automation.ActiveTickCount;
            screen = await _automation.CaptureScreenAsync(serial, ct);
            observations++;
            var reward = ok.Match(matcher, screen, threshold,
                RecognitionRegions.Resolve(RecognitionRegion.BottomButtons, screen.Width, screen.Height), ct);
            if (reward is not null)
            {
                lastObservation = "奖励 OK 仍可见";
                // 返回途中未确认弹窗归属，禁止以通用 OK 代替巡航回执。
                if (!awaitingOkDisappear && step is HarvestStep.Initial or HarvestStep.Receipt or HarvestStep.Review)
                {
                    await _automation.GlobalScreens.CheckAbnormalScreenAsync(screen, ct);
                    await _automation.TapAsync(serial, reward.CenterX, reward.CenterY, ct);
                    _log.Info("检测到基地奖励弹窗，已点击 OK，等待关闭后重新检查战舰状态");
                    awaitingOkDisappear = true;
                    disabledReadyAt = null;
                    if (step != HarvestStep.Initial) deadline = _automation.ActiveTickCount + waitTimeoutMs;
                    continue;
                }
            }
            else if (awaitingOkDisappear && step != HarvestStep.Initial)
            {
                // 过渡空帧也会让 OK 消失。见到巡航操作区后才确认奖励窗口已退出。
                if (enabled.Match(matcher, screen, threshold, claimRoi, ct) is not null ||
                    IsDisabled(screen))
                    return BattleshipHarvestResult.Ok(L.Text("已回收战舰并确认奖励弹窗关闭"));
                lastObservation = "奖励 OK 消失，未确认巡航操作区";
            }
            else if (step is HarvestStep.Returning or HarvestStep.Dock)
            {
                // 明确离开巡航后才定位舰坞。地图标题和入口允许不同帧出现，不沿用上次点击位置。
                if (step == HarvestStep.Returning && map!.Match(matcher, screen, .90, MapTitleArea, ct) is not null)
                    step = HarvestStep.Dock;
                lastObservation = step == HarvestStep.Returning ? "等待个人基地地图" : "已返回地图，未定位舰坞";
                if (step == HarvestStep.Dock && dock.Match(screen, shipPath,
                        new(0, 0, screen.Width, screen.Height), threshold, ct, maskPath) is { } ship)
                {
                    await _automation.GlobalScreens.CheckAbnormalScreenAsync(screen, ct);
                    await _automation.TapAsync(serial, ship.CenterX, ship.CenterY, ct);
                    step = HarvestStep.Reopening;
                    continue;
                }
            }
            else
            {
                awaitingOkDisappear = false;
                if (step == HarvestStep.Reopening && cruise!.Match(matcher, screen, .90, CruiseTitleArea, ct) is not null)
                    step = HarvestStep.Review;
                if (step == HarvestStep.Reopening)
                {
                    lastObservation = "等待重新进入战舰巡航";
                }
                else if (enabled.Match(matcher, screen, threshold, claimRoi, ct) is { } button)
                {
                    lastObservation = "全部回收可用";
                    disabledReadyAt = null;
                    if (step == HarvestStep.Initial)
                    {
                        await _automation.TapAsync(serial, button.CenterX, button.CenterY, ct);
                        _log.Info($"已点击全部回收 ({button.CenterX},{button.CenterY})，等待奖励弹窗");
                        step = HarvestStep.Receipt;
                        deadline = _automation.ActiveTickCount + waitTimeoutMs;
                        // 回执可能只出现一帧，不能把网络等待和普通轮询间隔叠加在第一次取帧之前。
                        continue;
                    }
                }
                else if (IsDisabled(screen))
                {
                    lastObservation = "全部回收为灰色";
                    if (step == HarvestStep.Receipt)
                    {
                        // 请求处理中也会变灰。先保留完整的回执等待期，之后只允许按当前帧退出已确认的巡航页。
                        if (await GameTiming.WaitForNextObservationAsync(deadline, interval, ct, _automation.ActiveTickCount))
                            continue;
                        if (ReviewBack(screen) is { } arrow)
                        {
                            await _automation.GlobalScreens.CheckAbnormalScreenAsync(screen, ct);
                            await _automation.TapAsync(serial, arrow.CenterX, arrow.CenterY, ct);
                            _log.Info(L.Text("未看到回收奖励，返回个人基地重新核对巡航状态，不重复回收。"));
                            step = HarvestStep.Returning;
                            deadline = _automation.ActiveTickCount + Math.Min(waitTimeoutMs, GameTiming.RecognitionTimeoutMs);
                            continue;
                        }
                        lastObservation = "全部回收为灰色，未同时确认巡航页和返回按钮";
                        break;
                    }
                    else
                    {
                        // 初次进入和重新进入都给迟到的奖励留出时间；灰色状态本身不能证明已到账。
                        disabledReadyAt ??= _automation.ActiveTickCount + Math.Min(GameTiming.ConfirmationIntervalMs, waitTimeoutMs / 3);
                        if (captureStarted >= disabledReadyAt.Value)
                        {
                            if (step == HarvestStep.Review)
                            {
                                await _automation.GlobalScreens.CheckAbnormalScreenAsync(screen, ct);
                                return BattleshipHarvestResult.NotReady(L.Text("重新进入战舰巡航后已无可回收项，未确认奖励到账。"));
                            }
                            return BattleshipHarvestResult.NotReady(L.Text("战舰出航中，暂不可回收"));
                        }
                    }
                }
                else lastObservation = "未识别到奖励 OK 或全部回收按钮";
            }
            if (!await GameTiming.WaitForNextObservationAsync(deadline, interval, ct, _automation.ActiveTickCount)) break;
        }

        ct.ThrowIfCancellationRequested();
        var message = awaitingOkDisappear ? L.Text("已点击基地奖励 OK，未确认恢复巡航画面。") : step switch
        {
            HarvestStep.Initial => L.Text("未确认全部回收按钮状态，未发送回收。"),
            HarvestStep.Receipt => L.Text("已点击全部回收，未确认奖励结果。"),
            HarvestStep.Returning => L.Text("回收结果待核对，未确认返回个人基地。"),
            HarvestStep.Dock => L.Text("回收结果待核对，返回基地后未找到战舰。"),
            HarvestStep.Reopening => L.Text("回收结果待核对，未确认重新进入战舰巡航。"),
            _ => L.Text("重新进入战舰巡航后仍无法确认回收结果，未重复回收。")
        };
        _log.Warn($"战舰回收超时：{message} 最后观察：{lastObservation}，共 {observations} 帧。");
        await (HarvestEvidence ?? _automation.RecognitionEvidence).SaveContextAsync("battleship-harvest", serial, screen,
            new { step = step.ToString(), recycleClicked = step != HarvestStep.Initial, awaitingOkDisappear,
                reentered = step is HarvestStep.Reopening or HarvestStep.Review, lastObservation, observations, claimRoi, threshold });
        return BattleshipHarvestResult.TimedOut(message);
    }
}
