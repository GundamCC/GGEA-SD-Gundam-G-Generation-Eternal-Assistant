using GGEA.App.Automation;
using GGEA.App.Localization;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using GGEA.App.Config;
using GGEA.App.Device;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.App.UI;

/// <summary>自动推图的界面队列、持久化编制设置与独占设备执行入口。</summary>
public partial class MainWindow
{
    private void ConnectAutoProgressView()
    {
        AutoProgressView.AutoProgressTypeCombo.SelectionChanged += AutoProgressTypeChanged;
        _autoProgressQueue.CollectionChanged += (_, _) => RefreshChallengeTeamsHint();
        AutoProgressView.AutoProgressWorkCombo.SelectionChanged += (_, _) =>
        {
            AutoProgressView.AutoProgressExpertCheck.IsChecked = false;
            AutoProgressView.AutoProgressExpertCheck.Visibility =
                AutoProgressView.AutoProgressWorkCombo.SelectedItem is AutoProgressTarget { IsChallenge: false, MainWork.HasExpert: true }
                    ? Visibility.Visible : Visibility.Collapsed;
            AutoProgressView.AutoProgressHistoryBossCheck.Visibility =
                AutoProgressView.AutoProgressWorkCombo.SelectedItem is AutoProgressTarget { HistoryWork.AnotherCount: 0 }
                    ? Visibility.Visible : Visibility.Collapsed;
        };
        AutoProgressView.AutoProgressAddButton.Click += AutoProgressAddButton_Click;
        AutoProgressView.AutoProgressHiddenBattleCheck.Checked += AutoProgressOptionsChanged;
        AutoProgressView.AutoProgressHiddenBattleCheck.Unchecked += AutoProgressOptionsChanged;
        AutoProgressView.AutoProgressSeriesCheck.Checked += AutoProgressOptionsChanged;
        AutoProgressView.AutoProgressSeriesCheck.Unchecked += AutoProgressOptionsChanged;
        AutoProgressView.AutoProgressFreeCheck.Checked += AutoProgressOptionsChanged;
        AutoProgressView.AutoProgressFreeCheck.Unchecked += AutoProgressOptionsChanged;
        AutoProgressView.AutoProgressEmptyActionCombo.SelectionChanged += AutoProgressOptionsChanged;
        AutoProgressView.AutoProgressTerrainActionCombo.SelectionChanged += AutoProgressOptionsChanged;
        AutoProgressView.RemoveTargetRequested += AutoProgressRemoveButton_Click;
        AutoProgressView.AutoProgressStartButton.Click += AutoProgressStartButton_Click;
    }

    // 独立保存添加顺序，复用作品配置对象，不改变 AP 消耗计划的顺序与选择。
    private readonly ObservableCollection<AutoProgressTarget> _autoProgressQueue = new();
    private bool _autoProgressUiReady;
    private bool _loadingAutoProgressOptions;
    private bool _autoProgressRunning;
    private CancellationTokenSource? _autoProgressCts;

    /// <summary>启动和设置重载时只更新界面，不把默认控件值反向覆盖到磁盘。</summary>
    private void LoadAutoProgressSettings()
    {
        _loadingAutoProgressOptions = true;
        try
        {
            var settings = (_config.AutoProgress ?? new()).Snapshot();
            _config.AutoProgress = settings;
            AutoProgressView.AutoProgressHiddenBattleCheck.IsChecked = settings.ChallengeHiddenBattle;
            AutoProgressView.AutoProgressSeriesCheck.IsChecked = settings.AdjustSeriesTeam;
            AutoProgressView.AutoProgressFreeCheck.IsChecked = settings.AdjustFreeTeam;
            AutoProgressView.AutoProgressEmptyActionCombo.SelectedIndex = (int)settings.EmptySlotAction;
            AutoProgressView.AutoProgressTerrainActionCombo.SelectedIndex = (int)settings.TerrainAction;
            RefreshAutoProgressOptions(settings);
            _autoProgressUiReady = true;
        }
        finally { _loadingAutoProgressOptions = false; }
    }

