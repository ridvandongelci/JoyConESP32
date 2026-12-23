using JoyConEsp.Companion.App.ViewModels;

namespace JoyConEsp.Companion.App.Views.Pages;

public partial class DashboardPage : PageBase
{
    public DashboardPage(DashboardViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
