using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace JoyConEsp.Companion.App.Infrastructure;

/// <summary>
/// Passes the mouse wheel on to the enclosing scroll area when a nested one can't scroll any further.
/// </summary>
/// <remarks>
/// WPF's <see cref="ScrollViewer"/> marks every wheel event as handled, even when it is already at the
/// top or bottom or has nothing to scroll. A list or text box inside a scrolling page then swallows the
/// wheel and the page stops scrolling while the pointer is over it. This handler runs before the
/// ScrollViewer's own one. If that ScrollViewer can't move in the wheel's direction, the handler takes
/// the event and raises it again on the ScrollViewer's parent, so it bubbles to the next scroll area out.
/// </remarks>
public static class ScrollChaining
{
    private static bool _registered;

    public static void Register()
    {
        if (_registered)
        {
            return;
        }

        _registered = true;
        EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.MouseWheelEvent,
            new MouseWheelEventHandler(OnMouseWheel));
    }

    private static void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0 || sender is not ScrollViewer viewer)
        {
            return;
        }

        if (CanScroll(viewer, e.Delta))
        {
            return;
        }

        var parent = FindParentElement(viewer);
        if (parent is null)
        {
            return;
        }

        e.Handled = true;
        parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = viewer,
        });
    }

    private static bool CanScroll(ScrollViewer viewer, int delta)
    {
        if (viewer.ScrollableHeight <= 0 || viewer.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled)
        {
            return false;
        }

        // Wheel up (positive delta) moves towards the top.
        return delta > 0
            ? viewer.VerticalOffset > 0
            : viewer.VerticalOffset < viewer.ScrollableHeight - 0.5;
    }

    private static UIElement? FindParentElement(DependencyObject child)
    {
        var current = VisualTreeHelper.GetParent(child) ?? LogicalTreeHelper.GetParent(child);
        while (current is not null and not UIElement)
        {
            current = VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current);
        }

        return current as UIElement;
    }
}
