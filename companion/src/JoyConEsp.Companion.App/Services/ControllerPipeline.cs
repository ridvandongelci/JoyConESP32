using JoyConEsp.Companion.Amiibo;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Settings;
using JoyConEsp.Companion.Switch;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.Services;

/// <summary>
/// Glue between input and the board:
/// <list type="bullet">
/// <item>input engine → board (SendInput on the input thread; it never blocks), adapted to a single Joy-Con if the board is one;</item>
/// <item>board rumble → gamepad rumble;</item>
/// <item>binding actions (next/previous profile, amiibo toggle, capture toggle);</item>
/// <item>amiibo auto-tap while a game scans, or a notification with quick actions;</item>
/// <item>game save data written to the amiibo → synced back into the library file.</item>
/// </list>
/// </summary>
public sealed class ControllerPipeline : IHostedService
{
    private readonly IInputEngine _engine;
    private readonly IDongleManager _dongle;
    private readonly ProfileManager _profiles;
    private readonly AmiiboController _amiibo;
    private readonly IAmiiboLibrary _library;
    private readonly ISettingsStore _settings;
    private readonly INotificationService _notify;
    private readonly IAppShell _shell;
    private readonly ILogger<ControllerPipeline> _log;
    private readonly LicenceService _licence;
    private readonly ControllerLinkService _link;
    private bool _wasScanning;
    private bool _autoPlaced;

    public ControllerPipeline(IInputEngine engine, IDongleManager dongle, ProfileManager profiles, AmiiboController amiibo,
        IAmiiboLibrary library, ISettingsStore settings, INotificationService notify, IAppShell shell, ControllerLinkService link, LicenceService licence, ILogger<ControllerPipeline> log)
    {
        _licence = licence;
        _link = link;
        _engine = engine;
        _dongle = dongle;
        _profiles = profiles;
        _amiibo = amiibo;
        _library = library;
        _settings = settings;
        _notify = notify;
        _shell = shell;
        _log = log;
    }

    /// <summary>Raised when a game starts (true) or stops (false) scanning for an amiibo.</summary>
    public event EventHandler<bool>? GameScanningChanged;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _engine.InputChanged += OnInputChanged;
        _engine.ActionTriggered += OnActionTriggered;
        _dongle.RumbleChanged += OnRumbleChanged;
        _dongle.StatusChanged += OnStatusChanged;
        _dongle.AmiiboWritten += OnAmiiboWritten;
        _dongle.StateChanged += OnDongleStateChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _engine.InputChanged -= OnInputChanged;
        _engine.ActionTriggered -= OnActionTriggered;
        _dongle.RumbleChanged -= OnRumbleChanged;
        _dongle.StatusChanged -= OnStatusChanged;
        _dongle.AmiiboWritten -= OnAmiiboWritten;
        _dongle.StateChanged -= OnDongleStateChanged;
        return Task.CompletedTask;
    }

    private void OnInputChanged(object? sender, ControllerInput input) => _dongle.SendInput(_link.Adapt(input));

    private void OnRumbleChanged(object? sender, float amplitude) => _engine.SetRumble(amplitude);

    private void OnDongleStateChanged(object? sender, EventArgs e)
    {
        if (_dongle.State != DongleState.Connected)
        {
            _engine.SetRumble(0);
            if (_wasScanning)
            {
                _wasScanning = false;
                GameScanningChanged?.Invoke(this, false);
            }
        }
    }

    private void OnActionTriggered(object? sender, EngineAction action)
    {
        switch (action)
        {
            // ToggleCapture: the input engine flips capture itself (toggling here too undid it at once).
            case EngineAction.NextProfile:
            case EngineAction.PreviousProfile:
                Run(async () =>
                {
                    var p = await _profiles.CycleAsync(action == EngineAction.NextProfile ? 1 : -1).ConfigureAwait(false);
                    _notify.Notify("Profile changed", p.Name, NotifyKind.Info, important: true);
                });
                break;
            case EngineAction.ToggleAmiiboOnReader:
                Run(async () =>
                {
                    string message = await _amiibo.ToggleAsync().ConfigureAwait(false);
                    _notify.Notify("Amiibo", message, NotifyKind.Info, important: true);
                });
                break;
            default:
                // StickModifier, RecenterGyro and ReleaseAll are handled inside the input engine.
                break;
        }
    }

    private void OnStatusChanged(object? sender, DeviceStatus status)
    {
        bool scanning = status.Has(DeviceStatusFlags.GameScanningForAmiibo);
        if (scanning == _wasScanning) return;
        _wasScanning = scanning;
        GameScanningChanged?.Invoke(this, scanning);

        var settings = _settings.Current;
        if (scanning)
        {
            var selected = _amiibo.Selected;
            bool licensed = _licence.Has(Firmware.Licensing.LicensedFeature.Amiibo);
            if (!licensed)
            {
                _notify.Notify("A game is scanning for an amiibo", ProRequiredException.MessageFor(Firmware.Licensing.LicensedFeature.Amiibo),
                    NotifyKind.Info, important: true, onClick: _licence.ShowLicencePage);
            }
            else if (settings.AutoTapAmiibo && selected is not null)
            {
                Run(async () =>
                {
                    // Give the game a moment to start its NFC session; the firmware lifts the tag at the start of each one.
                    await Task.Delay(400).ConfigureAwait(false);
                    var e = await _amiibo.TapAsync(selected.Id).ConfigureAwait(false);
                    _autoPlaced = true;
                    _notify.Notify("Amiibo tapped", $"{e.Name} was placed on the reader for the game.", NotifyKind.Success, important: false);
                });
            }
            else
            {
                string text = selected is null
                    ? "Open the Amiibo page to choose one and tap it."
                    : $"Tap {selected.Name} from the Dashboard, the tray menu or your amiibo key.";
                _notify.Notify("A game is scanning for an amiibo", text, NotifyKind.Info, important: true, onClick: () =>
                {
                    _shell.ShowMainWindow();
                    _shell.Navigate(selected is null ? AppPage.Amiibo : AppPage.Dashboard);
                });
            }
        }
        else if (_autoPlaced)
        {
            _autoPlaced = false;
            if (status.Has(DeviceStatusFlags.AmiiboOnReader))
                Run(_amiibo.RemoveFromReaderAsync);
        }
    }

    private void OnAmiiboWritten(object? sender, byte[] data)
    {
        if (!_settings.Current.SyncAmiiboWrites) return;
        Run(async () =>
        {
            var info = _library.Inspect(data);
            var entry = _library.FindByUid(info.UidHex);
            if (entry is null)
            {
                _log.LogInformation("Game wrote to amiibo {Uid}, which isn't in the library", info.UidHex);
                _notify.Notify("Amiibo data not saved", "A game saved data to the amiibo on the board, but it isn't in your library.", NotifyKind.Warning, important: false);
                return;
            }
            await _library.UpdateDataAsync(entry.Id, data).ConfigureAwait(false);
            _notify.Notify("Amiibo saved", $"Saved game data to {entry.Name}.", NotifyKind.Success, important: false);
        });
    }

    private void Run(Func<Task> action)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (ProRequiredException ex)
            {
                _notify.Notify("ESPCon Pro needed", ex.Message, NotifyKind.Info, important: true, onClick: _licence.ShowLicencePage);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Controller pipeline action failed");
                _notify.Notify("That didn't work", HelpText.ForException(ex), NotifyKind.Warning, important: true);
            }
        });
    }
}
