using JoyConEsp.Companion.Amiibo;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware.Licensing;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.Services;

/// <summary>
/// Amiibo actions that involve the board: which library entry is selected for
/// auto-tap, which one is loaded on the board, tap / take off / clear.
/// </summary>
public sealed class AmiiboController
{
    private readonly IAmiiboLibrary _library;
    private readonly IDongleManager _dongle;
    private readonly ISettingsStore _settings;
    private readonly ILogger<AmiiboController> _log;
    private readonly LicenceService _licence;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AmiiboController(IAmiiboLibrary library, IDongleManager dongle, ISettingsStore settings, LicenceService licence, ILogger<AmiiboController> log)
    {
        _licence = licence;
        _library = library;
        _dongle = dongle;
        _settings = settings;
        _log = log;
        _dongle.StateChanged += (_, _) =>
        {
            if (_dongle.State == DongleState.Connected) _ = IdentifyLoadedAsync();
            else if (_dongle.State is DongleState.NoDevice or DongleState.NeedsFirmware) SetLoaded(null);
        };
        _library.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised (any thread) when the selection, the loaded amiibo or the library changes.</summary>
    public event EventHandler? Changed;

    public AmiiboEntry? Selected =>
        _settings.Current.SelectedAmiiboId is Guid id ? _library.Entries.FirstOrDefault(e => e.Id == id) : null;

    /// <summary>The library entry believed to be loaded on the board, or null if unknown/none.</summary>
    public Guid? LoadedId { get; private set; }

    public AmiiboEntry? Loaded => LoadedId is Guid id ? _library.Entries.FirstOrDefault(e => e.Id == id) : null;

    public bool IsLoadedOnBoard => _dongle.Status?.Has(DeviceStatusFlags.AmiiboLoaded) == true;

    public bool IsOnReader => _dongle.Status?.Has(DeviceStatusFlags.AmiiboOnReader) == true;

    public async Task SelectAsync(Guid? id)
    {
        await _settings.UpdateAsync(s => s.SelectedAmiiboId = id).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Loads <paramref name="id"/> (or the selected amiibo) if needed and places it on the reader.</summary>
    public async Task<AmiiboEntry> TapAsync(Guid? id = null)
    {
        var entry = (id is Guid g ? _library.Entries.FirstOrDefault(e => e.Id == g) : Selected)
                    ?? throw new UserFacingException("Choose an amiibo first (Amiibo page → Select for auto-tap).");
        var conn = RequireConnection();
        _licence.Require(LicensedFeature.Amiibo);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (LoadedId != entry.Id || !IsLoadedOnBoard)
            {
                byte[] data = await _library.ReadDataAsync(entry.Id).ConfigureAwait(false);
                await conn.LoadAmiiboAsync(data, placeOnReader: true).ConfigureAwait(false);
                SetLoaded(entry.Id);
            }
            else
            {
                await conn.SetAmiiboOnReaderAsync(true).ConfigureAwait(false);
            }
            await _library.MarkUsedAsync(entry.Id).ConfigureAwait(false);
            _log.LogInformation("Amiibo {Name} placed on the reader", entry.Name);
            return entry;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Loads the amiibo on the board without placing it on the reader.</summary>
    public async Task LoadAsync(Guid id)
    {
        var conn = RequireConnection();
        _licence.Require(LicensedFeature.Amiibo);
        byte[] data = await _library.ReadDataAsync(id).ConfigureAwait(false);
        await conn.LoadAmiiboAsync(data, placeOnReader: false).ConfigureAwait(false);
        SetLoaded(id);
    }

    public async Task RemoveFromReaderAsync()
    {
        var conn = RequireConnection();
        await conn.SetAmiiboOnReaderAsync(false).ConfigureAwait(false);
    }

    public async Task ClearFromBoardAsync()
    {
        var conn = RequireConnection();
        await conn.ClearAmiiboAsync().ConfigureAwait(false);
        SetLoaded(null);
    }

    /// <summary>On the reader → take it off; otherwise tap the selected amiibo.</summary>
    public async Task<string> ToggleAsync()
    {
        if (IsOnReader)
        {
            await RemoveFromReaderAsync().ConfigureAwait(false);
            return "Amiibo taken off the reader";
        }
        var e = await TapAsync().ConfigureAwait(false);
        return $"{e.Name} placed on the reader";
    }

    /// <summary>Reads the board's amiibo back and matches it to the library by UID.</summary>
    public async Task IdentifyLoadedAsync()
    {
        try
        {
            var conn = _dongle.Connection;
            if (conn is null || !conn.Info.Capabilities.HasFlag(DeviceCapabilities.AmiiboReadBack)) return;
            var data = await conn.ReadAmiiboAsync().ConfigureAwait(false);
            if (data is null)
            {
                SetLoaded(null);
                return;
            }
            var info = _library.Inspect(data);
            SetLoaded(_library.FindByUid(info.UidHex)?.Id);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Could not read the amiibo back from the board");
        }
    }

    private IDongleConnection RequireConnection() =>
        _dongle.Connection ?? throw new UserFacingException("Connect your board first. Plug it in; the app connects by itself.");

    private void SetLoaded(Guid? id)
    {
        if (LoadedId == id) return;
        LoadedId = id;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
