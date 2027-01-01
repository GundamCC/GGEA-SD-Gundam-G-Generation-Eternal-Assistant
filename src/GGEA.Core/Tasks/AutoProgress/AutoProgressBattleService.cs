using GGEA.App.Localization;
using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>完成仅表示已走完结算；返回主界面/主要关卡时明确要求重入作品，选关页则原地继续。</summary>
public sealed record AutoProgressBattleResult(bool Completed, string Message, bool NeedsWorkNavigation = false,
    bool ResumeRequested = false)
{
    // 送出出击后的重新选关必须核对原关，不能与尚未点击时的导航重试共享消费权限。
    internal bool VerifyAfterSortie { get; init; }
    internal bool KeepScreen { get; init; }
}

/// <summary>推图准备、出击前空槽检查与编制恢复桥接；复用原流程处理弹窗、取消、下载及战斗。</summary>
public sealed class AutoProgressBattleService
{
    private readonly AutomationService _automation;
    private readonly AutoFormationService _formation;
    private readonly string _preparationTemplate;
    private readonly string? _directSortieTemplate;
    private readonly string? _watchTemplate;
    private readonly string? _executeTemplate;
    private readonly StageEntryButtonRecognizer _entryButtons = new();
    private static readonly Roi EntryRoi = new(1470, 754, 450, 326);
    // 观看与 GUEST 出击确认共用底部 320 像素区域，不改变其他流程的底部通用按钮区域。
    private static readonly Roi ExecuteRoi = new(0, 760, 1920, 320);
    // 三个布尔参数分别为允许空位、允许地形不适和本关是否从观看进入；状态仅随本关传递。
    private readonly Func<WorkStageKind, bool, bool, bool, ScreenImage?, CancellationToken, Task<SortieFlowResult>> _executeSortie;

    /// <summary>战斗入口以可等待函数注入，测试可覆盖弹窗重入与有限重试而不运行真实战斗。</summary>
    public AutoProgressBattleService(AutomationService automation, AutoFormationService formation,
        string preparationTemplate, Func<WorkStageKind, bool, bool, CancellationToken, Task<SortieFlowResult>> executeSortie,
        string? directSortieTemplate = null, string? watchTemplate = null, string? executeTemplate = null)
        : this(automation, formation, preparationTemplate,
            (kind, empty, terrain, watch, token) => executeSortie(kind, empty, terrain, token),
            directSortieTemplate, watchTemplate, executeTemplate) { }

    /// <summary>将实际观看入口传给本关流程，避免普通出击误触发跳过后的执行确认。</summary>
    public AutoProgressBattleService(AutomationService automation, AutoFormationService formation,
        string preparationTemplate, Func<WorkStageKind, bool, bool, bool, CancellationToken, Task<SortieFlowResult>> executeSortie,
        string? directSortieTemplate = null, string? watchTemplate = null, string? executeTemplate = null)
        : this(automation, formation, preparationTemplate,
            (kind, empty, terrain, watch, _, token) => executeSortie(kind, empty, terrain, watch, token),
            directSortieTemplate, watchTemplate, executeTemplate) { }

    /// <summary>仅首次从已核实的挑战节点进入准备页时，向本轮出击传递点击前的编队画面。</summary>
    internal AutoProgressBattleService(AutomationService automation, AutoFormationService formation,
        string preparationTemplate, Func<WorkStageKind, bool, bool, bool, ScreenImage?, CancellationToken, Task<SortieFlowResult>> executeSortie,
        string? directSortieTemplate = null, string? watchTemplate = null, string? executeTemplate = null)
    {
        _automation = automation;
        _formation = formation;
        _preparationTemplate = preparationTemplate;
        _executeSortie = executeSortie;
        _directSortieTemplate = directSortieTemplate;
        _watchTemplate = watchTemplate;
        _executeTemplate = executeTemplate;
    }

