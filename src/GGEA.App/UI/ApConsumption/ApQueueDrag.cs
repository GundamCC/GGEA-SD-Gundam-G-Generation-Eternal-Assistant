using System.Collections.Specialized;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using GGEA.App.Tasks;

namespace GGEA.App.UI;

/// <summary>AP 队列只在本列表内排序。移动原行，松手后再提交一次顺序变更。</summary>
internal sealed class ApQueueDrag
{
    private readonly ListBox _list;
    private readonly Action<int, int> _move;
    private ApConsumptionWorkItem? _pressed;
    private Point _start;
    private Point _pointer;
    private ScrollViewer? _scroll;
    private double _initialOffset;
    private ListBoxItem[] _rows = [];
    private double[] _centers = [];
    private int _from;
    private int _target;
    private long _edgeTick;

    internal ApQueueDrag(ListBox list, Action<int, int> move)
    {
        _list = list;
        _move = move;
        list.PreviewMouseLeftButtonDown += OnPress;
        list.PreviewMouseMove += OnMove;
        list.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (_pressed is null) return;
            Release(e.GetPosition(list));
            e.Handled = true;
        };
        list.PreviewKeyDown += (_, e) =>
        {
            if (_pressed is null) return;
            if (e.Key == Key.Escape) Cancel();
            e.Handled = true;
        };
        list.LostMouseCapture += (_, _) => Cancel();
        list.IsVisibleChanged += (_, _) => Cancel();
        list.IsEnabledChanged += (_, _) => Cancel();
        list.SizeChanged += (_, _) => Cancel();
        list.Unloaded += (_, _) => Cancel();
        ((INotifyCollectionChanged)list.Items).CollectionChanged += (_, _) => Cancel();
    }

    internal ApConsumptionWorkItem? DragSource(DependencyObject? source)
    {
        if (!_list.IsEnabled || _list.Items.Count < 2) return null;
        for (; source is not null && source != _list;
             source = source is FrameworkContentElement content ? content.Parent : VisualTreeHelper.GetParent(source))
        {
            if (source is ButtonBase or ScrollBar) return null;
            if (source is ListBoxItem row && ItemsControl.ItemsControlFromItemContainer(row) == _list)
                return row.DataContext as ApConsumptionWorkItem;
        }
        return null;
    }

    private void OnPress(object sender, MouseButtonEventArgs e)
    {
        _start = e.GetPosition(_list);
        // 禁用按钮会把鼠标事件交给父行。实际命中的图形仍能区分按钮、留白与滚动条。
        var work = DragSource(VisualTreeHelper.HitTest(_list, _start)?.VisualHit);
        if (work is null) return;
        _list.Focus();
        if (!_list.CaptureMouse()) return;
        _pressed = work;
        e.Handled = true;
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (_pressed is null) return;
        if (e.LeftButton != MouseButtonState.Pressed) { Cancel(); return; }
        var point = e.GetPosition(_list);
        if (_rows.Length == 0)
        {
            if (Math.Abs(point.X - _start.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(point.Y - _start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            if (!Begin(_pressed, _start)) { Cancel(); return; }
        }
        Preview(point);
        e.Handled = true;
    }

    internal bool Begin(ApConsumptionWorkItem work, Point origin)
    {
        var index = _list.Items.IndexOf(work);
        var count = _list.Items.Count;
        if (index < 0 || count < 2 || !_list.IsEnabled) return false;
        // 队列按像素滚动，所有行已实现。只在起拖时读取一次布局，此后换算滚动偏移即可。
        if (_list.ItemContainerGenerator.ContainerFromIndex(index) is not ListBoxItem active ||
            VisualTreeHelper.GetParent(active) is not Panel panel) return false;
        var top = panel.TranslatePoint(new Point(), _list).Y;
        var rows = new ListBoxItem[count];
        var centers = new double[count];
        for (var i = 0; i < count; i++)
        {
            if (_list.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem { ActualHeight: > 0 } row)
                return false;
            rows[i] = row;
            // 连续起拖时，上一轮的 RenderTransform 可能还没绘制完，使用面板内的原始布局偏移。
            centers[i] = top + VisualTreeHelper.GetOffset(row).Y + row.ActualHeight / 2;
        }
        for (DependencyObject? parent = rows[index]; parent is not null && parent != _list;
             parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not ScrollViewer scroll) continue;
            _scroll = scroll;
            _scroll.ScrollChanged += OnScroll;
            break;
        }
        _initialOffset = _scroll?.VerticalOffset ?? 0;
        _from = _target = index;
        _pressed = work;
        _pointer = _start = origin;
        _rows = rows;
        _centers = centers;
        Panel.SetZIndex(rows[index], 1);
        rows[index].RenderTransform = new TranslateTransform();
        _list.Cursor = Cursors.SizeAll;
        return true;
    }

    private double ScrollDelta => (_scroll?.VerticalOffset ?? 0) - _initialOffset;

    // 指针越过行中心时改变落点。中心坐标始终来自起拖前的布局，避免相邻行让位后反复交换。
    private int Target(Point point)
    {
        if (_rows.Length == 0 || !new Rect(_list.RenderSize).Contains(point)) return -1;
        return InsertionIndex(_from, _centers, point.Y + ScrollDelta);
    }

    internal static int InsertionIndex(int from, double[] centers, double y)
    {
        var match = Array.BinarySearch(centers, y);
        var gap = match < 0 ? ~match : match + 1;
        return gap > from ? gap - 1 : gap;
    }

    internal void Preview(Point point)
    {
        if (_rows.Length == 0) return;
        _pointer = point;
        var target = Target(point);
        if (target < 0) target = _from;
        var row = _rows[_from];
        var y = point.Y - _start.Y + ScrollDelta;
        var shift = (TranslateTransform)row.RenderTransform;
        shift.Y = new Rect(_list.RenderSize).Contains(point)
            ? Math.Clamp(y, _centers[0] - _centers[_from], _centers[^1] - _centers[_from]) : 0;
        if (target != _target)
        {
            // 只更新本次跨过的行。预览编号随位置变化，执行集合和撤销栈仍保持原状。
            for (var i = Math.Min(_target, target); i <= Math.Max(_target, target); i++)
            {
                if (i == _from) continue;
                var position = i > _from && i <= target ? i - 1 : i < _from && i >= target ? i + 1 : i;
                if (position == i) ResetRow(_rows[i]);
                else
                {
                    _rows[i].RenderTransform = new TranslateTransform(0, _centers[position] - _centers[i]);
                    _rows[i].Tag = position + 1;
                }
            }
            row.Tag = target + 1;
            _target = target;
        }
        SetScrolling(_scroll is not null && EdgeSpeed(point, _list.RenderSize) != 0);
    }

    internal bool Release(Point point)
    {
        int from = _from, to = Target(point);
        Cancel();
        if (to < 0 || to == from) return false;
        _move(from, to);
        return true;
    }

    private static void ResetRow(ListBoxItem row)
    {
        row.ClearValue(UIElement.RenderTransformProperty);
        row.ClearValue(FrameworkElement.TagProperty);
    }

    internal void Cancel()
    {
        if (_pressed is null) return;
        _pressed = null;
        SetScrolling(false);
        if (_scroll is not null) _scroll.ScrollChanged -= OnScroll;
        _scroll = null;
        if (_rows.Length != 0)
        {
            _rows[_from].ClearValue(Panel.ZIndexProperty);
            for (var i = Math.Min(_from, _target); i <= Math.Max(_from, _target); i++) ResetRow(_rows[i]);
            _rows = [];
            _centers = [];
            _list.ClearValue(FrameworkElement.CursorProperty);
        }
        if (_list.IsMouseCaptured) _list.ReleaseMouseCapture();
    }

    private void OnScroll(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0) Preview(_pointer);
    }

    internal static double EdgeSpeed(Point point, Size size)
    {
        if (size.Height <= 0 || !new Rect(size).Contains(point)) return 0;
        var band = Math.Min(36, size.Height / 4);
        if (point.Y < band) return point.Y / band - 1;
        return Math.Max(0, 1 - (size.Height - point.Y) / band);
    }

    // 只在指针停留于边缘时逐帧滚动。按时间而非帧数计算距离，避免受显示器刷新率影响。
    private void SetScrolling(bool enabled)
    {
        if (enabled == (_edgeTick != 0)) return;
        if (enabled)
        {
            _edgeTick = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnFrame;
        }
        else
        {
            CompositionTarget.Rendering -= OnFrame;
            _edgeTick = 0;
        }
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        var speed = EdgeSpeed(_pointer, _list.RenderSize);
        if (_scroll is null || speed == 0 || !_list.IsMouseCaptured ||
            (speed > 0 ? _scroll.VerticalOffset >= _scroll.ScrollableHeight : _scroll.VerticalOffset <= 0))
        {
            SetScrolling(false);
            return;
        }
        var elapsed = Math.Min(0.05, Stopwatch.GetElapsedTime(_edgeTick).TotalSeconds);
        _edgeTick = Stopwatch.GetTimestamp();
        _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset + speed * 620 * elapsed);
    }
}
