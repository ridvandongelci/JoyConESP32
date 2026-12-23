using JoyConEsp.Companion.App.ViewModels;

namespace JoyConEsp.Companion.App.Views.Pages;

public partial class MacrosPage : PageBase
{
    public MacrosPage(MacrosViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
