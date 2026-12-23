using JoyConEsp.Companion.App.ViewModels;

namespace JoyConEsp.Companion.App.Views.Pages;

public partial class AboutPage : PageBase
{
    public AboutPage(AboutViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