    /// <summary>设置真值集中归一化；无部队权限时即时撤销自动编制，重选部队不恢复旧授权。</summary>
    private void AutoProgressOptionsChanged(object sender, RoutedEventArgs e)
    {
        if (!_autoProgressUiReady || _loadingAutoProgressOptions || _autoProgressRunning) return;
        var settings = new AutoProgressSettings
        {
            ChallengeHiddenBattle = AutoProgressView.AutoProgressHiddenBattleCheck.IsChecked == true,
            AdjustSeriesTeam = AutoProgressView.AutoProgressSeriesCheck.IsChecked == true,
            AdjustFreeTeam = AutoProgressView.AutoProgressFreeCheck.IsChecked == true,
            EmptySlotAction = (FormationIssueAction)AutoProgressView.AutoProgressEmptyActionCombo.SelectedIndex,
            TerrainAction = (FormationIssueAction)AutoProgressView.AutoProgressTerrainActionCombo.SelectedIndex,
        };
        settings.Normalize();
        _loadingAutoProgressOptions = true;
        try { RefreshAutoProgressOptions(settings); }
        finally { _loadingAutoProgressOptions = false; }
        var edit = SnapshotConfig();
        _config.AutoProgress = settings;
        if (sender == AutoProgressView.AutoProgressHiddenBattleCheck && AutoProgressView.AutoProgressWorkCombo.ItemsSource is not null)
            AutoProgressView.AutoProgressStatusText.Text = ChallengeProgressHint();
        if (_logger is null) return;
        try
        {
            edit.AutoProgress = _config.AutoProgress;
            new ConfigService(_logger).Save(edit, ConfigService.ResolvePath(DefaultConfigFile));
        }
        catch (Exception ex)
        {
            AutoProgressView.AutoProgressStatusText.Text = L.Text("设置在当前窗口已生效，但保存失败，请检查配置目录。");
            _logger.Warn(L.Format($"自动推图设置保存失败: {ex.GetType().Name}"));
        }
    }

    /// <summary>界面消费归一化设置，自动编制条目禁用状态与当前选择始终一致。</summary>
    private void RefreshAutoProgressOptions(AutoProgressSettings settings)
    {
        RefreshTeamLabels();
        AutoProgressView.AutoProgressEmptyAutoItem.IsEnabled = settings.CanAutoForm;
        AutoProgressView.AutoProgressTerrainAutoItem.IsEnabled = settings.CanAutoForm;
        AutoProgressView.AutoProgressEmptyActionCombo.SelectedIndex = (int)settings.EmptySlotAction;
        AutoProgressView.AutoProgressTerrainActionCombo.SelectedIndex = (int)settings.TerrainAction;
    }

    /// <summary>推图事件加入窗口生命周期，关窗或中止会取消完整导航与战斗链。</summary>
    private async void AutoProgressStartButton_Click(object sender, RoutedEventArgs e)
        => await RunWindowTaskAsync(StartAutoProgressAsync);

