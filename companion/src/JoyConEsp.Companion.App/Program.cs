using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.App.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Velopack;

namespace JoyConEsp.Companion.App;

/// <summary>
/// Entry point: Velopack hooks, single instance, logging, crash handling,
/// the Generic Host (DI) and then the WPF application.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Must run first: handles install/update/uninstall hooks and may exit the process.
        VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ => StartupRegistration.RemoveStatic())
            .Run();

        var options = CommandLineOptions.Parse(args);

        using var instance = new SingleInstance();
        if (!instance.TryAcquire())
        {
            // Already running: bring it to the front unless we were started silently (Windows startup).
            if (!options.Minimized) SingleInstance.SignalExisting();
            return 0;
        }

        LoggingSetup.Configure(options.Verbose);
        CrashHandler.Install();
        Log.Information("{Product} {Version} starting ({Os}, {Runtime}); args: {Args}",
            AppInfo.ProductName, AppInfo.Version, AppInfo.OsDescription, AppInfo.RuntimeDescription, string.Join(' ', args));
        foreach (var note in Core.Settings.AppPaths.MigrationNotes) Log.Information("{Note}", note);

        try
        {
            using var host = BuildHost(options);
            var app = new App(host, options, instance);
            app.InitializeComponent();
            int code = app.Run();
            Log.Information("Exited with code {Code}", code);
            return code;
        }
        catch (Exception ex)
        {
            CrashHandler.Report(ex, fatal: true, source: "Startup");
            return 1;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    private static IHost BuildHost(CommandLineOptions options)
    {
        var builder = new HostApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ContentRootPath = AppContext.BaseDirectory,
            ApplicationName = AppInfo.ProductName,
        });
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Logging.AddSerilog(dispose: false);
        builder.Services.AddSingleton(options);
        builder.Services.AddCompanionApp(options);
        return builder.Build();
    }
}
