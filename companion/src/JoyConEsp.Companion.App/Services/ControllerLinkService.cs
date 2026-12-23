using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Input.Mapping;
using JoyConEsp.Companion.Settings;
using JoyConEsp.Companion.Switch;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.Services;

/// <summary>
/// The board's link to the Switch and the controller it plays as: disconnect, connect again, change
/// the controller type (Dashboard, Device page, tray), and adapting input to a single Joy-Con.
/// Commands must be called on the UI thread (they may show dialogs); <see cref="Adapt"/> is thread-safe.
/// </summary>
public sealed class ControllerLinkService
{
    private readonly IDongleManager _dongle;
    private readonly ISettingsStore _settings;
    private readonly IDialogService _dialogs;
    private readonly INotificationService _notify;
    private readonly ILogger<ControllerLinkService> _log;
    private volatile int _type = (int)ControllerType.Pro;
    private volatile int _grip;
    private bool _changingType; // UI thread only

    public ControllerLinkService(IDongleManager dongle, ISettingsStore settings, IDialogService dialogs, INotificationService notify, ILogger<ControllerLinkService> log)
    {
        _dongle = dongle;
        _settings = settings;
        _dialogs = dialogs;
        _notify = notify;
        _log = log;
        _dongle.StateChanged += (_, _) => RefreshType();
        _dongle.StatusChanged += (_, _) => RefreshType();
        _settings.Saved += (_, _) => _grip = (int)_settings.Current.JoyConGrip;
        _grip = (int)_settings.Current.JoyConGrip;
        RefreshType();
    }

    /// <summary>The firmware can disconnect and stay off (1.0.2 and later).</summary>
    public bool SupportsLinkControl => _dongle.Info?.Capabilities.HasFlag(DeviceCapabilities.LinkControl) == true;

    /// <summary>How a single Joy-Con is held.</summary>
    public JoyConGrip Grip => (JoyConGrip)_grip;

    /// <summary>The input as the emulated controller has it: a lone sideways Joy-Con gets one rotated stick and its own buttons.</summary>
    public ControllerInput Adapt(in ControllerInput input) => SingleJoyCon.Adapt(input, (ControllerType)_type, (JoyConGrip)_grip);

    public Task SetGripAsync(JoyConGrip grip)
    {
        _grip = (int)grip;
        return _settings.UpdateAsync(s => s.JoyConGrip = grip);
    }

    /// <summary>Drops the link to the Switch; the board stays disconnected until <see cref="ConnectAsync"/> or a restart.</summary>
    public async Task DisconnectAsync()
    {
        if (_dongle.Connection is not { } conn) return;
        if (!SupportsLinkControl)
        {
            await _dialogs.ShowErrorAsync("Update the firmware to disconnect",
                $"Disconnecting needs firmware 1.0.2 or newer; the board has {conn.Info.FirmwareVersion}. Install the update from the Device page.").ConfigureAwait(true);
            return;
        }
        await RunAsync("Couldn't disconnect", async () =>
        {
            await conn.SetLinkEnabledAsync(false).ConfigureAwait(true);
            _log.LogInformation("Disconnected from the Switch on request.");
            _notify.Notify("Disconnected from the Switch", "The board stays disconnected until you press Connect.", NotifyKind.Info);
        }).ConfigureAwait(true);
    }

    /// <summary>Lets the board connect to the Switch again (pages it, or waits to pair if none is paired).</summary>
    public async Task ConnectAsync()
    {
        if (_dongle.Connection is not { } conn) return;
        await RunAsync("Couldn't connect", async () =>
        {
            await conn.SetLinkEnabledAsync(true).ConfigureAwait(true);
            _log.LogInformation("Connecting to the Switch on request.");
        }).ConfigureAwait(true);
    }

    /// <summary>Asks, then restarts the board as another controller type. Returns false if nothing changed.</summary>
    public async Task<bool> ChangeTypeAsync(ControllerType type)
    {
        // One question at a time: a second request while one is open (another page, the tray, or an arrow
        // key on a focused list) would queue a second restart behind it.
        if (_changingType || CurrentType() is not { } current || type == current) return false;
        _changingType = true;
        try
        {
            string name = HelpText.ControllerName(type);
            string grip = type == ControllerType.Pro ? "" :
                " Held sideways on its own, press SL and SR together there (L and R on your keyboard or gamepad do that).";
            bool ok = await _dialogs.ConfirmAsync($"Switch to {name}?",
                "The board disconnects and restarts as the new controller. The Switch remembers controllers by type, so pair it again: on the Switch, open Controllers › Change Grip/Order." + grip,
                "Switch and restart", "Cancel").ConfigureAwait(true);
            if (!ok) return false;
            // Take the connection now, not before the question: the board may have restarted or been
            // unplugged while it was open, which closes the old connection.
            if (_dongle.Connection is not { } conn)
            {
                _notify.Notify("Couldn't change the controller type", "The board isn't connected. Plug it in and try again.", NotifyKind.Warning);
                return false;
            }
            if (CurrentType() == type) return false;
            bool done = false;
            await RunAsync("Couldn't change the controller type", async () =>
            {
                await conn.SetControllerTypeAsync(type).ConfigureAwait(true);
                _log.LogInformation("Controller type changed to {Type}.", type);
                _notify.Notify("Controller type changed", $"The board is restarting as a {name}. Pair it from Change Grip/Order on the Switch.", NotifyKind.Success);
                done = true;
            }).ConfigureAwait(true);
            return done;
        }
        finally
        {
            _changingType = false;
        }
    }

    /// <summary>The type the connected board plays as, or null when no board is connected.</summary>
    private ControllerType? CurrentType() =>
        _dongle.Connection is { } conn ? _dongle.Status?.ControllerType ?? conn.Info.ControllerType : null;

    private void RefreshType() =>
        _type = (int)(_dongle.Status?.ControllerType ?? _dongle.Info?.ControllerType ?? ControllerType.Pro);

    private async Task RunAsync(string title, Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "{Title}", title);
            _notify.Notify(title, HelpText.ForException(ex), NotifyKind.Warning, important: true);
        }
    }
}
