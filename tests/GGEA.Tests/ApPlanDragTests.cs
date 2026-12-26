using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using GGEA.App.Tasks;
using GGEA.App.UI;
using Reorder = GGEA.App.UI.ApQueueDrag;

namespace GGEA.Tests;

public sealed class ApPlanDragTests
{
    [Theory]
    [InlineData(0, 3, true, 2)]
    [InlineData(0, 3, false, 3)]
    [InlineData(3, 0, true, 0)]
    [InlineData(3, 0, false, 1)]
    [InlineData(1, 2, true, 1)]
    [InlineData(1, 0, false, 1)]
    public void DropGapAccountsForRemovedRow(int from, int target, bool before, int expected)
        => Assert.Equal(expected, Reorder.InsertionIndex(from, [0.5, 1.5, 2.5, 3.5], target + (before ? .25 : .75)));

    [Theory]
    [InlineData(80)]
    [InlineData(360)]
    public void EdgeScrollStopsOutsideListAndAcrossMiddle(double height)
    {
        double Speed(double y, double x = 60) => Reorder.EdgeSpeed(new Point(x, y), new Size(240, height));
        Assert.True(Speed(1) < Speed(12) && Speed(12) < 0);
        Assert.True(Speed(height - 1) > Speed(height - 12) && Speed(height - 12) > 0);
        Assert.Equal(0, Speed(height / 2));
        Assert.Equal(0, Speed(-1));
        Assert.Equal(0, Speed(height + 1));
        Assert.Equal(0, Speed(1, 241));
    }