    /// <summary>在出击前检查当前策略所需素材，不能等到已经出击后才发现无法取消或编制。</summary>
    public void Validate(AutoProgressSettings settings)
    {
        var template = ImageCodec.DecodePng(File.ReadAllBytes(_preparationTemplate));
        if (template.Width > 450 || template.Height > 326)
            throw new InvalidOperationException(L.Text("出击准备模板超出指定的右下角识别区域。"));
        if (_directSortieTemplate is not null)
        {
            var direct = ImageCodec.DecodePng(File.ReadAllBytes(_directSortieTemplate));
            if (direct.Width > 450 || direct.Height > 326)
                throw new InvalidOperationException(L.Text("直接出击模板超出指定的右下角识别区域。"));
        }
        _formation.Validate(settings.Snapshot());
        if ((_watchTemplate is null) != (_executeTemplate is null))
            throw new InvalidOperationException(L.Text("观看入口必须同时提供观看和执行按钮素材。"));
        if (_watchTemplate is not null)
        {
            _entryButtons.Validate(_preparationTemplate, EntryRoi);
            if (_directSortieTemplate is not null) _entryButtons.Validate(_directSortieTemplate, EntryRoi);
            _entryButtons.Validate(_watchTemplate, EntryRoi);
            _entryButtons.Validate(_executeTemplate!, ExecuteRoi);
        }
    }