    /// <summary>冻结队列和配置，使用与每日任务相同的设备互斥租约，最终清理后才释放。</summary>
    private async Task StartAutoProgressAsync()
    {
        if (_autoProgressRunning)
        {
            _autoProgressCts?.Cancel();
            AutoProgressView.AutoProgressStartButton.Content = L.Text("正在停止…");
            UpdateBusyState();
            return;
        }
        using var execution = TryBeginExecution();
        if (execution is null) return;
        if (_automation is null || _stageService is null || _sortieFlowService is null || _logger is null)
        { AutoProgressView.AutoProgressStatusText.Text = L.Text("请先连接并选择模拟器。"); return; }
        var serial = await GetOnlineTaskSerialAsync(execution, AutoProgressView.AutoProgressStatusText, _windowTasks.Token);
        if (serial is null) return;
        var targets = AvailableAutoProgressTargets();
        if (targets.Length == 0)
        { AutoProgressView.AutoProgressStatusText.Text = L.Text("请先添加推图目标。"); return; }
        var settings = _config.AutoProgress.Snapshot();
        _autoProgressRunning = true;
        _autoProgressCts = CancellationTokenSource.CreateLinkedTokenSource(_windowTasks.Token);
        var ct = _autoProgressCts.Token;
        AutoProgressView.AutoProgressStartButton.Content = L.Text("中止推图");
        AutoProgressView.AutoProgressTeamsButton.IsChecked = false;
        UpdateBusyState();
        var endNotification = BeginTaskEndNotification(L.Text("自动推图"), distinguishResult: true);
        try
        {
            if (!await EnsureDeviceCompatibilityAsync(serial, ct))
            { AutoProgressView.AutoProgressStatusText.Text = L.Text("设备画面不兼容，已停止自动推图。"); return; }
            var owner = _autoProgressCts;
            IProgress<string> progress = new Progress<string>(message =>
            {
                if (ReferenceEquals(_autoProgressCts, owner) && !ct.IsCancellationRequested)
                    AutoProgressView.AutoProgressStatusText.Text = message;
            });
            void Report(string message) { _logger.Info(message); progress.Report(message); }
            var result = await Task.Run(() => RunAutoProgressQueueAsync(serial, targets, settings, Report, ct), ct);
            if (result.Completed) result = result with { Message = L.Format($"自动推图完成：{result.CompletedWorks} 个目标，本次完成 {result.CompletedStages} 场战斗。") };
            AutoProgressView.AutoProgressStatusText.Text = result.Completed ? result.Message
                : L.Format($"自动推图有未完成目标：{result.Message} 已完成 {result.CompletedWorks} 个目标、{result.CompletedStages} 场战斗。");
            // 队列持有者记录最终汇总，避免最后一条日志停留在单个目标的进度提示。
            if (result.Completed) _logger.Info(AutoProgressView.AutoProgressStatusText.Text);
            else _logger.Warn(AutoProgressView.AutoProgressStatusText.Text);
            endNotification.Succeeded = result.Completed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            endNotification.Canceled = true;
            AutoProgressView.AutoProgressStatusText.Text = L.Text("自动推图已中止。");
            _logger.Info(AutoProgressView.AutoProgressStatusText.Text);
        }
        catch (Exception ex)
        { AutoProgressView.AutoProgressStatusText.Text = L.Format($"自动推图已停止：{ex.Message}"); _logger.Error(AutoProgressView.AutoProgressStatusText.Text); }
        finally
        {
            _autoProgressRunning = false;
            _autoProgressCts.Dispose();
            _autoProgressCts = null;
            AutoProgressView.AutoProgressStartButton.Content = L.Text("开始推图");
            UpdateBusyState();
            CompleteTaskEndNotification(endNotification, AutoProgressView.AutoProgressStatusText.Text);
        }
    }

