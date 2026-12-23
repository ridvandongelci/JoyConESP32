using System.Windows.Controls;
using JoyConEsp.Companion.App.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace JoyConEsp.Companion.App.Views.Pages;

/// <summary>Base for navigation pages: forwards navigation events to the view model.</summary>
public class PageBase : Page, INavigationAware
{
    public Task OnNavigatedToAsync()
    {
        (DataContext as IPageViewModel)?.OnNavigatedTo();
        return Task.CompletedTask;
    }

    public Task OnNavigatedFromAsync()
    {
        (DataContext as IPageViewModel)?.OnNavigatedFrom();
        return Task.CompletedTask;
    }
}
