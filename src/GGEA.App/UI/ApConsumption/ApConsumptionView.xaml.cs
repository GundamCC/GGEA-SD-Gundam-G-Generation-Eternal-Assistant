using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.Tasks;

namespace GGEA.App.UI;

/// <summary>目录与队列仅投影同一批作品。编辑、撤销和执行顺序由核心编辑器统一处理。</summary>
public partial class ApConsumptionView : Grid
{
    // 按对象身份区分入口和用户保存的同名方案，入口只存在于下拉框。
    private sealed class NewProfileEntry
    {
        public string Name => L.Text("新增方案");
    }
    public static object NewProfileAction { get; } = new NewProfileEntry();

    private ApConsumptionPlanEditor? _editor;
    private readonly ObservableCollection<ApConsumptionWorkItem> _queue = [];
    private IReadOnlyList<ApConsumptionWorkItem> _visible = [];
    private string _savedName = string.Empty;
    private Action? _pending;

    internal ApQueueDrag QueueReorder { get; }
    internal bool IsDirty => _editor?.IsDirty == true || ApProfileNameBox.Text.Trim() != _savedName;
    internal event RoutedEventHandler? DeleteProfileRequested;

    public ApConsumptionView()
    {
        InitializeComponent();
        ApQueueList.ItemsSource = _queue;
        QueueReorder = new(ApQueueList, Move);
        foreach (var scope in new[] { ApAllScope, ApMainScope, ApHistoryScope })
            scope.Checked += (_, _) => Filter();
        ApSearchBox.TextChanged += (_, _) => Filter();
        ApSearchBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || ApSearchBox.Text.Length == 0) return;
            ApSearchBox.Clear();
            e.Handled = true;
        };
        ApResetSearch.Click += (_, _) => { ApSearchBox.Clear(); ApSearchBox.Focus(); };
        ApSelectAllButton.Click += (_, _) => SetStages(_visible, null, true);
        ApClearButton.Click += (_, _) => SetStages(_visible, null, false);
        ApRestoreOrder.Click += (_, _) =>
        {
            if (IsEnabled && _editor?.RestoreOrder() == true) Refresh(L.Text("已恢复默认顺序，关卡勾选不变。"));
        };
        ApUndoButton.Click += (_, _) =>
        {
            if (IsEnabled && _editor?.Undo() == true) Refresh(L.Text("已撤销上一步操作。"));
        };
        ApProfileNameBox.TextChanged += (_, _) => UpdateDirty();
        ApContinueButton.Click += (_, _) => CancelPending();
        ApDiscardButton.Click += (_, _) =>
        {
            var apply = _pending;
            CancelPending();
            if (IsEnabled) apply?.Invoke();
        };
    }

    internal void SetCatalog(ObservableCollection<ApConsumptionWorkItem> items)
    {
        _editor = new(items);
        var hasHistory = items.Any(row => row.IsHistory);
        ApHistoryScope.Visibility = hasHistory ? Visibility.Visible : Visibility.Collapsed;
        if (!hasHistory && ApHistoryScope.IsChecked == true) ApAllScope.IsChecked = true;
        Filter();
        AcceptProfile();
    }

    internal void SetProfiles(IEnumerable<ApConsumptionProfile> profiles)
    {
        object[] entries = [NewProfileAction, .. profiles.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];
        ApProfileCombo.ItemsSource = entries;
    }

    internal void BeginNewProfile()
    {
        if (_editor is null || !IsEnabled) return;
        ApProfileCombo.SelectedIndex = -1;
        ApProfileNameBox.Clear();
        _editor.SetStages(_editor.Catalog, null, false);
        _editor.RestoreOrder();
        ApSearchBox.Clear();
        ApAllScope.IsChecked = true;
        ApSelectMode.IsChecked = true;
        Filter();
        AcceptProfile();
        ApPlanStatusText.Text = L.Text("请先在「关卡选择」中勾选要略过的关卡。");
    }

    internal void AcceptProfile()
    {
        _editor?.AcceptChanges();
        _savedName = ApProfileNameBox.Text.Trim();
        Refresh();
    }

    internal void DetachProfile()
    {
        // 删除当前方案后仍可将画面上的勾选另存为新方案。
        _savedName = string.Empty;
        UpdateDirty();
    }

    internal void AskBeforeDiscard(string prompt, string action, Action apply)
    {
        _pending = apply;
        PendingHint.Text = prompt;
        ApDiscardButton.Content = action;
        ProfileBar.Visibility = Visibility.Collapsed;
        PendingBar.Visibility = Visibility.Visible;
        ApContinueButton.Focus();
    }

    internal void CancelPending()
    {
        _pending = null;
        PendingBar.Visibility = Visibility.Collapsed;
        ProfileBar.Visibility = Visibility.Visible;
    }

    private void Filter()
    {
        if (_editor is null) return;
        var scope = ApHistoryScope.IsChecked == true ? ApWorkScope.History :
            ApMainScope.IsChecked == true ? ApWorkScope.Main : ApWorkScope.All;
        var query = ApSearchBox.Text;
        ApSearchHint.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ApResetSearch.Visibility = query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _visible = _editor.Filter(scope, query);
        ApWorkList.ItemsSource = _visible;
        if (_visible.Count > 0) ApWorkList.ScrollIntoView(_visible[0]);
        ApNoMatches.Visibility = _visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var searching = !string.IsNullOrWhiteSpace(query);
        var categoryOnly = !searching && scope != ApWorkScope.All;
        var clearAction = searching ? L.Text("清空结果") : scope switch
        {
            ApWorkScope.History => L.Text("清空历史"),
            ApWorkScope.Main => L.Text("清空主线"),
            _ => L.Text("清空全部"),
        };
        ApClearIcon.Visibility = categoryOnly ? Visibility.Visible : Visibility.Collapsed;
        ApClearLabel.Text = categoryOnly ? L.Text("清空") : clearAction;
        ApClearButton.ToolTip = categoryOnly ? clearAction : L.Text("清除当前列表的勾选，保留其他作品和方案");
        AutomationProperties.SetName(ApClearButton, clearAction);
        UpdateBatchControls();
    }

    // 表头只统计这一列实际存在的作品。部分勾选时先补齐，再次点击才会取消。
    private void UpdateBatchControls()
    {
        ApClearButton.IsEnabled = _visible.Any(item => item.HasSelectedStage);
        ApSelectAllButton.IsEnabled = _visible.Any(item => item.SelectedHardStages.Count < item.HardCount);
        foreach (Button header in ApColumnButtons.Children)
        {
            var stage = Number(header);
            var valid = _visible.Where(item => item.CanSelect(stage)).ToArray();
            header.IsEnabled = valid.Length != 0;
            header.SetResourceReference(Control.ForegroundProperty, header.IsEnabled &&
                valid.All(item => item.SelectedStages.Contains(stage)) ? "Brush.Focus" : "Brush.TextDim");
        }
    }

    private void UpdateDirty() => ApDirty.Visibility = IsDirty ? Visibility.Visible : Visibility.Collapsed;

    private void Refresh(string? status = null)
    {
        if (_editor is null) return;
        CancelPending();
        var plan = _editor.Selected;
        // 失去资格的行退出队列，移动已有行时保留滚动位置与控件焦点。
        for (var i = _queue.Count - 1; i >= 0; i--)
            if (!plan.Contains(_queue[i])) _queue.RemoveAt(i);
        for (var i = 0; i < plan.Count; i++)
        {
            var previous = _queue.IndexOf(plan[i]);
            if (previous < 0) _queue.Insert(i, plan[i]);
            else if (previous != i) _queue.Move(previous, i);
        }
        // WPF 的交替样式索引在 Move 到表头后可能回绕。用同一份队列快照刷新序号和按钮边界。
        ApQueueList.Tag = _queue.ToArray();
        ApCount.Text = L.Format($"已选 {plan.Count} 部作品 · {plan.Sum(row => row.SelectedStages.Count)} 关");
        ApEmptyQueue.Visibility = plan.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ApRestoreOrder.IsEnabled = !plan.SequenceEqual(_editor.Catalog.Where(item => item.HasSelectedStage));
        ApUndoButton.IsEnabled = _editor.CanUndo;
        UpdateDirty();
        UpdateBatchControls();
        if (status is not null) ApPlanStatusText.Text = status;
    }

    private void SetStages(IEnumerable<ApConsumptionWorkItem> rows, int? stage, bool selected, bool hardOnly = false)
    {
        if (!IsEnabled || _editor?.SetStages(rows, stage, selected, hardOnly) != true) return;
        Refresh(L.Text("「执行顺序」包含所有已勾选作品，筛选不影响任务。"));
    }

    private static int Number(FrameworkElement element) => int.Parse((string)element.Tag, CultureInfo.InvariantCulture);

    private void OnColumnClick(object sender, RoutedEventArgs e)
    {
        var stage = Number((Button)sender);
        SetStages(_visible, stage, _visible.Any(row => row.CanSelect(stage) && !row.SelectedStages.Contains(stage)));
    }

    private void OnWorkClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ApConsumptionWorkItem row })
            SetStages([row], null, row.SelectedHardStages.Count != row.HardCount, hardOnly: true);
    }

    private void OnStageClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: ApConsumptionWorkItem row } cell) return;
        var stage = Number(cell);
        SetStages([row], stage, !row.SelectedStages.Contains(stage));
    }

    private void Move(int from, int to)
    {
        if (!IsEnabled || _editor?.Move(from, to) != true) return;
        var work = _queue[from].Work;
        // 与执行集合做同一次移动，避免从首行拖到末行时，逐个移动中间的所有控件。
        _queue.Move(from, to);
        Refresh(L.Format($"已调整顺序：{work} 移动到第 {to + 1} 位。"));
        ApQueueList.ScrollIntoView(_queue[to]);
    }

    private void OnMove(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ApConsumptionWorkItem row } button) return;
        var from = _queue.IndexOf(row);
        Move(from, from + Number(button));
    }

    private void OnMore(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button || !IsEnabled) return;
        menu.PlacementTarget = button;
        menu.IsOpen = true;
    }

    private void OnQueueMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: Button { DataContext: ApConsumptionWorkItem row } } menu) return;
        // 菜单关闭后已脱离窗口可视树，切换主题可能未刷新它的资源。重新打开时沿用当前面板配色。
        foreach (var key in new[] { "Brush.Card", "Brush.Border", "Brush.Text", "Brush.Selection", "Brush.Focus" })
            menu.Resources[key] = FindResource(key);
        var index = _queue.IndexOf(row);
        foreach (MenuItem item in menu.Items)
            item.IsEnabled = index >= 0 && (item.Tag is "Top" ? index > 0 : index < _queue.Count - 1);
    }

    private void OnQueueMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: Button { DataContext: ApConsumptionWorkItem row } } menu ||
            e.OriginalSource is not MenuItem { IsEnabled: true } action) return;
        menu.IsOpen = false;
        Move(_queue.IndexOf(row), action.Tag is "Top" ? 0 : _queue.Count - 1);
    }

    private void OnDeleteProfileRequested(object sender, RoutedEventArgs e) => DeleteProfileRequested?.Invoke(sender, e);
}