    /// <summary>整个队列在同一设备租约内串行执行。模板预检、节点 OCR 和 HARD 结算都在后台，状态通过窗口回调送达。</summary>
    private async Task<AutoProgressResult> RunAutoProgressQueueAsync(string serial, AutoProgressTarget[] targets,
        AutoProgressSettings settings, Action<string> report, CancellationToken ct)
    {
        var automation = _automation!;
        var stageService = _stageService!;
        var sortieFlow = _sortieFlowService!;
        var log = _logger!;
        using var runtime = _adb!.MonitorProgress(serial, _config.GamePackage, log);
        var progressTemplates = AutoProgressFlowTemplates.FromDefaults();
        sortieFlow.ValidateAutoProgressFlow(progressTemplates);
        // 只观察当前截图的选中节点，复用既有 OCR 与几何，不在返回确认时导航或修改作品进度。
        using var returnMainNodes = new StageNodeRecognizer(_adb!, _matcher, log,
            ConfigService.ResolvePath(_config.StageNodeTemplateDirectory), numberRecognizer: new OnnxStageNumberRecognizer(GetTextOcr()));
        using var returnHistoryNodes = new StageNodeRecognizer(_adb!, _matcher, log,
            ConfigService.ResolvePath(_config.StageNodeTemplateDirectory), numberRecognizer: new OnnxStageNumberRecognizer(GetTextOcr()),
            layout: StageNodeLayout.History);
        // 各类页面共享战斗执行，返回标题按任务绑定；历史 NORMAL 终点不强制等待主线专属奖励包。
        AutoProgressBattleService CreateBattle(AutoProgressFlowTemplates templates, bool requireSeriesReward,
            Func<ScreenImage, CancellationToken, bool>? confirmStageNodes = null)
            => CreateProgressBattle(serial, templates, requireSeriesReward, confirmStageNodes ?? returnMainNodes.HasSelectedNode);
        var battle = CreateBattle(progressTemplates, true);
        battle.Validate(settings);
        async Task<AutoProgressResult> RunTargetAsync(AutoProgressTarget target)
        {
            if (target.Activity is { } activity)
                return await RunEventProgressAsync(serial, activity, settings, report, ct);
            else if (target.HistoryWork is { } historyWork)
            {
                var stageTemplates = progressTemplates with { SelectStageTitle = ConfigService.ResolvePath("resources/templates/stage/history_stage.png") };
                var bossTemplates = progressTemplates with { SelectStageTitle = ConfigService.ResolvePath("resources/templates/stage/history_boss_title.png") };
                sortieFlow.ValidateAutoProgressFlow(stageTemplates);
                if (target.AttackHistoryBoss) sortieFlow.ValidateAutoProgressFlow(bossTemplates);
                var historyBattle = CreateBattle(stageTemplates, false, returnHistoryNodes.HasSelectedNode);
                historyBattle.Validate(settings);
                return await RunHistoryProgressAsync(serial, historyWork, settings, historyBattle,
                    confirmBoss => CreateBattle(bossTemplates, false, confirmBoss), report, ct, target.AttackHistoryBoss);
            }
            else if (target.MainWork is { } mainWork)
            {
                if (target.IsChallenge)
                    return await RunChallengeProgressAsync(serial, mainWork, settings, report, ct);
                var menu = FirstProgressMenuRecovery(serial);
                var runner = new StageProgressSession(serial, stageService.ProgressReader, async (work, token) =>
                {
                    await RequireQueueHomeAsync(serial, token, L.Text("未确认主界面，停止作品导航。"));
                    await stageService.OpenWorkTrackAsync(serial, _mainLayout, _stageLayout,
                        _stagePositions, _hardStages, work, token, menu());
                }, (node, token) =>
                {
                    // 末关的延迟奖励只影响这次出击，不能沿用到随后选中的 HARD 1。
                    var currentBattle = target.WaitForDelayedSeriesReward(node)
                        ? CreateBattle(progressTemplates with { WaitForDelayedSeriesReward = true }, true)
                        : battle;
                    return currentBattle.RunAsync(serial, settings, node.Kind, report, token);
                });
                return await runner.RunAsync(new[] { mainWork }, report, ct);
            }
            else
            {
                await RequireQueueHomeAsync(serial, ct, L.Text("未确认主界面，停止强敌导航。"));
                // 强敌返回后以页首“选择关卡”交接；单位、难度与通关状态由强敌流程随后重新读取。
                // 正常返回和两分钟恢复共用此判断，不要求强敌页面出现主线节点或出击准备入口。
                var enemyReturnTitle = new SelectStageTitleRecognizer(progressTemplates.SelectStageTitle);
                var enemyBattle = CreateBattle(progressTemplates, false, enemyReturnTitle.Recognize);
                enemyBattle.Validate(settings);
                return await new FierceEnemyProgressService(automation, log, GetTextOcr(), GetRecognitionEvidence())
                    { RecoverMenuHome = token => RecoverProgressMenuHomeAsync(serial, token) }
                    .RunAsync(serial, _mainLayout, target.Enemy!,
                        token => enemyBattle.RunAsync(serial, settings, WorkStageKind.Unknown, report, token,
                            preparationAlreadyOpened: true), report, ct);
            }
        }

        var failures = new List<string>();
        int works = 0, stages = 0;
        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();
            await using var incident = GetRecognitionEvidence().BeginTask(serial, "AutoProgress");
            _executionMonitor?.ResetTapHistory(serial);
            string? networkError = null;
            AutoProgressResult current;
            var name = target.IsChallenge ? $"{L.Text("主线挑战")} · {target.Work}" : target.Work;
            try { current = await RunTargetAsync(target); }
            catch (GameProcessExitedException ex)
            {
                // 游戏已退出，桌面上不执行回主页、重试出击或下一作品。保留已完成目标计数。
                failures.Add($"{name}：{ex.Message}");
                break;
            }
            catch (HomeNavigationTimeoutException ex)
            {
                RecognitionEvidence.MarkFailure(serial);
                failures.Add($"{name}：{ex.Message}");
                report(failures[^1]);
                break;
            }
            catch (ConnectionErrorException ex) when (ex.Message == NetworkRecovery.Transient)
            {
                networkError = ex.Message;
                current = new(false, 0, 0, ex.Message);
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
                current = new(false, 0, 0, ex.Message);
            }
            works += current.CompletedWorks;
            stages += current.CompletedStages;
            if (current.Completed) continue;
            var reason = $"{name}：{current.Message}";
            failures.Add(reason);
            report(reason);
            if (runtime.HasExited) break;
            var recovery = await RecoverQueueHomeAsync(serial, ct, networkError);
            if (recovery.Error is { } error) throw new ConnectionErrorException(error);
            if (!recovery.Home)
            {
                failures.Add(L.Text("未确认返回主界面。"));
                break;
            }
        }
        return new(failures.Count == 0, works, stages, string.Join("；", failures));
    }

    // 每个目标只有首次进菜单可恢复。战后再次导航、切换篇章和战斗失败都不能重跑整个目标。
    private Func<Func<CancellationToken, Task>?> FirstProgressMenuRecovery(string serial)
    {
        Func<CancellationToken, Task>? recover = token => RecoverProgressMenuHomeAsync(serial, token);
        return () => Interlocked.Exchange(ref recover, null);
    }

    private async Task RecoverProgressMenuHomeAsync(string serial, CancellationToken ct)
    {
        var recovery = await RecoverQueueHomeAsync(serial, ct);
        if (recovery.Error is { } error) throw new ConnectionErrorException(error);
        if (!recovery.Home) throw new HomeNavigationTimeoutException(L.Text("未确认返回主界面。"));
    }

    /// <summary>切换目录不改变已添加目标的类型或队列顺序。</summary>
    private void AutoProgressTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_autoProgressUiReady || _busy) return;
        RefreshAutoProgressTargets();
    }

    /// <summary>各模式按栏位共用权限。切换目录只更新队名，不能改变勾选状态或自动编制策略。</summary>
    private void RefreshTeamLabels()
    {
        var view = AutoProgressView;
        var challenge = view.AutoProgressTypeCombo.SelectedItem == view.AutoProgressChallengeTypeItem;
        var first = L.Text(challenge ? "系列部队一" : "系列部队");
        var second = L.Text(challenge ? "系列部队二" : "自由部队");
        view.AutoProgressSeriesLabel.Content = first;
        view.AutoProgressFreeLabel.Content = second;
        AutomationProperties.SetName(view.AutoProgressSeriesCheck, L.Text(challenge ? "允许调整系列部队一" : "允许调整系列部队"));
        AutomationProperties.SetName(view.AutoProgressFreeCheck, L.Text(challenge ? "允许调整系列部队二" : "允许调整自由部队"));
        view.AutoProgressTeamsSummary.Text = (view.AutoProgressSeriesCheck.IsChecked, view.AutoProgressFreeCheck.IsChecked) switch
        {
            (true, true) => L.Text(challenge ? "系列部队一、系列部队二" : "系列部队、自由部队"),
            (true, _) => first,
            (_, true) => second,
            _ => L.Text("未选择部队"),
        };
    }

    /// <summary>编制权限由整个队列共用，切换目录后仍需显示队列中挑战目标的两栏含义。</summary>
    private void RefreshChallengeTeamsHint()
    {
        var challenge = AutoProgressView.AutoProgressTypeCombo.SelectedItem == AutoProgressView.AutoProgressChallengeTypeItem;
        AutoProgressView.AutoProgressChallengeTeamsHint.Visibility = challenge || _autoProgressQueue.Any(target => target.IsChallenge)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private string ChallengeProgressHint() => AutoProgressView.AutoProgressHiddenBattleCheck.IsChecked == true
        ? L.Text("推进至最终 HARD，跳过 CLEAR 和 COMPLETE。隐藏战斗倒计时结束后自动参战。")
        : L.Text("推进至最终 HARD，跳过 CLEAR 和 COMPLETE。识别到「不挑战」时会跳过隐藏战，放弃本次隐藏奖励。");

    /// <summary>统一候选显示模型，编号按类别隔离；目录失败时清空候选并给出原因。</summary>
    private void RefreshAutoProgressTargets()
    {
        if (AutoProgressView.AutoProgressWorkCombo is null) return;
        RefreshChallengeTeamsHint();
        var type = AutoProgressView.AutoProgressTypeCombo;
        if (!FierceEnemyAvailable && type.SelectedItem == AutoProgressView.AutoProgressFierceEnemyTypeItem)
            type.SelectedItem = AutoProgressView.AutoProgressMainTypeItem;
        RefreshTeamLabels();
        try
        {
            var history = type.SelectedItem == AutoProgressView.AutoProgressHistoryTypeItem;
            AutoProgressView.AutoProgressStartButton.IsEnabled = !_busy;
            AutoProgressView.AutoProgressOptionsPanel.IsEnabled = !_busy;
            AutoProgressView.AutoProgressAddButton.Content = L.Text("添加目标");
            AutoProgressView.AutoProgressHistoryBossCheck.Visibility = history ? Visibility.Visible : Visibility.Collapsed;
            AutoProgressView.AutoProgressAddButton.ToolTip = history ? L.Text("添加历史作品至队列；攻略 BOSS 的勾选状态随目标保存，已有目标需移除后重新添加才能更改。") : null;
            var isEvent = type.SelectedItem == AutoProgressView.AutoProgressEventTypeItem;
            var challenge = type.SelectedItem == AutoProgressView.AutoProgressChallengeTypeItem;
            AutoProgressView.AutoProgressHiddenBattleCheck.Visibility = challenge ? Visibility.Visible : Visibility.Collapsed;
            // 按挑战地图的顺序展示，保留初代作品，不改动主线和 AP 共用的目录。
            var targets = challenge ? ChallengeStageCatalog.Load().CreateWorks(_hardStages)
                    .Select(work => new AutoProgressTarget(work, null) { IsChallenge = true }).ToArray()
                : isEvent ? _limitedActivities.Select(activity => new AutoProgressTarget(null, null) { Activity = activity }).ToArray()
                : history ? LoadHistoryCatalog().Works.AsEnumerable().Reverse().Select(work => new AutoProgressTarget(null, null, work)).ToArray()
                : type.SelectedItem == AutoProgressView.AutoProgressFierceEnemyTypeItem
                ? new[] { FierceEnemyUnit.Latest }.Concat(FierceEnemyUnit.Load())
                    .Select(unit => new AutoProgressTarget(null, unit)).ToArray()
                : _hardStages.Where(work => work.Id != 1).Select(work => new AutoProgressTarget(work, null)).ToArray();
            var selectedKey = (AutoProgressView.AutoProgressWorkCombo.SelectedItem as AutoProgressTarget)?.Key;
            AutoProgressView.AutoProgressWorkCombo.ItemsSource = targets;
            AutoProgressView.AutoProgressWorkCombo.SelectedItem = targets.FirstOrDefault(item => item.Key == selectedKey)
                ?? (history || isEvent || challenge ? targets.FirstOrDefault() : targets.MaxBy(item => item.MainWork?.Id ?? item.Enemy!.Id));
            AutoProgressView.AutoProgressAddButton.IsEnabled = !_busy && targets.Length > 0;
            AutoProgressView.AutoProgressStatusText.Text = challenge ? ChallengeProgressHint()
                : history ? L.Text("历史作品先推进关卡；勾选攻略 BOSS 时继续六关并复核双 100%。") : L.Text("添加目标后点击开始推图。");
        }
        catch (Exception ex)
        {
            AutoProgressView.AutoProgressWorkCombo.ItemsSource = null;
            AutoProgressView.AutoProgressAddButton.IsEnabled = false;
            AutoProgressView.AutoProgressStatusText.Text = L.Format($"无法加载推图目标：{ex.Message}");
        }
    }

    /// <summary>将选中的作品追加至队尾；同一模式下重复添加时定位已有项。</summary>
    private void AutoProgressAddButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (AutoProgressView.AutoProgressWorkCombo.SelectedItem is not AutoProgressTarget work) return;
        if (!FierceEnemyAvailable && work.Enemy is not null) return;
        // 添加时冻结本目标的攻略范围，后续勾选变化不影响已有队列。
        if (work.HistoryWork is not null) work = work with { AttackHistoryBoss = work.HistoryWork.AnotherCount == 0 && AutoProgressView.AutoProgressHistoryBossCheck.IsChecked == true };
        if (!work.IsChallenge && work.MainWork is { HasExpert: true } main)
            work = work with { MainWork = main.ForProgress(AutoProgressView.AutoProgressExpertCheck.IsChecked == true) };
        AddAutoProgressTarget(work);
    }

    private void AddAutoProgressTarget(AutoProgressTarget work)
    {
        var existing = _autoProgressQueue.FirstOrDefault(item => item.Key == work.Key);
        if (existing is null) _autoProgressQueue.Add(work);
        AutoProgressView.AutoProgressQueueList.SelectedItem = existing ?? work;
        AutoProgressView.AutoProgressQueueList.ScrollIntoView(existing ?? work);
        AutoProgressView.AutoProgressEmptyText.Visibility = Visibility.Collapsed;
    }

    /// <summary>允许纠正作品选择；最后一项移除后恢复空队列提示。</summary>
    private void AutoProgressRemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (sender is Button { Tag: AutoProgressTarget work }) _autoProgressQueue.Remove(work);
        AutoProgressView.AutoProgressEmptyText.Visibility = AvailableAutoProgressTargets().Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>挑战使用独立地图与红色台座。战斗、编制策略和通关判定仍由原推图会话持有。</summary>
    private async Task<AutoProgressResult> RunChallengeProgressAsync(string serial, HardStageEntry selected,
        AutoProgressSettings settings, Action<string> report, CancellationToken ct)
    {
        var stage = _stageService!;
        using var nodes = new StageNodeRecognizer(_adb!, _matcher, _logger!,
            ConfigService.ResolvePath(_config.StageNodeTemplateDirectory),
            numberRecognizer: new OnnxStageNumberRecognizer(GetTextOcr()), evidence: GetRecognitionEvidence(),
            layout: StageNodeLayout.Challenge);
        nodes.ValidateForProgress();
        var templates = AutoProgressFlowTemplates.FromDefaults() with
        {
            Challenge = true,
            ChallengeHiddenBattle = settings.ChallengeHiddenBattle
        };
        var battle = CreateProgressBattle(serial, templates, false, nodes.HasSelectedNode);
        battle.Validate(settings);
        var menu = FirstProgressMenuRecovery(serial);
        var runner = new StageProgressSession(serial, stage.CreateProgressReader(nodes),
            async (work, token) =>
            {
                await RequireQueueHomeAsync(serial, token, L.Text("未确认主界面，停止作品导航。"));
                var opened = await stage.OpenChallengeTrackAsync(serial, _mainLayout, _stageLayout, _hardStages, work,
                    token, fromMap: false, recoverHome: menu());
                if (!opened.Success) throw new InvalidOperationException(opened.Message);
            },
            // 普通与挑战共用出击入口。身份不明时禁止沿用普通主线的盲进准备页回退。
            (node, token) => node.Position is not null && node.State == WorkStageNodeState.Incomplete
                ? battle.RunAsync(serial, settings, node.Kind, report, token)
                : Task.FromResult(new AutoProgressBattleResult(false, L.Text("未确认挑战模式的待通关节点，停止出击。"))));
        return await runner.RunAsync([selected], report, ct);
    }

    private AutoProgressBattleService CreateProgressBattle(string serial, AutoProgressFlowTemplates templates,
        bool requireSeriesReward, Func<ScreenImage, CancellationToken, bool> confirmStageNodes)
    {
        var automation = _automation!;
        var sortieFlow = _sortieFlowService!;
        var homeDetector = CreateMainScreenDetector();
        var paths = AutoFormationTemplates.FromConfig(_config);
        // 0 AP 的出击按钮没有普通主线的扣费字样，准备页和恢复流程须使用同一模板。
        if (templates.Challenge) paths = paths with
        {
            Sortie = ConfigService.ResolvePath("resources/templates/stage/sortie/button_sortie.png"),
            Challenge = true
        };
        var formation = new AutoFormationService(automation, _matcher, _logger!, paths);
        return new(automation, formation,
                ConfigService.ResolvePath("resources/templates/stage/sortie/button_sortie_preparations.png"),
                async (kind, allowEmpty, allowTerrain, watchEntry, initialPreparation, token) => kind is WorkStageKind.Hard or WorkStageKind.Expert && !watchEntry
                    ? await sortieFlow.ConfirmHardProgressReturnAsync(serial,
                        await sortieFlow.ExecuteAfterSortieAsync(serial,
                            allowDownload: _config.AllowGgeaDownload, allowEmptySlotSortie: allowEmpty,
                            moreRoundsRemaining: false, allowTerrainUnsuitableSortie: allowTerrain, ct: token,
                            recoverySortieTemplate: paths.Sortie, forAutoProgress: true, eventAttemptHint: templates.EventAttemptHint,
                            challenge: templates.Challenge, challengeHiddenBattle: templates.ChallengeHiddenBattle),
                        templates.SelectStageTitle, token, confirmSelectedNode: confirmStageNodes,
                        confirmPreparation: formation.IsPreparationPageAsync)
                    // 正常 HARD 仍走原结算流程；两条路径均在两分钟无进展后才启用恢复。
                    : await sortieFlow.ExecuteForProgressAsync(serial,
                    allowDownload: _config.AllowGgeaDownload, allowEmptySlotSortie: allowEmpty,
                    allowTerrainUnsuitableSortie: allowTerrain, templates: templates,
                    confirmHome: homeToken => homeDetector.IsMainScreenAsync(serial, homeToken), ct: token,
                    // BOSS 已由队列按作品 NORMAL 数量校验，沿用本轮记录，不重新导航来推断终点。
                    requireSeriesCompleteClose: requireSeriesReward && kind == WorkStageKind.Boss,
                    confirmPreparation: formation.IsPreparationPageAsync,
                    confirmSelectedNode: confirmStageNodes, watchEntry: watchEntry, initialPreparation: initialPreparation),
                directSortieTemplate: ConfigService.ResolvePath("resources/templates/stage/sortie/button_sortie.png"),
                watchTemplate: ConfigService.ResolvePath("resources/templates/stage/sortie/watch.png"),
                // 观看与直接出击确认统一使用对话框执行素材，沿用当前语言及通用回退。
                executeTemplate: ConfigService.ResolvePath("resources/templates/dialog/execute.png"));
    }
}
