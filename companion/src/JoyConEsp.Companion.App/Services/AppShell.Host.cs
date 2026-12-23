using System.Windows;
using JoyConEsp.Companion.App.Views.Windows;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.Services;

/// <summary><see cref="IAppShell"/> backed by the main window. The App attaches the window and the exit handler at startup.</summary>
public sealed class AppShellHost : IAppShell
{
    private readonly ILogger<AppShellHost> _log;
    private MainWindow? _window;
    private Func<Task>? _exit;

    public AppShellHost(ILogger<AppShellHost> log) => _log = log;

    public Window? MainWindow => _window;

    public bool IsWindowVisible => _window is { IsVisible: true } w && w.WindowState != WindowState.Minimized;

    public event EventHandler? WindowVisibilityChanged;

    public void Attach(MainWindow window, Func<Task> exitHandler)
    {
        _window = window;
        _exit = exitHandler;
        window.IsVisibleChanged += (_, _) => WindowVisibilityChanged?.Invoke(this, EventArgs.Empty);
        window.VisibilityStateChanged += (_, _) => WindowVisibilityChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ShowMainWindow() => OnUi(() =>
    {
        if (_window is null) return;
        if (!_window.IsVisible) _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
        // Bring to front even if another app has focus.
        _window.Topmost = true;
        _window.Topmost = false;
        _window.Focus();
    });

    public void HideToTray() => OnUi(() => _window?.Hide());

    public void Navigate(AppPage page) => OnUi(() => _window?.Navigate(page));

    public void StartOnboarding() => OnUi(() => _window?.ShowOnboarding(true));

    public void FinishOnboarding() => OnUi(() => _window?.ShowOnboarding(false));

    public void Exit() => OnUi(() =>
    {
        if (_exit is null)
        {
            Application.Current.Shutdown();
            return;
        }
        _ = RunExitAsync();
    });

    private async Task RunExitAsync()
    {
        try
        {
            await _exit!().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Error while exiting");
            Application.Current.Shutdown();
        }
    }

    private static void OnUi(Action action)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null) return;
        if (d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }
}
