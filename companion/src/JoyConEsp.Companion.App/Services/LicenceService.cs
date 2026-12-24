using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware.Licensing;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.Services;

/// <summary>Where the connected board stands with its licence.</summary>
public enum LicenceState
{
    /// <summary>No board is connected.</summary>
    NoBoard,

    /// <summary>The board's firmware is older than 1.0.4: it can't report its chip id or hold a licence.</summary>
    FirmwareTooOld,

    /// <summary>No valid licence for this board: the free features only.</summary>
    Free,

    /// <summary>A valid licence for this board.</summary>
    Pro,

    /// <summary>This board's licence has expired.</summary>
    Expired,
}

/// <summary>A licensed feature was used without a licence. The message tells the user what to do.</summary>
public sealed class ProRequiredException(LicensedFeature feature) : Exception(MessageFor(feature))
{
    public LicensedFeature Feature { get; } = feature;

    public static string MessageFor(LicensedFeature feature) => feature switch
    {
        LicensedFeature.Macros => "Playing macros on the Switch needs ESPCon Pro. Enter your licence key on the Licence page.",
        LicensedFeature.Amiibo => "Tapping amiibo needs ESPCon Pro. Enter your licence key on the Licence page.",
        _ => "This needs ESPCon Pro. Enter your licence key on the Licence page.",
    };
}

/// <summary>
/// The licence of the connected board (docs/LICENSING.md). Licences are per board (its chip id). A licence
/// lives on the board itself, so it works on any PC, and a copy is kept in %AppData%\ESPCon\licences in case the
/// board is erased. Macros and amiibo need a licence; everything else is free. Thread-safe; <see cref="Changed"/>
/// is raised on any thread.
/// </summary>
public sealed class LicenceService
{
    private static readonly TimeSpan MacroNoticeInterval = TimeSpan.FromSeconds(30);

    private readonly IDongleManager _dongle;
    private readonly IAppPaths _paths;
    private readonly LicenceVerifier _verifier;
    private readonly LicenceServerClient _server;
    private readonly IInputEngine _engine;
    private readonly Lazy<INotificationService> _notify; // lazy: the tray (behind notifications) needs AmiiboController, which needs this
    private readonly IAppShell _shell;
    private readonly ILogger<LicenceService> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _wasConnected;
    private long _lastMacroNoticeTicks;

    public LicenceService(IDongleManager dongle, IAppPaths paths, LicenceVerifier verifier, LicenceServerClient server,
        IInputEngine engine, IServiceProvider services, IAppShell shell, ILogger<LicenceService> log)
    {
        _dongle = dongle;
        _paths = paths;
        _verifier = verifier;
        _server = server;
        _engine = engine;
        _notify = new Lazy<INotificationService>(services.GetRequiredService<INotificationService>);
        _shell = shell;
        _log = log;
        _dongle.StateChanged += (_, _) => OnDongleStateChanged();
        _engine.MacroBlocked += (_, _) => OnMacroBlocked();
        OnDongleStateChanged();
    }

    /// <summary>Raised (any thread) when <see cref="State"/> or the licence changes.</summary>
    public event EventHandler? Changed;

    public LicenceState State { get; private set; } = LicenceState.NoBoard;

    /// <summary>The connected board's chip id, or null (no board, or firmware older than 1.0.4).</summary>
    public string? BoardId { get; private set; }

    /// <summary>The board's licence when one was found (valid or expired).</summary>
    public LicenceDocument? Licence { get; private set; }

    /// <summary>A sentence about the current state, for the Licence page.</summary>
    public string Detail { get; private set; } = "Connect your board to see its licence.";

    /// <summary>True if this PC activated the board's licence with a key (so it can be deactivated on the server).</summary>
    public bool HasActivationKey => BoardId is { } b && File.Exists(KeyPath(b));

    /// <summary>The folder with the app's copies of licences.</summary>
    public string LicenceDirectory => Path.Combine(_paths.DataDirectory, "licences");

    /// <summary>True if <paramref name="feature"/> is unlocked for the connected board.</summary>
    public bool Has(LicensedFeature feature) => State == LicenceState.Pro && Licence?.Features.Contains(feature) == true;

    /// <summary>Throws <see cref="ProRequiredException"/> unless <paramref name="feature"/> is unlocked.</summary>
    public void Require(LicensedFeature feature)
    {
        if (!Has(feature))
        {
            throw new ProRequiredException(feature);
        }
    }

    /// <summary>Opens the Licence page (from notifications).</summary>
    public void ShowLicencePage()
    {
        _shell.ShowMainWindow();
        _shell.Navigate(AppPage.Licence);
    }