/// <summary>首行和末行随每次重新排序而变化，移动按钮始终按当前队列边界启用。</summary>
public sealed class ApQueuePositionConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is not [ApConsumptionWorkItem row, ApConsumptionWorkItem[] order, ..]) return DependencyProperty.UnsetValue;
        var index = Array.IndexOf(order, row);
        if (targetType == typeof(string))
        {
            if (values[2] is int preview) return preview.ToString(culture);
            return index < 0 ? string.Empty : (index + 1).ToString(culture);
        }
        return index >= 0 && (values[2] is "-1" ? index > 0 : index + 1 < order.Length);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>编号按选择页的列顺序展示，实际略过顺序仍由每日任务决定。</summary>
public sealed class ApQueueLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        IReadOnlyList<int> stages => string.Join(" ", stages.Order().Select(stage =>
            stage == HardStageEntry.ExpertIndex ? "EX1" : $"HARD{stage}")),
        _ => string.Empty,
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>主线选关格与内置零件方案使用同一份掉落对应表，不受玩家修改同名方案影响。</summary>
public sealed class ApPartHintConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is not [ApConsumptionWorkItem { IsHistory: false } row, string tag] ||
            !int.TryParse(tag, out var stage) || !row.CanSelect(stage)) return null!;
        var part = stage == HardStageEntry.ExpertIndex
            ? row.WorkId == 21 ? "特殊射击" : null
            : ApConsumptionProfileService.HardPartName(row.WorkId, stage);
        return part is null ? null! : L.Format($"{HardStageEntry.StageLabel(stage)} · 武装强化零件【{L.Text(part)}】");
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
