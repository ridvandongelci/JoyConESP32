using JoyConEsp.Companion.App.ViewModels;

namespace JoyConEsp.Companion.App.Views.Pages;

public partial class SettingsPage : PageBase
{
    public SettingsPage(SettingsViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
