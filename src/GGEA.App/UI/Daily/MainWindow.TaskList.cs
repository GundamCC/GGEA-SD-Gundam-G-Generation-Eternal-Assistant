using System.Collections.ObjectModel;
using System.Collections.Specialized;
using GGEA.App.Config;
using System.ComponentModel;
using System.Windows;
using GGEA.App.Localization;
using GGEA.App.Tasks;

namespace GGEA.App.UI;

/// <summary>每日任务的列表状态、全选、排序与设置页跳转。</summary>
public partial class MainWindow
{
    private readonly ObservableCollection<DailyTaskItem> _dailyTasks = new();
    private bool _applyingDailyChoices;

    private void ConnectDailyView()
    {
        DailyView.SettingsRequested += OpenDailyTaskSettings;
        DailyView.RemoveRequested += RemoveFierceEnemyTask;
        DailyView.DailySelectAllCheckBox.Click += DailySelectAllCheckBox_Click;
        DailyView.DailyStartButton.Click += DailyStartButton_Click;
        DailyView.Bind(_dailyTasks, message => _logger?.Info(message));
        _dailyTasks.CollectionChanged += (_, change) =>
        {
            if (change.Action == NotifyCollectionChangedAction.Move && !_applyingDailyChoices)
                SaveDailyPreferences(config =>
                {
                    config.DailyTaskOrder = _dailyTasks.Where(task => !task.CanRemove)
                        .Select(task => task.Kind.ToString()).ToArray();
                    UpdateDynamicDailyPositions(config);
                });
        };
    }

    /// <summary>初始化每日任务默认列表；顺序即执行顺序，用户可在界面上拖拽调整。</summary>
    private void InitializeDailyTasks()
    {
        _dailyTasks.Add(new DailyTaskItem
        {
            Kind = DailyTaskKind.HarvestBattleship,
            Name = L.Text("回收战舰（个人基地）"),
            IsChecked = true,
        });
        _dailyTasks.Add(new DailyTaskItem
        {
            Kind = DailyTaskKind.CharacterRequests,
            Name = L.Text("角色要求（个人基地）"),
            IsChecked = true,
        });
        _dailyTasks.Add(new DailyTaskItem
        {
            Kind = DailyTaskKind.ShopFreeGift,
            Name = L.Text("商店购买免费礼包"),
            IsChecked = true,
        });
        _dailyTasks.Add(new DailyTaskItem
        {
            Kind = DailyTaskKind.ClaimRewards,
            Name = L.Text("领取奖励"),
            IsChecked = true,
        });
        _dailyTasks.Add(new DailyTaskItem
        {
            Kind = DailyTaskKind.DevelopOnce,
            Name = L.Text("开发&强化一次"),
            IsChecked = true,
        });
        _dailyTasks.Add(new DailyTaskItem
        {
            Kind = DailyTaskKind.UpgradeStages,
            Name = L.Text("强化培育关卡"),
            IsChecked = true,
        });
        _dailyTasks.Add(new DailyTaskItem
        {
            Kind = DailyTaskKind.ConsumeAp,
            Name = L.Text("消耗AP"),
            IsChecked = true,
        });

        // 订阅勾选与能力状态变化，保持“全选”与当前可执行任务同步。
        foreach (var task in _dailyTasks)
        {
            task.PropertyChanged += DailyTask_StateChanged;
        }

        UpdateDailySelectAllState();
    }

    /// <summary>先还原固定任务，再由活动配置插入动态行。新增任务保留默认勾选并排在已有固定任务后。</summary>
    private void RestoreDailyTasks()
    {
        _applyingDailyChoices = true;
        try
        {
            var tasks = _dailyTasks.ToDictionary(task => task.Kind.ToString());
            var position = 0;
            foreach (var key in _config.DailyTaskOrder ?? [])
            {
                if (key is null || !tasks.Remove(key, out var task)) continue;
                var current = _dailyTasks.IndexOf(task);
                if (current != position) _dailyTasks.Move(current, position);
                position++;
            }
            foreach (var task in _dailyTasks)
            {
                if (_config.DailyTaskChecks?.TryGetValue(task.Kind.ToString(), out var check) == true)
                    task.IsChecked = check;
            }
        }
        finally { _applyingDailyChoices = false; }
        ReloadLimitedActivities();
        var dynamicRows = _config.ReadLimitedDailyTasks()
            .Select(saved => (saved.Index, Restore: (Action)(() => RestoreLimitedDaily(saved)))).ToList();
        if (_config.FierceEnemyDaily is { } fierce)
            dynamicRows.Add((fierce.Index, RestoreFierceEnemyDailyTask));
        foreach (var row in dynamicRows.OrderBy(row => row.Index)) row.Restore();
        UpdateDailySelectAllState();
    }

