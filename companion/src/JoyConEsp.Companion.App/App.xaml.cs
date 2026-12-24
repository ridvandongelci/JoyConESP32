using System.Windows;
using JoyConEsp.Companion.Amiibo;
using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.App.Views.Windows;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App;

/// <summary>
/// WPF application. Startup order: settings → theme → profiles/amiibo → input
/// engine and dongle manager → tray → window → hosted services. Exit releases
/// input, saves state and disposes the backend.
/// </summary>
public partial class App : Application
{
    private readonly IHost _host;
    private readonly CommandLineOptions _options;
    private readonly SingleInstance _instance;
    private ILogger<App>? _log;
    private bool _exiting;

    public App(IHost host, CommandLineOptions options, SingleInstance instance)
    {
        _host = host;
        _options = options;
        _instance = instance;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        CrashHandler.InstallDispatcherHandler(this);
        ScrollChaining.Register();
        SessionEnding += (_, _) => _ = ExitAsync();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            await StartAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            CrashHandler.Report(ex, fatal: true, source: "Startup");
            Shutdown(1);
        }
    }

    private async Task StartAsync()
    {
        var sp = _host.Services;
        _log = sp.GetRequiredService<ILogger<App>>();

        var settingsStore = sp.GetRequiredService<ISettingsStore>();
        await settingsStore.LoadAsync().ConfigureAwait(true);
        var settings = settingsStore.Current;
        LoggingSetup.SetVerbose(settings.VerboseLogging || _options.Verbose);

        sp.GetRequiredService<ThemeService>().Apply(settings.Theme);

        await LoadSafelyAsync("profiles", () => sp.GetRequiredService<IProfileStore>().LoadAsync()).ConfigureAwait(true);
        await LoadSafelyAsync("amiibo library", () => sp.GetRequiredService<IAmiiboLibrary>().LoadAsync()).ConfigureAwait(true);
        await sp.GetRequiredService<ProfileManager>().InitializeAsync().ConfigureAwait(true);

        var engine = sp.GetRequiredService<IInputEngine>();
        try
        {
            engine.ApplySettings(settings.Capture);
            engine.SetPadAxisLayouts(settings.PadAxisLayouts);
            engine.Start();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "The input engine failed to start");
        }

        var dongle = sp.GetRequiredService<IDongleManager>();
        dongle.PreferredDongleAddress = settings.DongleAddress;
        dongle.AutoReconnect = settings.AutoConnect;
        sp.GetRequiredService<DeviceLogBuffer>();
        sp.GetRequiredService<AmiiboController>();
        sp.GetRequiredService<LicenceService>();
        sp.GetRequiredService<FirmwareUpdateState>();
        try
        {
            dongle.Start();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "The dongle manager failed to start");
        }

        sp.GetRequiredService<StartupRegistration>().Sync(settings.StartWithWindows);
        sp.GetRequiredService<TrayService>().Initialize();

        var window = sp.GetRequiredService<MainWindow>();
        var shell = (AppShellHost)sp.GetRequiredService<IAppShell>();
        shell.Attach(window, ExitAsync);
        MainWindow = window;

        bool onboarding = (!settings.OnboardingCompleted && !_options.SkipOnboarding) || _options.ForceOnboarding;
        window.ShowOnboarding(onboarding);
        if (!onboarding && Enum.TryParse<AppPage>(_options.StartPage, ignoreCase: true, out var startPage))
        {
            window.Navigate(startPage);
        }

        bool trayAvailable = settings.MinimizeToTray || settings.CloseToTray;
        bool startHidden = !onboarding && trayAvailable && (_options.Minimized || settings.StartMinimized);
        if (!startHidden) window.Show();
        _log.LogInformation("Main window {State}; onboarding={Onboarding}", startHidden ? "hidden in tray" : "shown", onboarding);

        _instance.ListenForShowRequests(() => Dispatcher.BeginInvoke(shell.ShowMainWindow));

        await _host.StartAsync().ConfigureAwait(true);

        if (settings.CaptureOnStartup && !onboarding)
            engine.CaptureEnabled = true;
    }

    private async Task LoadSafelyAsync(string what, Func<Task> load)
    {
        try
        {
            await load().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log?.LogError(ex, "Loading the {What} failed", what);
        }
    }

    /// <summary>Releases input, saves state, stops services and shuts down. Idempotent.</summary>
    public async Task ExitAsync()
    {
        if (_exiting) return;
        _exiting = true;
        var sp = _host.Services;
        _log?.LogInformation("Exiting");
        try
        {
            var engine = sp.GetRequiredService<IInputEngine>();
            engine.CaptureEnabled = false;
            engine.StopAllMacros();

            var dongle = sp.GetRequiredService<IDongleManager>();
            if (dongle.Connection is { } conn)
            {
                try
                {
                    await conn.ClearInputAsync().WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    _log?.LogDebug(ex, "Clearing input on exit failed");
                }
            }

            if (MainWindow is MainWindow w) w.CloseForExit();
            await sp.GetRequiredService<ISettingsStore>().SaveAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(true);
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await _host.StopAsync(stopCts.Token).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Error during shutdown");
        }
        finally
        {
            try { sp.GetRequiredService<TrayService>().Dispose(); } catch (Exception) { }
            Shutdown(0);
        }
    }
}
