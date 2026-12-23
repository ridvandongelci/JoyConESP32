using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace JoyConEsp.Companion.App.Infrastructure;

/// <summary>
/// Serilog to %LocalAppData%\JoyConESP\logs\app-YYYYMMDD.log, rolling daily,
/// 7 files kept, 10 MB per file. The level can change at runtime (verbose logging setting).
/// </summary>
public static class LoggingSetup
{
    public static LoggingLevelSwitch LevelSwitch { get; } = new(LogEventLevel.Information);

    public static void Configure(bool verbose)
    {
        LevelSwitch.MinimumLevel = verbose ? LogEventLevel.Verbose : LogEventLevel.Information;
        try
        {
            Directory.CreateDirectory(AppInfo.LogDirectory);
        }
        catch (Exception)
        {
            // Logging must never stop the app from starting.
        }

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(LevelSwitch)
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
            .Enrich.FromLogContext()
            .WriteTo.File(
                Path.Combine(AppInfo.LogDirectory, "app-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                fileSizeLimitBytes: 10 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                shared: true,
                flushToDiskInterval: TimeSpan.FromSeconds(2),
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
    }

    public static void SetVerbose(bool verbose) =>
        LevelSwitch.MinimumLevel = verbose ? LogEventLevel.Verbose : LogEventLevel.Information;
}
