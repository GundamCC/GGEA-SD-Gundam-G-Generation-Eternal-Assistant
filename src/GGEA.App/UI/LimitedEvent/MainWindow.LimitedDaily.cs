using System.Windows;
using System.Windows.Controls;
using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.Tasks;

namespace GGEA.App.UI;

public partial class MainWindow
{
    private LimitedEventDefinition[] _limitedActivities = [];
    private LimitedEventDefinition SelectedActivity => LimitedActivity.SelectedItem as LimitedEventDefinition
        ?? throw new InvalidOperationException(L.Text("当前没有可用的限时活动。"));

    private void ShowLimitedDaily(LimitedEventDailySettings choice, bool selectActivity = true)
    {
        if (selectActivity)
            LimitedActivity.SelectedItem = choice.ActivityId is int id ? _limitedActivities.FirstOrDefault(e => e.Id == id) : _limitedActivities.FirstOrDefault();
        IncludeStages.IsChecked = choice.Stages;
        IncludeMissionRewards.IsChecked = choice.ClaimRewards;
        IncludeBoss.IsChecked = choice.Boss;
        IncludeMedals.IsChecked = choice.Medals;
        LimitedDifficulty.SelectedItem = LimitedDifficulty.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => Equals(item.Content, choice.Difficulty.ToString()));
    }

    private void LimitedActivity_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LimitedActivity.SelectedItem is not LimitedEventDefinition activity) return;
        if (_config.SelectedLimitedActivityId != activity.Id)
            SaveDailyPreferences(config => config.SelectedLimitedActivityId = activity.Id);
        var saved = _dailyTasks.Select(task => task.LimitedEventSelection).FirstOrDefault(entry =>
            entry is not null && (entry.ActivityId ?? _limitedActivities.FirstOrDefault()?.Id) == activity.Id);
        if (saved is not null) ShowLimitedDaily(saved, selectActivity: false);
    }

    private void ReloadLimitedActivities()
    {
        try
        {
            var selected = (LimitedActivity.SelectedItem as LimitedEventDefinition)?.Id ?? _config.SelectedLimitedActivityId;
            _limitedActivities = LimitedEventDefinition.Load();
            LimitedActivity.ItemsSource = _limitedActivities;
            LimitedActivity.SelectedItem = _limitedActivities.FirstOrDefault(activity => activity.Id == selected) ?? _limitedActivities.FirstOrDefault();
            if (_limitedActivities.Length == 0) LimitedStatus.Text = L.Text("当前没有可用的限时活动。");
        }
        catch (Exception ex) { LimitedStatus.Text = ex.Message; _logger?.Warn(ex.Message); }
    }

    private void RestoreLimitedDaily(LimitedEventDailySettings saved)
    {
        try
        {
            var activity = saved.ActivityId is int id ? _limitedActivities.FirstOrDefault(e => e.Id == id) : _limitedActivities.FirstOrDefault();
            var item = saved.CreateItem(activity?.Work);
            item.PropertyChanged += DailyTask_StateChanged;
            _dailyTasks.Insert(Math.Clamp(saved.Index, 0, _dailyTasks.Count), item);
            if (activity is not null && Equals(activity, LimitedActivity.SelectedItem))
                ShowLimitedDaily(saved, selectActivity: false);
            UpdateDailySelectAllState();
        }
        catch (InvalidOperationException ex) { LimitedStatus.Text = ex.Message; }
    }

    private void AddLimitedDaily_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _windowTasks.IsStopping) return;
        if (LimitedActivity.SelectedItem is not LimitedEventDefinition activity) { LimitedStatus.Text = L.Text("当前没有可用的限时活动。"); return; }
        var existing = _dailyTasks.FirstOrDefault(task => task.LimitedEventSelection is { } entry &&
            (entry.ActivityId ?? _limitedActivities.FirstOrDefault()?.Id) == activity.Id);
        var choice = new LimitedEventDailySettings(IncludeStages.IsChecked == true, IncludeBoss.IsChecked == true,
            IncludeMedals.IsChecked == true, Enum.Parse<FierceEnemyDifficulty>((string)((ComboBoxItem)LimitedDifficulty.SelectedItem).Content),
            existing?.IsChecked ?? true, MissionRewards: IncludeMissionRewards.IsChecked == true, ActivityId: activity.Id);
        if (!choice.Stages && !choice.Boss && !choice.Medals && !choice.ClaimRewards) { LimitedStatus.Text = L.Text("请选择有效的限时活动子任务。"); return; }
        var item = choice.CreateItem(activity.Work);
        item.PropertyChanged += DailyTask_StateChanged;
        if (existing is null)
        {
            var ap = _dailyTasks.FirstOrDefault(t => t.Kind == DailyTaskKind.ConsumeAp);
            _dailyTasks.Insert(ap is null ? _dailyTasks.Count : _dailyTasks.IndexOf(ap), item);
        }
        else
        {
            existing.PropertyChanged -= DailyTask_StateChanged;
            _dailyTasks[_dailyTasks.IndexOf(existing)] = item;
        }
        LimitedStatus.Text = $"{item.Name}：{choice.Describe()}";
        SaveDailyPreferences(config =>
        {
            var tasks = config.GetLimitedDailyTasks();
            tasks.RemoveAll(entry => (entry.ActivityId ?? _limitedActivities.FirstOrDefault()?.Id) == activity.Id);
            tasks.Add(choice);
            UpdateDynamicDailyPositions(config);
        });
        UpdateDailySelectAllState();
        UpdateBusyState();
    }

    private async Task RunLimitedDailyTaskAsync(string serial, LimitedEventDailySettings choice, CancellationToken ct, bool allowAnnouncement)
    {
        var activity = choice.ActivityId is int id ? _limitedActivities.FirstOrDefault(e => e.Id == id) : _limitedActivities.FirstOrDefault();
        if (activity is null) throw new InvalidOperationException(L.Text("所选限时活动已不在配置中，请重新添加每日任务。"));
        var stages = CreateEventStages(serial, activity);
        var destination = choice.Stages ? EventStagesService.Destination.Stages : choice.ClaimRewards ? EventStagesService.Destination.Story :
            choice.Boss ? EventStagesService.Destination.Boss : EventStagesService.Destination.Supply;
        await NavigateLimitedAsync(serial, activity, destination, ct, allowAnnouncement);
        if (choice.Stages)
        {
            AccountStatusText.Text = L.Text("限时活动每日使命");
            LimitedStatus.Text = await RunEventStagesDailyAsync(serial, ct, choice.ClaimRewards, activity,
                choice.Boss ? async token =>
                {
                    await RunBossAsync(token, returnToStory: true);
                    AccountStatusText.Text = L.Text("限时活动每日使命");
                } : null);
        }
        else if (choice.ClaimRewards)
        {
            AccountStatusText.Text = L.Text("领取限时活动使命奖励");
            await stages.ClaimFromStoryAsync(ct);
        }
        if (choice.Boss && !choice.Stages) await RunBossAsync(ct, choice.Medals);
        async Task RunBossAsync(CancellationToken token, bool returnToStory)
        {
            AccountStatusText.Text = L.Text("BOSS 战斗");
            var service = new LimitedEventBossService(_automation!, GetTextOcr(), _logger!, serial, GetRecognitionEvidence()) { EntryPhase = stages };
            var completed = await service.RunAsync(choice.Difficulty, token);
            if (!completed && !service.SkipLockedOnList) _logger!.Info(LimitedStatus.Text = L.Text("BOSS 战斗未解锁，已跳过。"));
            if (returnToStory && (completed || service.SkipLockedOnList)) await stages.ReturnFromBossAsync(token);
        }
        if (choice.Medals)
        {
            AccountStatusText.Text = L.Text("奖章机体补给");
            var completed = await new MedalExchangeService(_automation!, GetTextOcr(), _logger!, serial, GetRecognitionEvidence()) { EntryPhase = stages }.RunAsync(ct);
            if (!completed) _logger!.Info(LimitedStatus.Text = L.Text("奖章机体补给未解锁，已跳过。"));
        }
    }
}