    /// <summary>在现有 WPF 测试的 STA 窗口中检查整行起拖、按钮隔离、行间落点、越界取消和撤销。</summary>
    internal static void VerifyVisibleQueue(ApConsumptionView view)
    {
        var list = view.ApQueueList;
        list.UpdateLayout();
        var initial = list.Items.Cast<ApConsumptionWorkItem>().ToArray();
        Assert.True(initial.Length >= 2);
        var first = Assert.IsAssignableFrom<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(0));
        var second = Assert.IsAssignableFrom<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(1));
        Assert.False(list.AllowDrop);
        var drag = view.QueueReorder;
        ApConsumptionWorkItem? Hit(FrameworkElement element, double x = .5, double y = .5)
        {
            var point = element.TranslatePoint(new Point(element.ActualWidth * x, element.ActualHeight * y), list);
            return drag.DragSource(VisualTreeHelper.HitTest(list, point)?.VisualHit);
        }
        var handle = Children(first).OfType<Border>().Single(b => b.Tag is "ReorderHandle");
        Assert.Same(initial[0], drag.DragSource(handle.Child));
        Assert.Same(initial[0], Hit(handle));
        var title = Children(second).OfType<TextBlock>().Single(t => t.Text == initial[1].Work);
        Assert.Same(initial[1], drag.DragSource(title));
        Assert.Same(initial[1], Hit(title));
        Assert.Same(initial[1], Hit(second, .4, .2));
        var buttons = Children(first).OfType<Button>().ToArray();
        Assert.NotEmpty(buttons);
        foreach (var button in buttons)
        {
            Assert.Null(drag.DragSource(button));
            Assert.Null(drag.DragSource(Assert.IsAssignableFrom<Visual>(button.Content)));
            Assert.Null(Hit(button));
        }
        Assert.Null(drag.DragSource(Children(list).OfType<ScrollBar>().First()));
        Assert.Null(drag.DragSource(list));
        Assert.Null(drag.DragSource(view.ApWorkList));
        Point At(ListBoxItem row, double fraction) => row.TranslatePoint(new Point(28, row.ActualHeight * fraction), list);

        bool Drop(ApConsumptionWorkItem item, Point destination)
        {
            var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(item);
            Assert.True(drag.Begin(item, At(row, .5)));
            drag.Preview(destination);
            return drag.Release(destination);
        }
        Assert.False(Drop(initial[1], new Point(-1, 1)));
        Assert.False(Drop(initial[0], new Point(28, list.ActualHeight + 1)));
        Assert.False(Drop(initial[0], At(second, .25)));
        Assert.False(Drop(initial[1], At(first, .75)));
        Assert.Equal(initial, list.Items.Cast<ApConsumptionWorkItem>());

        Assert.True(Drop(Hit(title)!, At(first, .25)));
        Assert.Same(initial[1], list.Items[0]);
        Assert.Same(initial[0], list.Items[1]);
        Assert.True(view.ApUndoButton.IsEnabled);
        view.ApUndoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(initial, list.Items.Cast<ApConsumptionWorkItem>());
    }

    /// <summary>复现长队列滚动后拖动第 16 行的场景。预览只改变原控件位置，松手才改方案。</summary>
    internal static void VerifyLongQueue(ApConsumptionView view, Action<string> render)
    {
        var list = view.ApQueueList;
        var drag = view.QueueReorder;
        var original = list.Items.Cast<ApConsumptionWorkItem>().ToArray();
        render("ap-drag-all");
        var scroll = Children(list).OfType<ScrollViewer>().First();
        var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(15);
        var height = row.ActualHeight;
        scroll.ScrollToVerticalOffset(12 * height);
        render("ap-drag-ready");
        Assert.True(scroll.VerticalOffset > 0);
        var pointer = row.TranslatePoint(new Point(120, height / 2), list);
        var bottom = new Point(pointer.X, pointer.Y + height * 2.13);
        Assert.True(drag.Begin(original[15], pointer));
        drag.Preview(bottom);
        render("ap-drag-dark");
        Assert.Same(row, list.ItemContainerGenerator.ContainerFromIndex(15));
        Assert.Equal(1, Panel.GetZIndex(row));
        Assert.Equal(1, row.Opacity);
        Assert.InRange(((TranslateTransform)row.RenderTransform).Y, 2.1 * height, 2.2 * height);
        Assert.Contains(Children(row).OfType<TextBlock>(), text => text.Text == "18");
        Assert.Equal(original, list.Items.Cast<ApConsumptionWorkItem>());
        drag.Cancel();
        Assert.Equal(0, Panel.GetZIndex(row));
        Assert.True(row.RenderTransform.Value.IsIdentity);
        Assert.Null(row.Tag);
        Assert.Equal(original, list.Items.Cast<ApConsumptionWorkItem>());

        // 预览时继续滚动，指针停在原处，松手时应使用滚动后的落点。
        Assert.True(drag.Begin(original[15], pointer));
        drag.Preview(bottom);
        scroll.ScrollToVerticalOffset(scroll.VerticalOffset + height * 2);
        var app = (GGEA.App.App)Application.Current;
        app.SetTheme(false);
        render("ap-drag-light");
        app.SetTheme(true);
        Assert.Contains(Children(row).OfType<TextBlock>(), text => text.Text == "20");
        for (var index = 16; index <= 19; index++)
        {
            var shifted = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(index);
            Assert.Contains(Children(shifted).OfType<TextBlock>(), text => text.Text == index.ToString());
            Assert.InRange(((TranslateTransform)shifted.RenderTransform).Y, -height - 1, -height + 1);
        }
        int changes = 0;
        var items = (System.Collections.Specialized.INotifyCollectionChanged)list.ItemsSource;
        void Changed(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args) => changes++;
        items.CollectionChanged += Changed;
        Assert.True(drag.Release(bottom));
        items.CollectionChanged -= Changed;
        Assert.Equal(1, changes);
        Assert.Same(original[15], list.Items[19]);
        view.ApUndoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(original, list.Items.Cast<ApConsumptionWorkItem>());
    }

    private static IEnumerable<DependencyObject> Children(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var nested in Children(child)) yield return nested;
        }
    }
}