    /// <summary>同目录多窗口共享配置，只在文件锁内更新本次操作涉及的字段。</summary>
    private void SaveDailyPreferences(Action<AppConfig> change)
    {
        change(_config);
        if (_logger is null) return;
        try
        {
            new ConfigService(_logger).Update(ConfigService.ResolvePath(DefaultConfigFile), change);
        }
        catch (Exception ex)
        {
            var warning = L.Text("每日任务已在当前窗口更新，但保存失败，重启后可能丢失，请检查配置目录。");
            AccountStatusText.Text = LimitedStatus.Text = FierceEnemyAssaultView.FierceEnemyAssaultStatusText.Text = warning;
            _logger.Warn(L.Format($"每日任务保存失败: {ex.Message}"));
        }
    }

    /// <summary>动态行仍使用原配置的勾选字段，避免与固定任务的偏好产生两份真值。</summary>
    private static void SetDailyCheck(AppConfig config, DailyTaskItem task)
    {
        switch (task.Kind)
        {
            case DailyTaskKind.FierceEnemySkip:
                if (config.FierceEnemyDaily is { } fierce) fierce.IsChecked = task.IsChecked;
                break;
            case DailyTaskKind.LimitedEvent:
                var tasks = config.GetLimitedDailyTasks();
                int i = tasks.FindIndex(entry => entry.ActivityId == task.LimitedEventSelection?.ActivityId);
                if (i >= 0) tasks[i] = tasks[i] with { IsChecked = task.IsChecked };
                break;
            default:
                (config.DailyTaskChecks ??= new())[task.Kind.ToString()] = task.IsChecked;
                break;
        }
    }

    private void UpdateDynamicDailyPositions(AppConfig config)
    {
        for (var index = 0; index < _dailyTasks.Count; index++)
        {
            var kind = _dailyTasks[index].Kind;
            if (kind == DailyTaskKind.FierceEnemySkip && config.FierceEnemyDaily is { } fierce)
                fierce.Index = index;
            if (_dailyTasks[index].LimitedEventSelection is { } selection)
            {
                var tasks = config.GetLimitedDailyTasks();
                int i = tasks.FindIndex(entry => entry.ActivityId == selection.ActivityId);
                if (i >= 0) tasks[i] = tasks[i] with { Index = index };
            }
        }
    }

    /// <summary>每日任务“全选”只影响当前模拟器支持的任务，避免把禁用项重新写成隐式勾选。</summary>
    private void DailySelectAllCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _windowTasks.IsStopping) return;

        var selectAll = DailyView.DailySelectAllCheckBox.IsChecked == true;
        var available = _dailyTasks.Where(task => task.IsSupported && IsDailyTaskAvailable(task)).ToArray();
        _applyingDailyChoices = true;
        try
        {
            foreach (var task in available) task.IsChecked = selectAll;
        }
        finally { _applyingDailyChoices = false; }
        UpdateDailySelectAllState();
        SaveDailyPreferences(config =>
        {
            foreach (var task in available) SetDailyCheck(config, task);
        });
    }

    /// <summary>任一任务的勾选或支持状态变化时，同步更新“全选”勾选框。</summary>
    private void DailyTask_StateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_applyingDailyChoices) return;
        if (e.PropertyName == nameof(DailyTaskItem.IsChecked) && sender is DailyTaskItem task)
            SaveDailyPreferences(config => SetDailyCheck(config, task));
        if (e.PropertyName is nameof(DailyTaskItem.IsChecked) or nameof(DailyTaskItem.IsSupported))
        {
            UpdateDailySelectAllState();
        }
    }

    /// <summary>仅当所有受支持任务都已勾选时，“全选”显示为勾选状态。</summary>
    private void UpdateDailySelectAllState()
    {
        var supportedTasks = _dailyTasks.Where(task => task.IsSupported && IsDailyTaskAvailable(task)).ToList();
        DailyView.DailySelectAllCheckBox.IsChecked = supportedTasks.Count > 0 && supportedTasks.All(task => task.IsChecked);
    }

    /// <summary>根据每日任务类型切换到对应设置页。</summary>
    private void OpenDailyTaskSettings(DailyTaskItem task)
    {
        switch (task.Kind)
        {
            case DailyTaskKind.CharacterRequests:
                CharacterRequestsTab.IsSelected = true;
                _logger?.Info(L.Text("已打开 角色要求 设置页"));
                break;

            case DailyTaskKind.ClaimRewards:
                RewardTab.IsSelected = true;
                _logger?.Info(L.Text("已打开 奖励 设置页"));
                break;

            case DailyTaskKind.LimitedEvent:
                if (task.LimitedEventSelection is { } choice) ShowLimitedDaily(choice);
                LimitedEventTab.IsSelected = true;
                break;
            case DailyTaskKind.FierceEnemySkip:
                FierceEnemyAssaultTab.IsSelected = true;
                _logger?.Info(L.Text("已打开 强敌来袭 页"));
                break;

            case DailyTaskKind.ConsumeAp:
                ApConsumptionTab.IsSelected = true;
                _logger?.Info(L.Text("已打开 AP 消耗设置页"));
                break;
        }
    }
}