    /// <summary>Reads and checks the connected board's licence again.</summary>
    public async Task RefreshAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await RefreshCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Exchanges a licence key from the shop for this board's licence (licence server), stores it on the board and
    /// in the app. Throws <see cref="UserFacingException"/> or <see cref="LicenceServerException"/>.
    /// </summary>
    public async Task ActivateAsync(string licenceKey)
    {
        if (string.IsNullOrWhiteSpace(licenceKey))
        {
            throw new UserFacingException("Enter the licence key from your purchase email.");
        }

        string board = RequireBoard();
        byte[] envelope = await _server.ActivateAsync(licenceKey.Trim(), board).ConfigureAwait(false);
        var check = _verifier.Check(envelope, board, DateTimeOffset.UtcNow);
        if (!check.IsValid)
        {
            _log.LogWarning("The licence server returned a licence that doesn't check out: {Status}", check.Status);
            throw new UserFacingException(check.Message);
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            SaveLocal(board, envelope, licenceKey.Trim());
            await WriteToBoardAsync(envelope).ConfigureAwait(false);
            _log.LogInformation("Licence {Id} activated for board {Board}", check.Document!.Id, board);
            await RefreshCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Imports a licence file (.lic). It's kept for its board; if that board is connected it's stored on it too.
    /// Returns a sentence for the user. Throws <see cref="UserFacingException"/>.
    /// </summary>
    public async Task<string> ImportFileAsync(string path)
    {
        byte[] envelope;
        try
        {
            var info = new FileInfo(path);
            if (info.Length > Licences.MaxEnvelopeSize)
            {
                throw new UserFacingException("This file is too large to be an ESPCon licence.");
            }

            envelope = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new UserFacingException("The licence file couldn't be read: " + ex.Message, ex);
        }

        var check = _verifier.Check(envelope, boardId: null, DateTimeOffset.UtcNow);
        if (!check.IsValid)
        {
            throw new UserFacingException(check.Message);
        }

        var doc = check.Document!;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            SaveLocal(doc.BoardId, envelope, activationKey: null);
            bool forThisBoard = BoardId == doc.BoardId;
            if (forThisBoard)
            {
                await WriteToBoardAsync(envelope).ConfigureAwait(false);
            }

            _log.LogInformation("Licence {Id} for board {Board} imported", doc.Id, doc.BoardId);
            await RefreshCoreAsync().ConfigureAwait(false);
            return forThisBoard
                ? "ESPCon Pro is unlocked for this board."
                : $"The licence is for board {doc.BoardId}. It's saved and unlocks Pro when that board is connected.";
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Removes the connected board's licence: frees its activation on the licence server (if this PC activated it),
    /// then deletes it from the board and the app. Throws <see cref="LicenceServerException"/> if the server can't be reached.
    /// </summary>
    public async Task RemoveAsync()
    {
        string board = RequireBoard();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (File.Exists(KeyPath(board)))
            {
                string key = (await File.ReadAllTextAsync(KeyPath(board)).ConfigureAwait(false)).Trim();
                await _server.DeactivateAsync(key, board).ConfigureAwait(false);
            }

            DeleteLocal(board);
            await WriteToBoardAsync([]).ConfigureAwait(false);
            _log.LogInformation("Licence removed from board {Board}", board);
            await RefreshCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void OnDongleStateChanged()
    {
        bool connected = _dongle.State == DongleState.Connected;
        if (connected == _wasConnected)
        {
            return;
        }

        _wasConnected = connected;
        if (connected)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await RefreshAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Couldn't check the board's licence");
                }
            });
        }
        else
        {
            Set(LicenceState.NoBoard, null, null, "Connect your board to see its licence.");
        }
    }

