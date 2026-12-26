using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using GGEA.App.Tasks;
using GGEA.App.UI;
using Reorder = GGEA.App.UI.ListReorder<GGEA.App.Tasks.ApConsumptionWorkItem>;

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
        => Assert.Equal(expected, Reorder.InsertionIndex(from, target, before));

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
        Assert.True(list.AllowDrop);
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

        Assert.False(drag.MoveAt(initial[1], new Point(-1, 1)));
        Assert.False(drag.MoveAt(initial[0], new Point(28, list.ActualHeight + 1)));
        Assert.False(drag.MoveAt(initial[0], At(second, .25)));
        Assert.False(drag.MoveAt(initial[1], At(first, .75)));
        Assert.Equal(initial, list.Items.Cast<ApConsumptionWorkItem>());

        Assert.True(drag.MoveAt(Hit(title)!, At(first, .25)));
        Assert.Same(initial[1], list.Items[0]);
        Assert.Same(initial[0], list.Items[1]);
        Assert.True(view.ApUndoButton.IsEnabled);
        view.ApUndoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(initial, list.Items.Cast<ApConsumptionWorkItem>());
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