    /// <summary>编号可未知；以当前右下角真实准备、出击或观看按钮授权入口，不使用节点坐标点击。</summary>
    public async Task<AutoProgressBattleResult> RunAsync(string serial, AutoProgressSettings settings, WorkStageKind kind,
        Action<string> report, CancellationToken ct, bool preparationAlreadyOpened = false, AutoFormationSession? initialFormation = null)
    {
        settings = settings.Snapshot();
        // 主线 EXPERT 的两个系列栏共用系列部队权限。仅限制当前关的快照，保留普通关和挑战的独立权限。
        if (kind == WorkStageKind.Expert)
        {
            settings.AdjustFreeTeam = false;
            settings.Normalize();
        }
        var wait = new WaitOptions { Roi = EntryRoi, Threshold = 0.90,
            TimeoutMs = GameTiming.RecognitionTimeoutMs, PollIntervalMs = GameTiming.RecognitionIntervalMs };
        var directEntry = false;
        var watchEntry = false;
        // 强敌的挑战按钮已进入准备页；仍由 PrepareForSortieAsync 复核准备页和编制。
        if (!preparationAlreadyOpened)
        {
            var hardPreparation = kind is WorkStageKind.Hard or WorkStageKind.Expert && _watchTemplate is not null;
            var offer = hardPreparation && !_formation.IsChallenge ? new SeriesCompleteOffer() : null;
            report(L.Text("正在确认本关入口…"));
            var entry = await _automation.WaitForImageAsync(serial, L.Text("出击准备、出击或观看入口"), wait, ct,
                matchTarget: async (screen, token) =>
                {
                    directEntry = false;
                    watchEntry = false;
                    if (offer is not null && await offer.HandleAsync(serial, screen, _automation, token)) return null;
                    var preparation = hardPreparation
                        ? await Task.Run(() => _entryButtons.MatchBlueLabel(screen, _preparationTemplate, EntryRoi, wait.Threshold, token), token)
                        : await MatchEntryAsync(screen, _preparationTemplate, wait, token);
                    var direct = _directSortieTemplate is null ? null
                        : await MatchEntryAsync(screen, _directSortieTemplate, wait, token);
                    if (preparation is not null && direct is not null)
                    {
                        // 灰度匹配可能让同一按钮同时命中两张近似素材；仅允许位置一致且分差明确的最佳入口。
                        // 不同位置出现两个按钮或分数接近时保持未知，不能误把进入准备页视为已经出击。
                        if (Math.Abs(preparation.CenterX - direct.CenterX) > 20 ||
                            Math.Abs(preparation.CenterY - direct.CenterY) > 20 ||
                            Math.Abs(preparation.Confidence - direct.Confidence) < 0.03)
                            return null;
                        if (preparation.Confidence > direct.Confidence) return preparation;
                    }
                    directEntry = direct is not null;
                    if ((direct ?? preparation) is { } preferred)
                        return preferred;
                    // 两个常规入口均未命中后才检测观看；常规入口歧义也不能改成观看点击。
                    var watch = _watchTemplate is null ? null : await MatchEntryAsync(screen, _watchTemplate, wait, token);
                    watchEntry = watch is not null;
                    return watch;
                });
            if (entry is null) return new(false, L.Text("关卡入口尚未就绪或画面仍在变化，已停止本关，请检查游戏画面。"));
            if (offer?.CloseSent == true)
                return new(false, L.Text("关闭系列完成奖励包后仍在选关页，需重新确认当前关卡。"), ResumeRequested: true);
            report(watchEntry ? L.Text("已识别观看入口，点击观看并等待底部执行按钮…")
                : directEntry ? L.Text("已识别关卡直接出击入口，点击出击并检查执行确认…") : L.Text("已识别出击准备入口，进入准备页检查部队…"));
            await _automation.TapAsync(serial, entry.CenterX, entry.CenterY, ct);
            // GUEST 入口同样先弹出执行确认；仅点击出击不能交给战斗循环，否则会停在确认弹窗。
            // 无确认模板的旧调用方保留原注入契约，产品入口始终同时提供观看与执行模板。
            if (watchEntry || directEntry && _executeTemplate is not null)
            {
                var executeWait = wait with { Roi = ExecuteRoi, TimeoutMs = GameTiming.ReceiptWindow(GameTiming.ShortRecognitionTimeoutMs), AllowGlobalContinuation = false };
                var entryName = watchEntry ? L.Text("观看") : L.Text("直接出击");
                var execute = await _automation.WaitForImageAsync(serial, L.Format($"{entryName}后的执行按钮"), executeWait, ct,
                    matchTarget: (screen, token) => MatchEntryAsync(screen, _executeTemplate!, executeWait, token));
                if (execute is null) return new(false, L.Format($"{entryName}后未识别到底部 320 像素区域的执行按钮，已停止本关。"));
                report(L.Text("已识别底部执行按钮，点击后检查下载并继续关卡流程…"));
                await _automation.TapAsync(serial, execute.CenterX, execute.CenterY, ct);
            }
            if (directEntry || watchEntry)
            {
                // GUEST 等直接出击关卡没有玩家编制页，不点击部队标签，也不尝试修改预设阵容。
                var directResult = await _executeSortie(kind,
                    settings.EmptySlotAction == FormationIssueAction.ContinueSortie,
                    settings.TerrainAction == FormationIssueAction.ContinueSortie, watchEntry, null, ct);
                return ObservedResult(directResult) ?? new(false,
                    L.Format($"{(watchEntry ? L.Text("观看") : L.Text("直接出击"))}流程已停止：{directResult}。"));
            }
        }
        // 历史首关会话由作品流程持有，跨导航恢复保留两队确认记录；当前选择须重新确认。
        var session = kind == WorkStageKind.Expert ? new AutoFormationSession { SeriesOnly = true }
            : initialFormation ?? new AutoFormationSession();
        session.CurrentTeam = null;
        if (initialFormation is not null && !session.SeriesOnly)
            await _formation.InitializeBothTeamsAsync(serial, settings, session, report, ct);
        // 每个问题每支部队至多编制一次，最多四次修复及第五次出击，不会无限重试。
        for (var attempt = 0; attempt <= 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            // 两队皆空时游戏不一定弹出空位警告；检查与编制必须发生在出击点击之前。
            FormationPreflightResult preflight;
            ProgressTrace.Stage("formation", kind.ToString());
            try
            {
                preflight = await _formation.PrepareForSortieAsync(serial, settings, session, report, ct);
            }
            catch (PreparationReturnedToStageException ex) when (attempt == 0 && !preparationAlreadyOpened && !_formation.IsChallenge)
            {
                // 只有这次尚未发出实际出击。沿用作品恢复次数上限，不计战斗，也不重放入口。
                report(ex.Message);
                return new(false, ex.Message, ResumeRequested: true);
            }
            if (preflight == FormationPreflightResult.NoUnits)
                return new(false, _formation.RosterFailure(session));
            ProgressTrace.Stage("sortie-ready", kind.ToString());
            report(L.Text("编制检查完成，正在确认出击按钮和消耗栏。"));
            var screen = await _formation.TrySendSortieAsync(serial, session, report, ct);
            if (screen is null)
                return new(false, L.Text("未能安全点击「出击」，本次未发送。请检查准备页、部队和按钮状态。"));
            var firstChallenge = attempt == 0 && _formation.IsChallenge && !preparationAlreadyOpened &&
                initialFormation is null && kind is WorkStageKind.Normal or WorkStageKind.Boss;
            ProgressTrace.Stage("opening", kind.ToString());
            report(L.Text("出击已发送，等待游戏切换或返回结算。"));
            // 只在本关确认过自动编制后回退为允许空位出击；不改写保存设置，也不改变地形策略。
            var allowEmptySlots = settings.EmptySlotAction == FormationIssueAction.ContinueSortie || session.Adjusted.Count > 0;
            var result = await _executeSortie(
                kind,
                allowEmptySlots,
                settings.TerrainAction == FormationIssueAction.ContinueSortie, false, firstChallenge ? screen : null, ct);
            // 后续观察不再传入原帧。即使战后或巡查再次回到准备页，也不能重新获得补点机会。
            for (var observation = 0; result == SortieFlowResult.ProgressResumePreparation && observation < 3; observation++)
            {
                report(L.Text("出击已发送，等待游戏切换或返回结算。"));
                result = await _executeSortie(kind, allowEmptySlots,
                    settings.TerrainAction == FormationIssueAction.ContinueSortie, false, null, ct);
            }
            if (ObservedResult(result) is { } observed) return observed;
            FormationIssue? issue = result switch
            {
                SortieFlowResult.EmptySlotCancelled when settings.EmptySlotAction == FormationIssueAction.AutoForm => FormationIssue.EmptySlot,
                SortieFlowResult.TerrainCancelled when settings.TerrainAction == FormationIssueAction.AutoForm => FormationIssue.Terrain,
                _ => null,
            };
            if (issue is null) return new(false, L.Format($"出击流程已停止：{result}。"));
            // 已传入允许空位仍被出击流程取消，属于流程无法继续，不能反复编制或把取消伪报为完成。
            if (issue == FormationIssue.EmptySlot && session.Adjusted.Count > 0)
                return new(false, L.Text("已允许编制后的空位依旧出击，但出击流程仍返回空位取消，已停止本关；请检查当前画面。"));
            report(issue == FormationIssue.EmptySlot ? L.Text("已取消空位出击提示，检查获准部队…") : L.Text("已取消地形适性提示，检查获准部队…"));
            if (attempt == 4)
                return new(false, L.Text("自动编制未能消除出击提示或未找到可调整目标，已停止；请检查部队配置。"));
            var formation = await _formation.AdjustAsync(serial, issue.Value, settings, session, report, ct);
            if (formation == AutoFormationResult.NoTarget)
                return new(false, L.Text("自动编制未能消除出击提示或未找到可调整目标，已停止；请检查部队配置。"));
        }
        return new(false, L.Text("编制重试次数已达上限。"));
    }

