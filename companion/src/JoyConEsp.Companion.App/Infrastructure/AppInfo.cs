using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace JoyConEsp.Companion.App.Infrastructure;

/// <summary>Static facts about the running app.</summary>
public static class AppInfo
{
    public const string ProductName = "ESPCon";
    public const string ProjectUrl = "https://github.com/MissionController/JoyConESP32-Releases";
    public const string IssuesUrl = ProjectUrl + "/issues";
    public const string WchDriverUrl = "https://www.wch-ic.com/downloads/CH343SER_EXE.html";
    public const string SiliconLabsDriverUrl = "https://www.silabs.com/developers/usb-to-uart-bridge-vcp-drivers";
    public const string FtdiDriverUrl = "https://ftdichip.com/drivers/vcp-drivers/";

    /// <summary>
    /// Environment variable that moves all app data (settings, profiles, amiibo, logs, caches) into one
    /// folder: for portable use, testing, or keeping a second setup apart. Unset: the per-user folders.
    /// </summary>
    public const string DataDirectoryVariable = "JOYCONESP_DATA_DIR";

    /// <summary>The <see cref="DataDirectoryVariable"/> folder, or null when it isn't set.</summary>
    public static string? DataDirectoryOverride { get; } =
        Environment.GetEnvironmentVariable(DataDirectoryVariable) is { Length: > 0 } dir ? Path.GetFullPath(dir) : null;

    private static readonly Lazy<string> s_localDataDirectory = new(() => DataDirectoryOverride is { } root
        ? Path.Combine(root, "local")
        : Core.Settings.AppPaths.ResolveAppFolder(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));

    /// <summary>
    /// %LocalAppData%\ESPCon. Logs go here before the host (and IAppPaths) exists. Read only after the
    /// single-instance check: the first read may rename the old JoyConESP folder (see AppPaths.ResolveAppFolder).
    /// </summary>
    public static string LocalDataDirectory => s_localDataDirectory.Value;

    public static string LogDirectory => Path.Combine(LocalDataDirectory, "logs");

    /// <summary>"1.2.3" (informational version without the +commit suffix).</summary>
    public static string Version { get; } = ReadVersion(typeof(AppInfo).Assembly);

    public static string AbstractionsVersion { get; } = ReadVersion(typeof(JoyConEsp.Companion.Switch.SwitchButtonInfo).Assembly);

    public static string OsDescription => RuntimeInformation.OSDescription;

    public static string RuntimeDescription => RuntimeInformation.FrameworkDescription;

    public static string ExecutablePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "JoyConEsp.Companion.App.exe");

    public static string ReadVersion(Assembly assembly)
    {
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+', StringComparison.Ordinal);
            return plus > 0 ? info[..plus] : info;
        }
        return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }

    /// <summary>Opens a URL or folder with the shell. Never throws.</summary>
    public static void OpenExternal(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Could not open {Target}", target);
        }
    }

    /// <summary>Opens Explorer with the file selected.</summary>
    public static void RevealInExplorer(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Could not reveal {Path}", path);
        }
    }
}
