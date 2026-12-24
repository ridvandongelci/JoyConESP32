using JoyConEsp.Companion.App.ViewModels;

namespace JoyConEsp.Companion.App.Views.Pages;

public partial class LicencePage : PageBase
{
    public LicencePage(LicenceViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
