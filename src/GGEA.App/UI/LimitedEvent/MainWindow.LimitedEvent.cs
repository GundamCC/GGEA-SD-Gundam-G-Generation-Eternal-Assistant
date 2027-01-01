using System.Windows;
using System.Windows.Controls;
using GGEA.App.Automation;
using GGEA.App.Localization;
using GGEA.App.Tasks;
using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.App.UI;

public partial class MainWindow
{
    private CancellationTokenSource? _limitedCts;

    private Button? _limitedButton;

    /// <summary>从非战斗画面识别活动入口，关闭窗口或点击中止均释放本次设备占用。</summary>
    private async void LimitedStart_Click(object sender, RoutedEventArgs e) =>
        await RunWindowTaskAsync(() => RunLimitedEventAsync((Button)sender));

    private async Task RunLimitedEventAsync(Button button)
    {
        if (_limitedCts is not null)
        {
            _limitedCts.Cancel();
            UpdateBusyState();
            return;
        }
        var activity = SelectedActivity;
        using var execution = TryBeginExecution();
        if (execution is null) return;
        var serial = await GetOnlineTaskSerialAsync(execution, LimitedStatus, _windowTasks.Token);
        if (serial is null || _automation is null || _logger is null) return;
        await using var incident = GetRecognitionEvidence().BeginTask(serial, "LimitedEvent");
        var difficulty = Enum.Parse<FierceEnemyDifficulty>((string)((ComboBoxItem)LimitedDifficulty.SelectedItem).Content);
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(_windowTasks.Token);
        _limitedCts = owner;
        _limitedButton = button;
        var original = button.Content;
        button.Content = L.Text("中止");
        LimitedStatus.Text = original?.ToString();
        UpdateBusyState();
        try
        {
            if (!await EnsureDeviceCompatibilityAsync(serial, owner.Token))
                throw new InvalidOperationException(L.Text("设备画面不兼容。"));
            var destination = button == LimitedStart ? EventStagesService.Destination.Boss :
                button == MedalStart ? EventStagesService.Destination.Supply : EventStagesService.Destination.Stages;
            _logger.Info($"限时活动 · {original} · {activity.Work}");
            await NavigateLimitedAsync(serial, activity, destination, owner.Token);
            if (button == EventDaily)
            {
                LimitedStatus.Text = await RunEventStagesDailyAsync(serial, owner.Token, CreateEventStages(serial, activity));
            }
            else if (button == MedalStart)
            {
                var service = new MedalExchangeService(_automation, GetTextOcr(), _logger, serial, GetRecognitionEvidence())
                    { EntryPhase = CreateEventStages(serial, activity) };
                var completed = await Task.Run(() => service.RunAsync(owner.Token), owner.Token);
                LimitedStatus.Text = completed ? L.Text("批量交换按钮已置灰，自动兑换已结束。") : L.Text("奖章机体补给未解锁，已跳过。");
            }
            else
            {
                var service = new LimitedEventBossService(_automation, GetTextOcr(), _logger, serial, GetRecognitionEvidence())
                    { EntryPhase = CreateEventStages(serial, activity) };
                var completed = await Task.Run(() => service.RunAsync(difficulty, owner.Token), owner.Token);
                LimitedStatus.Text = service.SkipLockedOnList ? L.Format($"限时活动 {difficulty} 卡片的略过已锁定，继续后续项目。") : completed ? L.Text("BOSS 挑战券不足，已关闭对话框。") : L.Text("BOSS 战斗未解锁，已跳过。");
            }
            _logger.Info(LimitedStatus.Text);
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested)
        { LimitedStatus.Text = L.Text("限时活动任务已中止。"); }
        catch (ConnectionErrorException ex)
        {
            RecognitionEvidence.MarkFailure(serial);
            LimitedStatus.Text = ReportConnectionError(L.Text("限时活动"), ex.Message);
        }
        catch (Exception ex)
        {
            Vision.RecognitionEvidence.MarkFailure(serial);
            LimitedStatus.Text = ex.Message;
            _logger.Error(ex.Message);
        }
        finally
        {
            _limitedCts = null;
            _limitedButton = null;
            button.Content = original;
            UpdateBusyState();
        }
    }

