using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Velopack.Locators;

namespace JoyConEsp.Companion.App.Services;

/// <summary>
/// "Start with Windows": HKCU\Software\Microsoft\Windows\CurrentVersion\Run →
/// "&lt;exe&gt;" --minimized. Uses Velopack's stable current\ folder when installed, so
/// the entry survives app updates.
/// </summary>
public sealed class StartupRegistration
{
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "JoyConESP Companion";

    private readonly ILogger<StartupRegistration> _log;

    public StartupRegistration(ILogger<StartupRegistration> log) => _log = log;

    public static string ExecutablePath
    {
        get
        {
            try
            {
                if (VelopackLocator.IsCurrentSet)
                {
                    var loc = VelopackLocator.Current;
                    if (!string.IsNullOrEmpty(loc.AppContentDir) && !string.IsNullOrEmpty(loc.ThisExeRelativePath) && loc.CurrentlyInstalledVersion is not null)
                    {
                        string path = Path.Combine(loc.AppContentDir, loc.ThisExeRelativePath);
                        if (File.Exists(path)) return path;
                    }
                }
            }
            catch (Exception)
            {
                // Not installed with Velopack (dev build): use the running exe.
            }
            return Infrastructure.AppInfo.ExecutablePath;
        }
    }

    public static string CommandLine => $"\"{ExecutablePath}\" --minimized";

    public bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
                return key?.GetValue(ValueName) is string;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not read the startup entry");
                return false;
            }
        }
    }

    /// <summary>Adds or removes the entry. Returns false if the registry refused.</summary>
    public bool SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, true);
            if (enabled) key.SetValue(ValueName, CommandLine, RegistryValueKind.String);
            else key.DeleteValue(ValueName, throwOnMissingValue: false);
            _log.LogInformation("Start with Windows: {Enabled}", enabled);
            return true;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not change the startup entry");
            return false;
        }
    }

    /// <summary>Keeps the entry pointing at the current executable (after a move or update).</summary>
    public void Sync(bool wanted)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            var current = key?.GetValue(ValueName) as string;
            if (wanted && !string.Equals(current, CommandLine, StringComparison.OrdinalIgnoreCase)) SetEnabled(true);
            else if (!wanted && current is not null) SetEnabled(false);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not sync the startup entry");
        }
    }

    /// <summary>Removes the entry without DI (Velopack uninstall hook).</summary>
    public static void RemoveStatic()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception)
        {
            // Uninstall must not fail because of this.
        }
    }
}
