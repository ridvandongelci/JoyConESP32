using JoyConEsp.Companion.Amiibo;
using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.Core;
using JoyConEsp.Companion.App.ViewModels;
using JoyConEsp.Companion.App.ViewModels.Onboarding;
using JoyConEsp.Companion.App.Views.Pages;
using JoyConEsp.Companion.App.Views.Windows;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Settings;
using JoyConEsp.Companion.Updates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wpf.Ui;
using ThemeService = JoyConEsp.Companion.App.Services.ThemeService;

namespace JoyConEsp.Companion.App;

/// <summary>Composition root of the desktop app.</summary>
public static class ServiceRegistration
{
    public static IServiceCollection AddCompanionApp(this IServiceCollection services, CommandLineOptions options)
    {
        AddBackendServices(services, demo: options.Demo);

        // Infrastructure
        services.AddSingleton<IUiDispatcher, UiDispatcher>();
        services.AddSingleton<ContentDialogService>();
        services.AddSingleton<IContentDialogService>(sp => sp.GetRequiredService<ContentDialogService>());
        services.AddSingleton<ISnackbarService, SnackbarService>();

        // App services
        services.AddSingleton<AppShellHost>();
        services.AddSingleton<IAppShell>(sp => sp.GetRequiredService<AppShellHost>());
        services.AddSingleton<AppBusyState>();
        services.AddSingleton<ThemeService>();
        services.AddSingleton<StartupRegistration>();
        services.AddSingleton<TrayService>();
        services.AddSingleton<INotificationService, NotificationService>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<ProfileManager>();
        services.AddSingleton(sp => new ProfileEditSession(
            sp.GetRequiredService<ProfileManager>(), sp.GetRequiredService<IProfileStore>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ProfileEditSession>>()));
        services.AddSingleton(sp => new JoyConEsp.Companion.Firmware.Licensing.LicenceServerClient(
            appVersion: AppInfo.Version,
            logger: sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<JoyConEsp.Companion.Firmware.Licensing.LicenceServerClient>>()));
        services.AddSingleton<LicenceService>();
        services.AddSingleton<AmiiboController>();
        services.AddSingleton<DeviceLogBuffer>();
        services.AddSingleton<DiagnosticsService>();
        services.AddSingleton<ControllerLinkService>();
        services.AddSingleton<LiveInputMonitor>();
        services.AddSingleton<FirmwareUpdateState>();
        services.AddSingleton<FirmwareInstallService>();
        services.AddSingleton<AppUpdateService>();
        services.AddSingleton<IAppUpdateService>(sp => sp.GetRequiredService<AppUpdateService>());

        // Hosted services (started after the window is shown)
        services.AddSingleton<ControllerPipeline>();
        services.AddHostedService(sp => sp.GetRequiredService<ControllerPipeline>());
        services.AddSingleton<CaptureOverlayService>();
        services.AddHostedService(sp => sp.GetRequiredService<CaptureOverlayService>());
        services.AddHostedService<UpdateCoordinator>();

        // View models
        services.AddSingleton<AppStatus>();
        services.AddSingleton<ListenOverlayViewModel>();
        services.AddSingleton<StickSetupViewModel>();
        services.AddSingleton<ButtonSetupViewModel>();
        services.AddSingleton<MainWindowViewModel>();
        services.AddTransient<OnboardingViewModel>();
        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<ControlsViewModel>();
        services.AddSingleton<MacrosViewModel>();
        services.AddSingleton<AmiiboViewModel>();
        services.AddSingleton<DeviceViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<LicenceViewModel>();
        services.AddSingleton<AboutViewModel>();

        // Views (pages are resolved by the NavigationView through the service provider)
        services.AddSingleton<MainWindow>();
        services.AddSingleton<DashboardPage>();
        services.AddSingleton<ControlsPage>();
        services.AddSingleton<MacrosPage>();
        services.AddSingleton<AmiiboPage>();
        services.AddSingleton<DevicePage>();
        services.AddSingleton<SettingsPage>();
        services.AddSingleton<LicencePage>();
        services.AddSingleton<AboutPage>();

        return services;
    }

    /// <summary>
    /// The real backends: Core (paths, settings, discovery, dongle manager, amiibo library),
    /// Firmware (package reader, feed client, ROM flasher) and Input (capture engine, profiles).
    /// <paramref name="demo"/> (command line <c>--demo</c>) lists the simulated dongle from the start;
    /// onboarding's "Try without hardware" turns it on at runtime as well.
    /// </summary>
    public static void AddBackendServices(IServiceCollection services, bool demo)
    {
        services.AddCompanionCore(o =>
        {
            o.IncludeSimulatedDevice = demo;
            if (AppInfo.DataDirectoryOverride is { } root)
            {
                o.DataDirectory = Path.Combine(root, "data");
                o.LocalDirectory = AppInfo.LocalDataDirectory;
            }
        });
        services.AddCompanionFirmware();
        services.AddCompanionInput();
    }
}