    private EventStagesService CreateEventStages(string serial, LimitedEventDefinition activity) =>
        new(_automation!, serial, activity, _downloadDialogService ?? CreateDownloadDialogService(), _config.AllowGgeaDownload);

    private Task NavigateLimitedAsync(string serial, LimitedEventDefinition activity, EventStagesService.Destination destination,
        CancellationToken ct, bool allowAnnouncement = true, Func<CancellationToken, Task>? recoverMenuHome = null)
        => CreateEventStages(serial, activity).NavigateAsync(destination, async token =>
        {
            await RequireQueueHomeAsync(serial, token, L.Text("未能确认主界面，任务中止"), allowAnnouncement);
            var menu = await new StageMenuEntryService(_automation!, _logger!).OpenFromHomeAsync(serial, _mainLayout,
                _config.StagePageSettleMs, token, Interlocked.Exchange(ref recoverMenuHome, null));
            if (!menu.Success) throw new InvalidOperationException(menu.Message);
        }, ct, _limitedActivities.Length > 1);

    private async Task<string> RunEventStagesDailyAsync(string serial, CancellationToken ct, EventStagesService stages,
        bool claimRewards = true, Func<CancellationToken, Task>? afterHard = null)
    {
        var title = new SelectStageTitleRecognizer(EventStagesService.PathFor("stage_title"));
        var settlement = CreateStageSkipService(false, title.Recognize, eventQuantityLayout: true);
        using var nodes = CreateEventNodeRecognizer();
        var titles = new OnnxStageTitleRecognizer(_adb!, _logger!, GetTextOcr(), eventSuffix: true);
        var navigation = _stageService!.ForEndAlignedTrack(nodes, titles);
        return await stages.DailyForEventAsync(
            settlement, _stageLayout, navigation, ct, claimRewards, afterHard);
    }

    private StageNodeRecognizer CreateEventNodeRecognizer() =>
        new(_adb!, _matcher, _logger!, ConfigService.ResolvePath(_config.StageNodeTemplateDirectory),
            numberRecognizer: new OnnxStageNumberRecognizer(GetTextOcr()), evidence: GetRecognitionEvidence(), layout: StageNodeLayout.History);

    private void QueueEventProgress_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || LimitedActivity.SelectedItem is not LimitedEventDefinition activity) return;
        AutoProgressTab.IsSelected = true;
        AutoProgressView.AutoProgressTypeCombo.SelectedItem = AutoProgressView.AutoProgressEventTypeItem;
        var target = AutoProgressView.AutoProgressWorkCombo.Items.OfType<AutoProgressTarget>()
            .FirstOrDefault(item => item.Activity?.Id == activity.Id);
        if (target is null) return;
        AutoProgressView.AutoProgressWorkCombo.SelectedItem = target;
        AddAutoProgressTarget(target);
    }

    private async Task<AutoProgressResult> RunEventProgressAsync(string serial, LimitedEventDefinition activity,
        AutoProgressSettings settings, Action<string> report, CancellationToken ct)
    {
        await NavigateLimitedAsync(serial, activity, EventStagesService.Destination.Stages, ct,
            recoverMenuHome: token => RecoverProgressMenuHomeAsync(serial, token));
        var stages = CreateEventStages(serial, activity);
        if (!await stages.EnterAsync(true, ct)) return new(true, 1, 0, L.Text("事件关卡攻略度已达 100%。"));
        var work = activity.CreateWork();
        using var nodes = CreateEventNodeRecognizer();
        var reader = _stageService!.CreateProgressReader(nodes);
        var path = EventStagesService.PathFor("stage_title");
        var title = new SelectStageTitleRecognizer(path);
        var battle = CreateProgressBattle(serial, AutoProgressFlowTemplates.FromDefaults() with
            { SelectStageTitle = path, EventAttemptHint = EventStagesService.PathFor("sortie_attempt_cost") },
            false, title.Recognize);
        battle.Validate(settings);
        var formation = new AutoFormationSession();
        var runner = new StageProgressSession(serial, reader, (_, token) => stages.EnterAsync(false, token),
            (node, token) => battle.RunAsync(serial, settings, node.Kind, report, token,
                initialFormation: node is { Kind: WorkStageKind.Normal, Number: 1 } ? formation : null),
            restoreWork: async (_, token) => !await stages.EnterAsync(true, token));
        return await runner.RunAsync([work], report, ct);
    }
}