    /// <summary>观看启用时复核固定文字，旧的双入口注入保持兼容；识别在工作线程执行，点击仍由主流程串行负责。</summary>
    private Task<TemplateMatchResult?> MatchEntryAsync(ScreenImage screen, string path, WaitOptions wait, CancellationToken ct)
        => _watchTemplate is null ? _automation.MatchImageAsync(screen, path, wait, ct)
            : Task.Run(() => _entryButtons.Match(screen, path, wait.Roi!.Value, wait.Threshold, ct), ct);

    /// <summary>各类入口复用原结算规则；点击按钮或跳过编制都不能代表本关已完成。</summary>
    internal static AutoProgressBattleResult? ObservedResult(SortieFlowResult result)
        => result switch
        {
            SortieFlowResult.ProgressExitUnconfirmed =>
                new(false, L.Text("已点击出击准备页的返回按钮，仍未确认选关页。已停止推图并保留画面，未再次点击。"))
                { KeepScreen = true },
            SortieFlowResult.ProgressResumePreparation or SortieFlowResult.ProgressPreparationStalled =>
                new(false, L.Text("游戏仍在出击准备页，未能确认本关结果，已停止本关。请检查部队和出击条件。")),
            SortieFlowResult.TapToNextTimeout =>
                new(false, L.Text("出击后未确认开场、战斗或结算，已停止本关，未重复出击。")),
            SortieFlowResult.Stalled =>
                new(false, L.Text("连续两次 2 分钟检查仍无正常流程进展，已停止自动推图并保留当前画面。")),
            SortieFlowResult.ProgressStageCompleted =>
                new(true, L.Text("已返回当前作品选关页，等待读取关卡进度。")),
            SortieFlowResult.ProgressWorkNavigationRequired =>
                new(true, L.Text("已返回主界面或主要关卡，需要重入当前作品核对进度。"), NeedsWorkNavigation: true),
            SortieFlowResult.ProgressVerifyStage =>
                new(false, L.Text("已返回当前作品选关页，等待读取关卡进度。")) { VerifyAfterSortie = true },
            SortieFlowResult.ProgressResumeStage or SortieFlowResult.ProgressResumeWork =>
                new(false, L.Text("已回到导航页，本次出击的结果未确认。"),
                    NeedsWorkNavigation: result == SortieFlowResult.ProgressResumeWork, ResumeRequested: true)
                { VerifyAfterSortie = true },
            _ => null
        };
}
