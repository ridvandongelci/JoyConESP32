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
/// ScrollViewer's own one. If that ScrollViewer can't move in the wheel's direction, the handler finds
/// the nearest enclosing ScrollViewer that can and scrolls it directly.
/// <para>It never raises the event again: 1.0.1 to 1.0.4 re-raised it on the parent element, and where
/// that parent's event route led back to the same ScrollViewer, the event went round forever and the
/// app crashed with a stack overflow.</para>
/// </remarks>
public static class ScrollChaining
{
    /// <summary>Pixels one wheel notch scrolls, as WPF's ScrollViewer does (16 px per line).</summary>
    internal static double PixelsPerNotch => Math.Max(1, SystemParameters.WheelScrollLines) * 16.0;

    private const int MaxAncestors = 256;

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
            return; // the ScrollViewer's own handler scrolls it
        }

        if (FindScrollableAncestor(viewer, e.Delta) is not { } outer)
        {
            return; // nothing can scroll: let the ScrollViewer take the event as usual
        }

        e.Handled = true;
        ScrollBy(outer, e.Delta);
    }

    internal static bool CanScroll(ScrollViewer viewer, int delta)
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

    /// <summary>
    /// The nearest ScrollViewer above <paramref name="start"/> that can scroll in the wheel's direction.
    /// The walk is bounded and never visits an element twice, so an unusual tree can't loop it.
    /// </summary>
    internal static ScrollViewer? FindScrollableAncestor(DependencyObject start, int delta)
    {
        var seen = new HashSet<DependencyObject> { start };
        var current = ParentOf(start);
        for (int i = 0; current is not null && i < MaxAncestors; i++)
        {
            if (!seen.Add(current))
            {
                return null;
            }

            if (current is ScrollViewer sv && CanScroll(sv, delta))
            {
                return sv;
            }

            current = ParentOf(current);
        }

        return null;
    }

    private static DependencyObject? ParentOf(DependencyObject child) =>
        (child is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(child) : null)
        ?? LogicalTreeHelper.GetParent(child);

    private static void ScrollBy(ScrollViewer viewer, int delta)
    {
        if (viewer.CanContentScroll)
        {
            // Item-based scrolling: offsets count items, so step by lines like the ScrollViewer itself does.
            for (int i = 0; i < Math.Max(1, SystemParameters.WheelScrollLines); i++)
            {
                if (delta > 0)
                {
                    viewer.LineUp();
                }
                else
                {
                    viewer.LineDown();
                }
            }

            return;
        }

        // Pixel scrolling, in proportion to the delta so high-resolution wheels and touchpads stay smooth.
        double target = viewer.VerticalOffset - delta / 120.0 * PixelsPerNotch;
        viewer.ScrollToVerticalOffset(Math.Clamp(target, 0, viewer.ScrollableHeight));
    }
}
