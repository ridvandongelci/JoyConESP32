using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.App.ViewModels;
using JoyConEsp.Companion.App.ViewModels.Onboarding;
using JoyConEsp.Companion.App.Views.Onboarding;
using JoyConEsp.Companion.App.Views.Pages;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wpf.Ui;
using ThemeService = JoyConEsp.Companion.App.Services.ThemeService;
using Wpf.Ui.Controls;

namespace JoyConEsp.Companion.App.Views.Windows;

/// <summary>The main window: navigation shell or the setup wizard, plus dialogs and snackbars.</summary>
public partial class MainWindow : FluentWindow
{
    private readonly IServiceProvider _services;
    private readonly ISettingsStore _settings;
    private readonly AppBusyState _busy;
    private readonly IInputEngine _engine;
    private readonly ILogger<MainWindow> _log;
    private bool _allowClose;
    private bool _shownTrayHint;

    public MainWindow(MainWindowViewModel viewModel, IServiceProvider services, ContentDialogService dialogs, ISnackbarService snackbar,
        ThemeService theme, ISettingsStore settings, AppBusyState busy, IInputEngine engine, ILogger<MainWindow> log)
    {
        ViewModel = viewModel;
        _services = services;
        _settings = settings;
        _busy = busy;
        _engine = engine;
        _log = log;
        DataContext = viewModel;
        InitializeComponent();

        RootNavigation.SetServiceProvider(services);
        dialogs.SetDialogHost(DialogHost);
        snackbar.SetSnackbarPresenter(SnackbarPresenter);
        theme.Attach(this);
        RestorePlacement();

        Activated += (_, _) => _engine.SetAppFocused(true);
        Deactivated += (_, _) => _engine.SetAppFocused(false);
        StateChanged += OnStateChanged;
        Closing += OnClosing;
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;
    }

    public MainWindowViewModel ViewModel { get; }

    public event EventHandler? VisibilityStateChanged;

    public void ShowOnboarding(bool show)
    {
        if (show)
        {
            var vm = _services.GetRequiredService<OnboardingViewModel>();
            var view = new OnboardingView { DataContext = vm };
            OnboardingHost.Content = view;
            ViewModel.ShowOnboarding = true;
            vm.Start();
        }
        else
        {
            if (OnboardingHost.Content is OnboardingView { DataContext: OnboardingViewModel old }) old.Dispose();
            OnboardingHost.Content = null;
            ViewModel.ShowOnboarding = false;
            Navigate(AppPage.Dashboard);
        }
    }

    public void Navigate(AppPage page)
    {
        if (ViewModel.ShowOnboarding) return;
        Type type = page switch
        {
            AppPage.Controls => typeof(ControlsPage),
            AppPage.Macros => typeof(MacrosPage),
            AppPage.Amiibo => typeof(AmiiboPage),
            AppPage.Device => typeof(DevicePage),
            AppPage.Settings => typeof(SettingsPage),
            AppPage.Licence => typeof(LicencePage),
            AppPage.About => typeof(AboutPage),
            _ => typeof(DashboardPage),
        };
        if (!RootNavigation.IsLoaded)
        {
            // The NavigationView can only navigate once its template is applied.
            RoutedEventHandler? handler = null;
            handler = (_, _) =>
            {
                RootNavigation.Loaded -= handler;
                Navigate(page);
            };
            RootNavigation.Loaded += handler;
            return;
        }
        try
        {
            RootNavigation.Navigate(type);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Navigation to {Page} failed", page);
        }
    }

    /// <summary>Lets the next Close() really close (Exit from the tray or menu).</summary>
    public void CloseForExit()
    {
        _allowClose = true;
        SavePlacement();
        Close();
    }

    public void SavePlacement()
    {
        try
        {
            var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            if (bounds.Width < 100 || bounds.Height < 100 || double.IsInfinity(bounds.Left)) return;
            var placement = new WindowPlacement
            {
                Left = bounds.Left,
                Top = bounds.Top,
                Width = bounds.Width,
                Height = bounds.Height,
                Maximized = WindowState == WindowState.Maximized,
            };
            _ = _settings.UpdateAsync(s => s.Window = placement);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Could not save the window placement");
        }
    }

