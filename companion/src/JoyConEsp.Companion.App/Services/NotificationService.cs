using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.Logging;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace JoyConEsp.Companion.App.Services;

public enum NotifyKind
{
    Info,
    Success,
    Warning,
    Error,
}

public interface INotificationService
{
    /// <summary>
    /// In-app snackbar while the window is visible. When the window is hidden or
    /// minimized and <paramref name="important"/> is set, a tray notification instead
    /// (if the user allows notifications). Safe to call from any thread.
    /// </summary>
    void Notify(string title, string message, NotifyKind kind = NotifyKind.Info, bool important = false, Action? onClick = null);
}

public sealed class NotificationService : INotificationService
{
    private readonly ISnackbarService _snackbar;
    private readonly IAppShell _shell;
    private readonly TrayService _tray;
    private readonly ISettingsStore _settings;
    private readonly IUiDispatcher _ui;
    private readonly ILogger<NotificationService> _log;

    public NotificationService(ISnackbarService snackbar, IAppShell shell, TrayService tray, ISettingsStore settings,
        IUiDispatcher ui, ILogger<NotificationService> log)
    {
        _snackbar = snackbar;
        _shell = shell;
        _tray = tray;
        _settings = settings;
        _ui = ui;
        _log = log;
    }

    public void Notify(string title, string message, NotifyKind kind = NotifyKind.Info, bool important = false, Action? onClick = null)
    {
        _log.LogInformation("Notify [{Kind}] {Title}: {Message}", kind, title, message);
        _ui.Post(() =>
        {
            if (_shell.IsWindowVisible && _snackbar.GetSnackbarPresenter() is not null)
            {
                var (appearance, symbol) = kind switch
                {
                    NotifyKind.Success => (ControlAppearance.Success, SymbolRegular.CheckmarkCircle24),
                    NotifyKind.Warning => (ControlAppearance.Caution, SymbolRegular.Warning24),
                    NotifyKind.Error => (ControlAppearance.Danger, SymbolRegular.ErrorCircle24),
                    _ => (ControlAppearance.Secondary, SymbolRegular.Info24),
                };
                _snackbar.Show(title, message, appearance, new SymbolIcon(symbol), TimeSpan.FromSeconds(kind == NotifyKind.Error ? 8 : 4));
            }
            else if (important && _settings.Current.ShowNotifications)
            {
                _tray.ShowBalloon(title, message, kind, onClick);
            }
        });
    }
}
