using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Settings;
using JoyConEsp.Companion.Updates;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.Services;

/// <summary>
/// Background update checks (when "Check for updates automatically" is on).
/// Firmware: the feed is checked a few seconds after start (board connected or not), when a board
/// connects, and every 6 hours; a newer package is downloaded into the cache so it's there when the
/// feed can't be reached, and otherwise the newest downloaded or bundled firmware is used. Firmware is
/// only offered (banner), never installed by itself.
/// App: checked 20 seconds after start and every 6 hours; updates download quietly and wait for a restart.
/// </summary>
public sealed class UpdateCoordinator : BackgroundService
{
    private static readonly TimeSpan s_firmwareDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan s_initialDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan s_interval = TimeSpan.FromHours(6);

    private readonly IAppUpdateService _app;
    private readonly FirmwareUpdateState _firmware;
    private readonly IDongleManager _dongle;
    private readonly ISettingsStore _settings;
    private readonly INotificationService _notify;
    private readonly IAppShell _shell;
    private readonly ILogger<UpdateCoordinator> _log;
    private bool _checkedFirmwareThisConnection;
    private bool _notifiedAppUpdate;
    private string? _notifiedFirmwareVersion;

    public UpdateCoordinator(IAppUpdateService app, FirmwareUpdateState firmware, IDongleManager dongle, ISettingsStore settings,
        INotificationService notify, IAppShell shell, ILogger<UpdateCoordinator> log)
    {
        _app = app;
        _firmware = firmware;
        _dongle = dongle;
        _settings = settings;
        _notify = notify;
        _shell = shell;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _dongle.StateChanged += OnDongleStateChanged;
        _firmware.Refresh();
        try
        {
            await Task.Delay(s_firmwareDelay, stoppingToken).ConfigureAwait(false);
            if (_settings.Current.CheckForUpdates) await CheckFirmwareAsync(stoppingToken).ConfigureAwait(false);

            await Task.Delay(s_initialDelay - s_firmwareDelay, stoppingToken).ConfigureAwait(false);
            var first = true;
            while (!stoppingToken.IsCancellationRequested)
            {
                if (_settings.Current.CheckForUpdates)
                {
                    await CheckAppAsync(stoppingToken).ConfigureAwait(false);
                    if (!first) await CheckFirmwareAsync(stoppingToken).ConfigureAwait(false);
                }
                first = false;
                await Task.Delay(s_interval, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        finally
        {
            _dongle.StateChanged -= OnDongleStateChanged;
        }
    }

    private async Task CheckAppAsync(CancellationToken ct)
    {
        try
        {
            var info = await _app.CheckAsync(ct).ConfigureAwait(false);
            if (info is not null && _app.State == AppUpdateState.UpdateAvailable)
                await _app.DownloadAsync(null, ct).ConfigureAwait(false);
            if (_app.State == AppUpdateState.ReadyToApply && !_notifiedAppUpdate)
            {
                _notifiedAppUpdate = true;
                _notify.Notify("App update ready",
                    $"Version {_app.Available?.Version} will be installed when you restart the app.",
                    NotifyKind.Info, important: true, onClick: _shell.ShowMainWindow);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogInformation(ex, "Background app update check failed");
        }
    }

    private async Task CheckFirmwareAsync(CancellationToken ct)
    {
        try
        {
            await _firmware.CheckOnlineAsync(ct).ConfigureAwait(false);
            await _firmware.PrefetchAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogInformation(ex, "Background firmware check failed");
        }

        if (_firmware.UpdateAvailable && !_firmware.IsSkipped && _firmware.AvailableVersion != _notifiedFirmwareVersion)
        {
            _notifiedFirmwareVersion = _firmware.AvailableVersion;
            _notify.Notify("Firmware update available",
                $"Version {_firmware.AvailableVersion} is ready for your board. Install it from the Dashboard when it suits you.",
                NotifyKind.Info, important: false);
        }
    }

    private void OnDongleStateChanged(object? sender, EventArgs e)
    {
        if (_dongle.State != DongleState.Connected)
        {
            _checkedFirmwareThisConnection = false;
            return;
        }
        if (_checkedFirmwareThisConnection || !_settings.Current.CheckForUpdates) return;
        _checkedFirmwareThisConnection = true;
        _ = Task.Run(async () =>
        {
            await Task.Delay(3000).ConfigureAwait(false);
            await CheckFirmwareAsync(CancellationToken.None).ConfigureAwait(false);
        });
    }
}
