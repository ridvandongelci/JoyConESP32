using System.IO.Compression;
using System.Text;
using System.Text.Json;
using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Settings;
using JoyConEsp.Companion.Updates;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.Services;

/// <summary>
/// Builds a support zip: app logs, settings.json, the profile list (names only),
/// device info/status, the last 500 device log lines, and app/OS versions.
/// No other personal data is included.
/// </summary>
public sealed class DiagnosticsService
{
    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = true };
    private readonly ISettingsStore _settings;
    private readonly IProfileStore _profiles;
    private readonly IDongleManager _dongle;
    private readonly DeviceLogBuffer _deviceLog;
    private readonly IAppUpdateService _updates;
    private readonly IAppPaths _paths;
    private readonly ILogger<DiagnosticsService> _log;

    public DiagnosticsService(ISettingsStore settings, IProfileStore profiles, IDongleManager dongle, DeviceLogBuffer deviceLog,
        IAppUpdateService updates, IAppPaths paths, ILogger<DiagnosticsService> log)
    {
        _settings = settings;
        _profiles = profiles;
        _dongle = dongle;
        _deviceLog = deviceLog;
        _updates = updates;
        _paths = paths;
        _log = log;
    }

    public static string DefaultFileName => $"JoyConESP-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip";

    /// <summary>Writes the zip to <paramref name="path"/> (default: the desktop) and returns the path.</summary>
    public async Task<string> CreateAsync(string? path = null, CancellationToken ct = default)
    {
        path ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), DefaultFileName);
        _log.LogInformation("Creating diagnostics at {Path}", path);
        Serilog.Log.Information("Diagnostics export requested");

        await Task.Run(() =>
        {
            if (File.Exists(path)) File.Delete(path);
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

            AddText(zip, "system.txt", SystemInfo());
            AddText(zip, "settings.json", JsonSerializer.Serialize(_settings.Current, s_json));
            AddText(zip, "profiles.txt", string.Join(Environment.NewLine, _profiles.Profiles.Select(p =>
                $"{p.Id}  {(p.IsBuiltIn ? "[template] " : "")}{p.Name}  ({p.Bindings.Count} bindings, {p.Macros.Count} macros)")));
            AddText(zip, "device.json", JsonSerializer.Serialize(new
            {
                State = _dongle.State.ToString(),
                _dongle.StateMessage,
                LastError = _dongle.LastError?.ToString(),
                Port = _dongle.Device?.PortName,
                Adapter = _dongle.Device?.FriendlyName,
                Bridge = _dongle.Device?.Bridge.ToString(),
                _dongle.Info,
                Status = _dongle.Status is { } s ? new
                {
                    BluetoothState = s.BluetoothState.ToString(),
                    ControllerType = s.ControllerType.ToString(),
                    s.PlayerLights,
                    s.InputMode,
                    Flags = s.Flags.ToString(),
                    s.Uptime,
                    s.ReportsSent,
                    s.ReportsFailed,
                    s.FreeHeap,
                } : null,
            }, s_json));
            AddText(zip, "device-log.txt", string.Join(Environment.NewLine, _deviceLog.Snapshot(500).Select(DeviceLogBuffer.Format)));

            foreach (var dir in new[] { AppInfo.LogDirectory, _paths.LogDirectory }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.EnumerateFiles(dir, "*.*").Where(f => f.EndsWith(".log", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                             .OrderByDescending(File.GetLastWriteTimeUtc).Take(10))
                {
                    try
                    {
                        using var src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        var entry = zip.CreateEntry("logs/" + Path.GetFileName(file), CompressionLevel.Optimal);
                        using var dst = entry.Open();
                        src.CopyTo(dst);
                    }
                    catch (IOException ex)
                    {
                        AddText(zip, "logs/" + Path.GetFileName(file) + ".error.txt", ex.Message);
                    }
                }
            }
        }, ct).ConfigureAwait(false);

        return path;
    }

    private string SystemInfo()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{AppInfo.ProductName} {AppInfo.Version}");
        sb.AppendLine($"Contract (Abstractions) {AppInfo.AbstractionsVersion}");
        sb.AppendLine($"Update state: {_updates.State} (installed version {_updates.CurrentVersion})");
        sb.AppendLine($"OS: {AppInfo.OsDescription}");
        sb.AppendLine($"Runtime: {AppInfo.RuntimeDescription}");
        sb.AppendLine($"64-bit process: {Environment.Is64BitProcess}");
        sb.AppendLine($"Culture: {System.Globalization.CultureInfo.CurrentCulture.Name}");
        sb.AppendLine($"Created: {DateTimeOffset.Now:O}");
        return sb.ToString();
    }

    private static void AddText(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        w.Write(text);
    }
}
