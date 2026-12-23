using JoyConEsp.Companion.App.ViewModels;

namespace JoyConEsp.Companion.App.Views.Pages;

public partial class DevicePage : PageBase
{
    private readonly DeviceViewModel _viewModel;

    public DevicePage(DeviceViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        viewModel.LogAppended += (_, _) => ScrollLogToEnd();
    }

    private void ScrollLogToEnd()
    {
        if (!_viewModel.AutoScroll || !IsVisible || LogList.Items.Count == 0) return;
        LogList.ScrollIntoView(LogList.Items[^1]);
    }
}
