using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using GGEA.App.Localization;

namespace GGEA.App.UI;

/// <summary>AP 与每日任务列表共用的排序行为和装饰。</summary>
internal sealed class ListReorder<T> where T : class
{
    private readonly ListBox _list;
    private readonly Action<int, int> _move;
    private readonly bool _ignoreButtons;
    private readonly bool _queueMode;
    private readonly DispatcherTimer? _edgeTimer;
    private T? _activeDrag;
    private Point _pointer;
    private ScrollViewer? _scroll;
    private Point _dragStart;
    private T? _draggedItem;
    private DragPreviewAdorner? _dragAdorner;
    private DropIndicatorAdorner? _dropIndicator;

    // 列表与排序组件同生共灭，每个列表单独持有本次手势的预览和插入位置。
    internal ListReorder(ListBox list, ObservableCollection<T> items, Func<T, string> itemName,
        Action<string> report, bool ignoreButtons = false) : this(list, (from, to) =>
    {
        var dragged = items[from];
        items.Move(from, to);
        report(L.Format($"已调整顺序：{itemName(dragged)} 移动到第 {to + 1} 位。"));
    }, ignoreButtons, queueMode: false) { }

    /// <summary>执行顺序列表允许整行拖动。索引对应已选队列，由方案编辑器负责变更和撤销。</summary>
    internal ListReorder(ListBox list, Action<int, int> move)
        : this(list, move, ignoreButtons: true, queueMode: true) { }

    private ListReorder(ListBox list, Action<int, int> move, bool ignoreButtons, bool queueMode)
    {
        _list = list;
        _move = move;
        _queueMode = queueMode;
        _ignoreButtons = ignoreButtons;
        list.PreviewMouseLeftButtonDown += OnMouseDown;
        list.PreviewMouseMove += OnMouseMove;
        if (queueMode)
        {
            _edgeTimer = new DispatcherTimer(DispatcherPriority.Input, list.Dispatcher);
            _edgeTimer.Tick += OnEdgeTick;
            list.PreviewMouseLeftButtonUp += (_, _) => _draggedItem = null;
            list.PreviewDragEnter += OnQueueDragOver;
            list.PreviewDragOver += OnQueueDragOver;
            list.PreviewDragLeave += OnDragLeave;
            list.PreviewDrop += OnQueueDrop;
            list.Unloaded += (_, _) => EndQueueDrag();
            return;
        }
        list.DragOver += OnDragOver;
        list.DragLeave += OnDragLeave;
        list.Drop += OnDrop;
    }

    internal bool DragStarted { get; private set; }

    /// <summary>作品文字、手柄和行内留白都可起拖。按钮内的图形也要沿视觉树追溯到控件本身。</summary>
    internal T? DragSource(DependencyObject? source)
    {
        if (!_list.IsEnabled || (_queueMode && _list.Items.Count < 2)) return null;
        for (; source is not null && source != _list;
             source = source is FrameworkContentElement content ? content.Parent : VisualTreeHelper.GetParent(source))
        {
            if ((_ignoreButtons && source is ButtonBase) || (_queueMode && source is ScrollBar)) return null;
            if (source is ListBoxItem row && ItemsControl.ItemsControlFromItemContainer(row) == _list)
                return row.DataContext as T;
        }
        return null;
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        DragStarted = false;
        _dragStart = e.GetPosition(_list);
        // 禁用的首尾移动按钮可能把鼠标事件交给父行。用实际命中的图形排除这块区域。
        _draggedItem = DragSource(_queueMode ? VisualTreeHelper.HitTest(_list, _dragStart)?.VisualHit
            : e.OriginalSource as DependencyObject);
    }

