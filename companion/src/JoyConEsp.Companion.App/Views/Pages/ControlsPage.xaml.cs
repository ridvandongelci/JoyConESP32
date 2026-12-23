using System.Windows;
using JoyConEsp.Companion.App.ViewModels;

namespace JoyConEsp.Companion.App.Views.Pages;

public partial class ControlsPage : PageBase
{
    public ControlsPage(ControlsViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }

    /// <summary>Chips and "more" buttons open their menu on a normal click, not only on right-click.</summary>
    private void OnChipClick(object sender, RoutedEventArgs e) => OpenMenu(sender);

    private void OnMoreClick(object sender, RoutedEventArgs e) => OpenMenu(sender);

    private static void OpenMenu(object sender)
    {
        if (sender is FrameworkElement { ContextMenu: { } menu } element)
        {
            menu.PlacementTarget = element;
            menu.DataContext = element.DataContext;
            menu.IsOpen = true;
        }
    }
}
