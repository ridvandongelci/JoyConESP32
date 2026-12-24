using System.Text.Json.Serialization;
using JoyConEsp.Companion.Firmware;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Settings;

[JsonConverter(typeof(JsonStringEnumConverter<AppTheme>))]
public enum AppTheme
{
    System,
    Light,
    Dark,
}

public sealed class WindowPlacement
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
}

/// <summary>Everything the app remembers (%AppData%\JoyConESP\settings.json).</summary>
public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = 1;

    // Setup and device
    public bool OnboardingCompleted { get; set; }

    /// <summary>Bluetooth address of the user's dongle (identifies it across COM-port changes).</summary>
    public string? DongleAddress { get; set; }

    public string? LastPortName { get; set; }
    public bool AutoConnect { get; set; } = true;

    // Input
    public Guid? ActiveProfileId { get; set; }
    public CaptureSettings Capture { get; set; } = new();
    public bool ShowCaptureOverlay { get; set; } = true;

    /// <summary>Capture starts on when the app starts (otherwise the user turns it on).</summary>
    public bool CaptureOnStartup { get; set; }

    /// <summary>How the board is held when it plays as a single Joy-Con (the app adapts sticks and buttons to it).</summary>
    public JoyConGrip JoyConGrip { get; set; } = JoyConGrip.Sideways;

    /// <summary>
    /// Stick axes of HID gamepads the user set up on the Gamepad tab, keyed by model ("VID:PID").
    /// Belongs to the controller, not the profile: the same pad reports the same axes in every profile.
    /// </summary>
    public Dictionary<string, PadAxisLayout> PadAxisLayouts { get; set; } = [];

    // Amiibo
    public Guid? SelectedAmiiboId { get; set; }

    /// <summary>When a game starts scanning, put the selected amiibo on the reader automatically.</summary>
    public bool AutoTapAmiibo { get; set; }

    /// <summary>Save game writes to the amiibo back into the library file.</summary>
    public bool SyncAmiiboWrites { get; set; } = true;

    // App behaviour
    public AppTheme Theme { get; set; } = AppTheme.System;
    public bool StartWithWindows { get; set; }
    public bool StartMinimized { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool ShowNotifications { get; set; } = true;
    public WindowPlacement? Window { get; set; }

    // Updates
    public bool CheckForUpdates { get; set; } = true;
    public UpdateChannel UpdateChannel { get; set; } = UpdateChannel.Stable;

    /// <summary>Firmware version the user chose to skip in update prompts.</summary>
    public string? SkippedFirmwareVersion { get; set; }

    // Advanced
    /// <summary>Allows firmware signed by unknown keys (hashes still checked). Off for normal users.</summary>
    public bool DeveloperMode { get; set; }

    /// <summary>Overrides the firmware feed URL (testing). Must be https.</summary>
    public string? FirmwareFeedUrl { get; set; }

    /// <summary>Most verbose log level written to the app log file.</summary>
    public bool VerboseLogging { get; set; }
}

/// <summary>Loads and saves <see cref="AppSettings"/> atomically. Thread-safe.</summary>
public interface ISettingsStore
{
    AppSettings Current { get; }

    /// <summary>Raised after a successful save.</summary>
    event EventHandler? Saved;

    /// <summary>Loads from disk; falls back to defaults (and keeps a .corrupt copy) if the file is unreadable.</summary>
    Task LoadAsync(CancellationToken ct = default);

    /// <summary>Applies <paramref name="change"/> to <see cref="Current"/> and saves.</summary>
    Task UpdateAsync(Action<AppSettings> change, CancellationToken ct = default);

    Task SaveAsync(CancellationToken ct = default);
}

/// <summary>Where the app keeps its files. Implemented in Core (AppPaths).</summary>
public interface IAppPaths
{
    /// <summary>%AppData%\JoyConESP: settings, profiles, amiibo (roams with the user).</summary>
    string DataDirectory { get; }

    string ProfilesDirectory { get; }
    string AmiiboDirectory { get; }
    string SettingsFile { get; }

    /// <summary>%LocalAppData%\JoyConESP: logs, downloaded firmware, caches.</summary>
    string LocalDirectory { get; }

    string LogDirectory { get; }
    string FirmwareCacheDirectory { get; }

    /// <summary>Folder next to the executable with bundled firmware packages.</summary>
    string BundledFirmwareDirectory { get; }
}
