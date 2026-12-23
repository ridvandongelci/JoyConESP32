namespace JoyConEsp.Companion.Updates;

public sealed record AppUpdateInfo(string Version, string ReleaseNotes, long DownloadSize);

public enum AppUpdateState
{
    /// <summary>Running from a folder (dev build): updates are unavailable.</summary>
    NotInstalled,

    Idle,
    Checking,
    UpToDate,
    UpdateAvailable,
    Downloading,

    /// <summary>Downloaded; applies on restart.</summary>
    ReadyToApply,

    Failed,
}

/// <summary>Self-update for the companion app (Velopack in the App project).</summary>
public interface IAppUpdateService
{
    AppUpdateState State { get; }
    AppUpdateInfo? Available { get; }
    string CurrentVersion { get; }
    string? LastError { get; }

    event EventHandler? StateChanged;

    Task<AppUpdateInfo?> CheckAsync(CancellationToken ct = default);
    Task DownloadAsync(IProgress<int>? progressPercent, CancellationToken ct = default);

    /// <summary>Exits the app, applies the downloaded update, and starts the new version.</summary>
    void ApplyAndRestart();
}
