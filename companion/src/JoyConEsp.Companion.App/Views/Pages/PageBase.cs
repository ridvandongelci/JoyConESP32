using System.Windows.Controls;
using JoyConEsp.Companion.App.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace JoyConEsp.Companion.App.Views.Pages;

/// <summary>Base for navigation pages: forwards navigation events to the view model.</summary>
public class PageBase : Page, INavigationAware
{
    public PageBase()
    {
        // WPF-UI's NavigationView wraps a page in its own scroll area when the page sets
        // ScrollViewer.CanContentScroll="True". Every page here does its own scrolling, which needs the page
        // sized to the window. Inside the frame's scroll area the page got unlimited height, so its scroll
        // areas and lists never scrolled and swallowed the mouse wheel. Keep this false.
        ScrollViewer.SetCanContentScroll(this, false);
    }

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
