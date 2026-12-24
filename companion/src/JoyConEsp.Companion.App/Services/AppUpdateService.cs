using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.Firmware;
using JoyConEsp.Companion.Settings;
using JoyConEsp.Companion.Updates;
using Microsoft.Extensions.Logging;
using Velopack;
using Velopack.Sources;

namespace JoyConEsp.Companion.App.Services;

/// <summary>
/// App self-update with Velopack from GitHub Releases. Stable users get stable
/// releases, Beta users also pre-releases. Never throws to the UI: failures set
/// <see cref="AppUpdateState.Failed"/> and <see cref="LastError"/>. A dev build
/// (not installed by Setup.exe) reports <see cref="AppUpdateState.NotInstalled"/>.
/// </summary>
public sealed class AppUpdateService : IAppUpdateService
{
    public const string RepositoryUrl = "https://github.com/MissionController/JoyConESP32-Releases";

    private readonly ISettingsStore _settings;
    private readonly ILogger<AppUpdateService> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private UpdateInfo? _pending;
    private UpdateChannel _managerChannel;
    private UpdateManager? _manager;

    public AppUpdateService(ISettingsStore settings, ILogger<AppUpdateService> log)
    {
        _settings = settings;
        _log = log;
        try
        {
            var mgr = GetManager();
            CurrentVersion = mgr.CurrentVersion?.ToString() ?? AppInfo.Version;
            if (!mgr.IsInstalled) State = AppUpdateState.NotInstalled;
            else if (mgr.UpdatePendingRestart is { } pending)
            {
                // Downloaded during an earlier session: ready to apply.
                Available = new AppUpdateInfo(pending.Version.ToString(), pending.NotesMarkdown ?? "", pending.Size);
                State = AppUpdateState.ReadyToApply;
            }
        }
        catch (Exception ex)
        {
            _log.LogInformation(ex, "Velopack isn't available; app updates disabled");
            State = AppUpdateState.NotInstalled;
            CurrentVersion = AppInfo.Version;
        }
    }

    public AppUpdateState State { get; private set; } = AppUpdateState.Idle;
    public AppUpdateInfo? Available { get; private set; }
    public string CurrentVersion { get; } = AppInfo.Version;
    public string? LastError { get; private set; }

    /// <summary>When the last check finished (success or failure).</summary>
    public DateTimeOffset? LastChecked { get; private set; }

    public event EventHandler? StateChanged;

    public bool IsInstalled => State != AppUpdateState.NotInstalled;

    public async Task<AppUpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        if (State == AppUpdateState.NotInstalled) return null;
        if (State == AppUpdateState.ReadyToApply) return Available;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            SetState(AppUpdateState.Checking);
            var mgr = GetManager();
            var info = await mgr.CheckForUpdatesAsync().WaitAsync(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            LastChecked = DateTimeOffset.Now;
            if (info is null)
            {
                _pending = null;
                Available = null;
                SetState(AppUpdateState.UpToDate);
                return null;
            }

            _pending = info;
            var asset = info.TargetFullRelease;
            Available = new AppUpdateInfo(asset.Version.ToString(), asset.NotesMarkdown ?? "", asset.Size);
            _log.LogInformation("App update available: {Version}", Available.Version);
            SetState(AppUpdateState.UpdateAvailable);
            return Available;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetState(AppUpdateState.Idle);
            return null;
        }
        catch (Exception ex)
        {
            // Offline or GitHub unreachable: fail quietly.
            LastChecked = DateTimeOffset.Now;
            LastError = ex is TimeoutException ? "The update server didn't answer." : "Couldn't check for updates (offline?).";
            _log.LogInformation(ex, "App update check failed");
            SetState(AppUpdateState.Failed);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DownloadAsync(IProgress<int>? progressPercent, CancellationToken ct = default)
    {
        if (_pending is null || State is AppUpdateState.NotInstalled or AppUpdateState.ReadyToApply) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            SetState(AppUpdateState.Downloading);
            await GetManager().DownloadUpdatesAsync(_pending, p => progressPercent?.Report(p), ct).ConfigureAwait(false);
            _log.LogInformation("App update {Version} downloaded", Available?.Version);
            SetState(AppUpdateState.ReadyToApply);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetState(AppUpdateState.UpdateAvailable);
        }
        catch (Exception ex)
        {
            LastError = "The update couldn't be downloaded. It will be retried later.";
            _log.LogWarning(ex, "App update download failed");
            SetState(AppUpdateState.Failed);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void ApplyAndRestart()
    {
        try
        {
            var mgr = GetManager();
            var asset = _pending?.TargetFullRelease ?? mgr.UpdatePendingRestart;
            if (asset is null) return;
            _log.LogInformation("Applying app update {Version} and restarting", asset.Version);
            Serilog.Log.CloseAndFlush();
            mgr.ApplyUpdatesAndRestart(asset);
        }
        catch (Exception ex)
        {
            LastError = "The update couldn't be applied. Try again after restarting the app.";
            _log.LogError(ex, "Applying the app update failed");
            SetState(AppUpdateState.Failed);
        }
    }

    private UpdateManager GetManager()
    {
        var channel = _settings.Current.UpdateChannel;
        if (_manager is null || channel != _managerChannel)
        {
            _managerChannel = channel;
            var source = new GithubSource(RepositoryUrl, null, channel == UpdateChannel.Beta);
            _manager = new UpdateManager(source);
        }
        return _manager;
    }

    private void SetState(AppUpdateState state)
    {
        State = state;
        if (state is not AppUpdateState.Failed) LastError = null;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }
}