    private void RestorePlacement()
    {
        var p = _settings.Current.Window;
        if (p is null || p.Width < MinWidth || p.Height < MinHeight) return;

        // Only restore if the window would be visible on the current desktop (monitor layout may have changed).
        var desktop = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var rect = new Rect(p.Left, p.Top, p.Width, p.Height);
        rect.Intersect(desktop);
        if (rect.IsEmpty || rect.Width < 200 || rect.Height < 150) return;

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = p.Left;
        Top = p.Top;
        Width = Math.Min(p.Width, desktop.Width);
        Height = Math.Min(p.Height, desktop.Height);
        if (p.Maximized) Loaded += (_, _) => WindowState = WindowState.Maximized;
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _settings.Current.MinimizeToTray && !ViewModel.ShowOnboarding)
        {
            Hide();
        }
        VisibilityStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_busy.IsFlashing)
        {
            // Never interrupt a firmware write.
            e.Cancel = true;
            _allowClose = false;
            System.Windows.MessageBox.Show(this,
                "Firmware is being installed. Please wait until it finishes before closing the app.",
                "Installing firmware", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }

        if (_allowClose) return;

        if (_settings.Current.CloseToTray)
        {
            e.Cancel = true;
            SavePlacement();
            Hide();
            VisibilityStateChanged?.Invoke(this, EventArgs.Empty);
            if (!_shownTrayHint)
            {
                _shownTrayHint = true;
                _services.GetRequiredService<TrayService>().ShowBalloon(
                    "Still running", "ESPCon keeps running in the notification area. Right-click the icon to exit.",
                    NotifyKind.Info, null);
            }
            return;
        }

        // Closing without tray: exit the app.
        e.Cancel = true;
        _services.GetRequiredService<IAppShell>().Exit();
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // While "Press a key…" is open the key is for the binding, not the window: the input engine
        // normally keeps it from us, but when Windows skips its hook the key arrives here too, and Space or
        // Enter would press whatever button has focus behind the overlay.
        if (ViewModel.Listen.IsOpen || IsCapturedKey(e))
        {
            e.Handled = true;
            return;
        }
        if (ViewModel.StickSetup.IsOpen || ViewModel.ButtonSetup.IsOpen)
        {
            if (e.Key == Key.Escape)
            {
                ViewModel.StickSetup.Cancel();
                ViewModel.ButtonSetup.Cancel();
            }
            e.Handled = true;
            return;
        }
        // Ctrl+1..8 jump between pages (keyboard navigation).
        if (Keyboard.Modifiers != System.Windows.Input.ModifierKeys.Control || ViewModel.ShowOnboarding) return;
        AppPage? page = e.Key switch
        {
            Key.D1 => AppPage.Dashboard,
            Key.D2 => AppPage.Controls,
            Key.D3 => AppPage.Macros,
            Key.D4 => AppPage.Amiibo,
            Key.D5 => AppPage.Device,
            Key.D6 => AppPage.Settings,
            Key.D7 => AppPage.Licence,
            Key.D8 => AppPage.About,
            _ => null,
        };
        if (page is AppPage p)
        {
            Navigate(p);
            e.Handled = true;
        }
    }

    private void OnPreviewKeyUp(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // Buttons click on Space key-up.
        if (ViewModel.Listen.IsOpen || ViewModel.StickSetup.IsOpen || ViewModel.ButtonSetup.IsOpen || IsCapturedKey(e)) e.Handled = true;
    }

    /// <summary>
    /// While capture is on, keys mapped to the Switch, plus Space and Enter, don't reach the window's
    /// controls. Space and Enter press the button with focus, which after a click is often the Capture
    /// switch, so an unbound Space turned capture off. Mapped keys normally never get here (the keyboard
    /// hook blocks them), but they do when Windows skips the hook for a moment.
    /// </summary>
    private bool IsCapturedKey(System.Windows.Input.KeyEventArgs e)
    {
        var engine = _services.GetRequiredService<IInputEngine>();
        if (engine.CaptureState != CaptureState.Active) return false;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Space or Key.Enter) return true;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return false;
        foreach (var b in engine.Profile.Bindings)
        {
            if (b.Source is { Kind: InputSourceKind.Key } src && src.Code == vk) return true;
        }
        return false;
    }

    private void ConnectionPill_Click(object sender, MouseButtonEventArgs e) => Navigate(AppPage.Device);
}