    /// <summary>鼠标移动超过系统拖拽阈值后启动列表项的移动排序操作。</summary>
    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _draggedItem is null)
        {
            return;
        }

        var current = e.GetPosition(_list);
        if (Math.Abs(current.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var dragged = _draggedItem;
        _draggedItem = null;
        var draggedContainer = _list.ItemContainerGenerator.ContainerFromItem(dragged) as ListBoxItem;
        var adornerLayer = AdornerLayer.GetAdornerLayer(_list);
        if (draggedContainer is not null && adornerLayer is not null)
        {
            draggedContainer.Opacity = 0.55;
            _dragAdorner = new DragPreviewAdorner(_list, draggedContainer);
            _dragAdorner.UpdatePosition(current);
            adornerLayer.Add(_dragAdorner);
        }

        try
        {
            DragStarted = true;
            if (_queueMode)
            {
                _activeDrag = dragged;
                for (DependencyObject? parent = draggedContainer; parent != null && parent != _list;
                     parent = VisualTreeHelper.GetParent(parent))
                {
                    if (parent is not ScrollViewer scroll) continue;
                    _scroll = scroll;
                    _scroll.ScrollChanged += OnQueueScrollChanged;
                    break;
                }
            }
            DragDrop.DoDragDrop(_list, dragged, DragDropEffects.Move);
        }
        finally
        {
            if (_queueMode) EndQueueDrag();
            if (_dragAdorner is not null && adornerLayer is not null)
            {
                adornerLayer.Remove(_dragAdorner);
            }

            if (draggedContainer is not null)
            {
                draggedContainer.Opacity = 1;
            }

            _dragAdorner = null;
            RemoveDropIndicator();
            _list.SelectedItem = null;
        }
    }

    /// <summary>
    /// 拖拽经过列表时，只允许同类型列表项移动，
    /// 并用虚线指示目标行上方或下方的插入位置。
    /// </summary>
    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(T))
            ? DragDropEffects.Move
            : DragDropEffects.None;
        _dragAdorner?.UpdatePosition(e.GetPosition(_list));

        var targetContainer = ItemsControl.ContainerFromElement(
            _list,
            e.OriginalSource as DependencyObject) as ListBoxItem;
        var target = targetContainer?.DataContext as T;
        var dragged = e.Data.GetData(typeof(T)) as T;
        if (target is null || dragged is null)
        {
            RemoveDropIndicator();
            e.Handled = true;
            return;
        }

        var dragIndex = _list.Items.IndexOf(dragged);
        var targetIndex = _list.Items.IndexOf(target);
        if (dragIndex < 0 || targetIndex < 0 || dragIndex == targetIndex)
        {
            RemoveDropIndicator();
        }
        else
        {
            // 目标在拖动行上方时画顶边线，下方时画底边线，与 AntD 示例一致。
            UpdateDropIndicator(targetContainer!, targetIndex < dragIndex);
        }

        e.Handled = true;
    }

    /// <summary>更新虚线插入位置指示线。</summary>
    private void UpdateDropIndicator(ListBoxItem targetContainer, bool showTop)
    {
        var adornerLayer = AdornerLayer.GetAdornerLayer(_list);
        if (adornerLayer is null)
        {
            return;
        }

        if (_dropIndicator is null)
        {
            _dropIndicator = new DropIndicatorAdorner(_list, adornerLayer);
            adornerLayer.Add(_dropIndicator);
        }

        _dropIndicator.UpdatePosition(targetContainer, showTop);
    }

    /// <summary>移除当前插入位置指示线。</summary>
    private void RemoveDropIndicator()
    {
        _dropIndicator?.Remove();
        _dropIndicator = null;
    }

    /// <summary>把拖拽项移动到鼠标所在项的位置，并更新对应可观察集合。</summary>
    private void OnDrop(object sender, DragEventArgs e)
    {
        RemoveDropIndicator();
        MoveItem(e);
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        _edgeTimer?.Stop();
        _pointer = new Point(-1, -1);
        _list.SelectedItem = null;
        RemoveDropIndicator();
    }

    private void MoveItem(DragEventArgs e)
    {
        if (e.Data.GetData(typeof(T)) is not T dragged)
        {
            return;
        }

        var targetContainer = ItemsControl.ContainerFromElement(
            _list,
            e.OriginalSource as DependencyObject) as ListBoxItem;
        var target = targetContainer?.DataContext as T;
        var oldIndex = _list.Items.IndexOf(dragged);
        var newIndex = target is null ? _list.Items.Count - 1 : _list.Items.IndexOf(target);
        if (oldIndex >= 0 && newIndex >= 0 && oldIndex != newIndex)
            _move(oldIndex, newIndex);

        _list.SelectedItem = null;
        e.Handled = true;
    }

    // 拖动预览和释放使用同一套几何规则。移除原项会使它后面的插入缝向前移动一位。
    internal static int InsertionIndex(int from, int target, bool before)
    {
        var gap = before ? target : target + 1;
        return gap > from ? gap - 1 : gap;
    }

    private (int From, int To, ListBoxItem Row, bool Before)? QueueTarget(T dragged, Point point)
    {
        if (!_list.IsEnabled || !new Rect(_list.RenderSize).Contains(point)) return null;
        var from = _list.Items.IndexOf(dragged);
        if (from < 0) return null;
        // 行之间也可以松手。滚动后重新用可见行的位置判定，不能沿用滚动前的鼠标命中对象。
        (int Index, ListBoxItem Row, bool Before)? target = null;
        for (var i = 0; i < _list.Items.Count; i++)
        {
            if (_list.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem { ActualHeight: > 0 } row) continue;
            var top = row.TranslatePoint(new Point(), _list).Y;
            if (top >= _list.ActualHeight) break;
            if (top + row.ActualHeight <= 0) continue;
            target = (i, row, point.Y < top + row.ActualHeight / 2);
            if (point.Y <= top + row.ActualHeight) break;
        }
        if (target is not { } hit) return null;
        var to = InsertionIndex(from, hit.Index, hit.Before);
        return to == from ? null : (from, to, hit.Row, hit.Before);
    }

    internal bool MoveAt(T dragged, Point point)
    {
        if (QueueTarget(dragged, point) is not { } hit) return false;
        _move(hit.From, hit.To);
        return true;
    }

    private void OnQueueDrop(object sender, DragEventArgs e)
    {
        var item = _activeDrag;
        EndQueueDrag();
        e.Effects = item != null && MoveAt(item, e.GetPosition(_list)) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void EndQueueDrag()
    {
        _edgeTimer?.Stop();
        if (_scroll is not null) _scroll.ScrollChanged -= OnQueueScrollChanged;
        _scroll = null;
        _activeDrag = null;
        _draggedItem = null;
        RemoveDropIndicator();
    }

    private void OnQueueDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (_activeDrag is null) return;
        _pointer = e.GetPosition(_list);
        _dragAdorner?.UpdatePosition(_pointer);
        if (ShowQueueTarget()) e.Effects = DragDropEffects.Move;
        if (_scroll is null || EdgeSpeed(_pointer, _list.RenderSize) == 0)
            _edgeTimer!.Stop();
        else if (!_edgeTimer!.IsEnabled)
        {
            // 自定义列表以像素滚动。逻辑滚动的模板一次只能移动一行，需降低频率。
            _edgeTimer.Interval = TimeSpan.FromMilliseconds(ScrollByRow ? 120 : 24);
            _edgeTimer.Start();
        }
    }

    private void OnQueueScrollChanged(object sender, ScrollChangedEventArgs e) => ShowQueueTarget();

    private bool ShowQueueTarget()
    {
        if (_activeDrag is not null && QueueTarget(_activeDrag, _pointer) is { } hit)
        {
            UpdateDropIndicator(hit.Row, hit.Before);
            return true;
        }
        RemoveDropIndicator();
        return false;
    }

    private bool ScrollByRow => _scroll?.CanContentScroll == true && VirtualizingPanel.GetScrollUnit(_list) == ScrollUnit.Item;

    /// <summary>视口边缘越近滚得越快，小窗口保留中间至少一半高度作为静止放置区。</summary>
    internal static double EdgeSpeed(Point point, Size size)
    {
        if (size.Height <= 0 || !new Rect(size).Contains(point)) return 0;
        var band = Math.Min(36, size.Height / 4);
        if (point.Y < band) return point.Y / band - 1;
        return Math.Max(0, 1 - (size.Height - point.Y) / band);
    }

    private void OnEdgeTick(object? sender, EventArgs e)
    {
        var speed = EdgeSpeed(_pointer, _list.RenderSize);
        if (_activeDrag is null || _scroll is null || !_list.IsVisible || !_list.IsEnabled || speed == 0 ||
            (speed > 0 ? _scroll.VerticalOffset >= _scroll.ScrollableHeight : _scroll.VerticalOffset <= 0))
        {
            _edgeTimer!.Stop();
            return;
        }
        var delta = ScrollByRow ? Math.Sign(speed) : Math.Sign(speed) * 2 + speed * 10;
        _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset + delta);
    }

    /// <summary>跟随鼠标显示的列表项半透明拖拽预览。</summary>
    private sealed class DragPreviewAdorner : Adorner
    {
        private readonly VisualBrush _previewBrush;
        private readonly double _previewWidth;
        private readonly double _previewHeight;
        private Point _position;

        public DragPreviewAdorner(UIElement adornedElement, FrameworkElement previewSource)
            : base(adornedElement)
        {
            IsHitTestVisible = false;
            _previewBrush = new VisualBrush(previewSource) { Opacity = 0.88 };
            _previewWidth = previewSource.ActualWidth;
            _previewHeight = previewSource.ActualHeight;
        }

        /// <summary>更新预览左上角附近的鼠标位置并请求重绘。</summary>
        public void UpdatePosition(Point position)
        {
            _position = position;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            var left = Math.Clamp(_position.X + 12, 0, Math.Max(0, AdornedElement.RenderSize.Width - _previewWidth));
            var top = Math.Clamp(_position.Y + 10, 0, Math.Max(0, AdornedElement.RenderSize.Height - _previewHeight));
            drawingContext.DrawRoundedRectangle(
                _previewBrush,
                new Pen((Brush)Application.Current.FindResource("Brush.Accent"), 2),
                new Rect(left, top, _previewWidth, _previewHeight),
                radiusX: 8,
                radiusY: 8);
        }
    }

    /// <summary>虚线插入位置指示线。</summary>
    private sealed class DropIndicatorAdorner : Adorner
    {
        private readonly AdornerLayer _layer;
        private readonly ListBox _listBox;
        private Rect? _line;
        private bool _removed;

        public DropIndicatorAdorner(ListBox listBox, AdornerLayer layer)
            : base(listBox)
        {
            _listBox = listBox;
            _layer = layer;
            IsHitTestVisible = false;
        }

        /// <summary>根据目标行更新指示线；showTop 为 true 时显示在目标行上方。</summary>
        public void UpdatePosition(ListBoxItem target, bool showTop)
        {
            var origin = target.TranslatePoint(new Point(0, 0), _listBox);
            var y = showTop ? origin.Y : origin.Y + target.ActualHeight;
            _line = new Rect(
                origin.X + 3,
                y - 1,
                Math.Max(0, target.ActualWidth - 6),
                2);
            InvalidateVisual();
        }

        /// <summary>从装饰层移除指示线，重复调用安全。</summary>
        public void Remove()
        {
            if (_removed)
            {
                return;
            }

            _removed = true;
            _layer.Remove(this);
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            if (_line is not Rect line)
            {
                return;
            }

            var pen = new Pen((Brush)Application.Current.FindResource("Brush.Accent"), 2)
            {
                DashStyle = new DashStyle(new double[] { 4, 3 }, 0),
            };
            drawingContext.DrawLine(
                pen,
                new Point(line.Left, line.Top + line.Height / 2),
                new Point(line.Right, line.Top + line.Height / 2));
        }
    }
}