    private async Task RefreshCoreAsync()
    {
        var info = _dongle.Info;
        var conn = _dongle.Connection;
        if (_dongle.State != DongleState.Connected || info is null || conn is null)
        {
            Set(LicenceState.NoBoard, null, null, "Connect your board to see its licence.");
            return;
        }

        if (info.ChipId is not { } board || !info.Capabilities.HasFlag(DeviceCapabilities.Licence))
        {
            Set(LicenceState.FirmwareTooOld, null, null,
                $"This board runs firmware {info.FirmwareVersion}. Update it to 1.0.4 or newer (Device page) to use a licence.");
            return;
        }

        var now = DateTimeOffset.UtcNow;
        LicenceCheck? found = null;

        byte[] fromBoard = [];
        try
        {
            fromBoard = await conn.GetLicenceAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DeviceException or TimeoutException or InvalidOperationException)
        {
            _log.LogWarning("Couldn't read the licence from the board: {Message}", ex.Message);
        }

        if (fromBoard.Length > 0)
        {
            var check = _verifier.Check(fromBoard, board, now);
            _log.LogInformation("Licence on the board: {Status}", check.Status);
            found = check;
            if (check.IsValid && !LocalMatches(board, fromBoard))
            {
                SaveLocal(board, fromBoard, activationKey: null); // keep a copy (and keep a stored activation key)
            }
        }

        if (found is not { IsValid: true } && LoadLocal(board) is { } local)
        {
            var check = _verifier.Check(local, board, now);
            _log.LogInformation("Licence saved in the app for {Board}: {Status}", board, check.Status);
            if (check.IsValid)
            {
                await WriteToBoardAsync(local).ConfigureAwait(false);
            }

            if (check.IsValid || found is null)
            {
                found = check;
            }
        }

        switch (found)
        {
            case { IsValid: true, Document: { } doc }:
                string expiry = doc.Expires is { } e ? $" until {e.ToLocalTime():d MMM yyyy}" : "";
                Set(LicenceState.Pro, board, doc, $"ESPCon Pro is unlocked for this board{expiry}: macros and amiibo.");
                break;
            case { Status: LicenceStatus.Expired, Document: { } doc }:
                Set(LicenceState.Expired, board, doc, found.Message + " Macros and amiibo are locked until it's renewed.");
                break;
            case { } bad:
                Set(LicenceState.Free, board, null, bad.Message + " Macros and amiibo are locked.");
                break;
            default:
                Set(LicenceState.Free, board, null, "No licence for this board. Everything except macros and amiibo is free.");
                break;
        }
    }

    private async Task WriteToBoardAsync(byte[] envelope)
    {
        if (_dongle.Connection is not { } conn || _dongle.Info?.Capabilities.HasFlag(DeviceCapabilities.Licence) != true)
        {
            return;
        }

        try
        {
            await conn.SetLicenceAsync(envelope).ConfigureAwait(false);
            _log.LogInformation(envelope.Length == 0 ? "Licence erased from the board" : "Licence stored on the board");
        }
        catch (Exception ex) when (ex is DeviceException or TimeoutException or InvalidOperationException or ArgumentException)
        {
            // The app's copy still unlocks Pro on this PC; the board gets it next time.
            _log.LogWarning("Couldn't store the licence on the board: {Message}", ex.Message);
        }
    }

    private void Set(LicenceState state, string? board, LicenceDocument? licence, string detail)
    {
        bool changed = state != State || board != BoardId || licence != Licence || detail != Detail;
        State = state;
        BoardId = board;
        Licence = licence;
        Detail = detail;

        // Without a board macros play into nothing, so only lock them once a board says it has no licence.
        _engine.MacrosAllowed = state == LicenceState.NoBoard || Has(LicensedFeature.Macros);
        if (changed)
        {
            _log.LogInformation("Licence state: {State} (board {Board})", state, board ?? "none");
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnMacroBlocked()
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastMacroNoticeTicks);
        if (last != 0 && now - last < MacroNoticeInterval.TotalMilliseconds)
        {
            return;
        }

        Interlocked.Exchange(ref _lastMacroNoticeTicks, now);
        _notify.Value.Notify("Macros need ESPCon Pro", ProRequiredException.MessageFor(LicensedFeature.Macros), NotifyKind.Info,
            important: true, onClick: ShowLicencePage);
    }

    private string RequireBoard()
    {
        if (_dongle.State != DongleState.Connected || _dongle.Info is null)
        {
            throw new UserFacingException("Connect your board first. A licence belongs to one board.");
        }

        return _dongle.Info.ChipId ?? throw new UserFacingException(
            "Update the board's firmware to 1.0.4 or newer (Device page) first. Older firmware can't hold a licence.");
    }

    private string LicencePath(string board) => Path.Combine(LicenceDirectory, Licences.FileNameFor(board) + ".lic");

    private string KeyPath(string board) => Path.Combine(LicenceDirectory, Licences.FileNameFor(board) + ".key");

    private byte[]? LoadLocal(string board)
    {
        try
        {
            string path = LicencePath(board);
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Couldn't read the saved licence: {Message}", ex.Message);
            return null;
        }
    }

    private bool LocalMatches(string board, byte[] envelope) => LoadLocal(board) is { } local && local.AsSpan().SequenceEqual(envelope);

    private void SaveLocal(string board, byte[] envelope, string? activationKey)
    {
        try
        {
            Directory.CreateDirectory(LicenceDirectory);
            File.WriteAllBytes(LicencePath(board), envelope);
            if (activationKey is not null)
            {
                File.WriteAllText(KeyPath(board), activationKey);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Couldn't save the licence in the app: {Message}", ex.Message);
        }
    }

    private void DeleteLocal(string board)
    {
        foreach (var path in new[] { LicencePath(board), KeyPath(board) })
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning("Couldn't delete {File}: {Message}", Path.GetFileName(path), ex.Message);
            }
        }
    }
}
