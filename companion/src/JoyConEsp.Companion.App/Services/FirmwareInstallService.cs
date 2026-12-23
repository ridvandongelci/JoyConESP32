using CommunityToolkit.Mvvm.ComponentModel;
using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.Services;

/// <summary>
/// Runs a firmware install and exposes its progress for the UI (setup wizard and
/// Device page). While writing, the app refuses to close or navigate away.
/// Properties change on the UI thread.
/// </summary>
public sealed partial class FirmwareInstallService : ObservableObject
{
    private readonly IFirmwareService _firmware;
    private readonly IDongleManager _dongle;
    private readonly AppBusyState _busy;
    private readonly IUiDispatcher _ui;
    private readonly ILogger<FirmwareInstallService> _log;
    private CancellationTokenSource? _cts;

    public FirmwareInstallService(IFirmwareService firmware, IDongleManager dongle, AppBusyState busy, IUiDispatcher ui, ILogger<FirmwareInstallService> log)
    {
        _firmware = firmware;
        _dongle = dongle;
        _busy = busy;
        _ui = ui;
        _log = log;
    }

    [ObservableProperty] private bool _isInstalling;
    [ObservableProperty] private double _fraction;
    [ObservableProperty] private string _stageText = "";
    [ObservableProperty] private string _detailText = "";
    [ObservableProperty] private FlashStage _stage;

    /// <summary>True while the board's flash is being erased/written: cancelling leaves it without firmware.</summary>
    [ObservableProperty] private bool _isWriting;

    [ObservableProperty] private bool _succeeded;
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private string? _errorHelp;
    [ObservableProperty] private DeviceErrorKind? _errorKind;
    [ObservableProperty] private string? _errorDetails;
    [ObservableProperty] private string? _installedVersion;

    public event EventHandler<bool>? Completed;

    /// <summary>Installs <paramref name="package"/>. Returns true on success. Never throws.</summary>
    public async Task<bool> InstallAsync(SerialDeviceCandidate device, FirmwarePackage package)
    {
        if (IsInstalling) return false;
        _cts = new CancellationTokenSource();
        Reset();
        IsInstalling = true;
        StageText = HelpText.StageText(FlashStage.Preparing);
        _log.LogInformation("Installing firmware {Version} on {Port} (source {Source}, trusted {Trusted})",
            package.Version, device.PortName, package.SourcePath, package.IsTrusted);

        var progress = new Progress<FlashProgress>(OnProgress);
        using var busy = _busy.BeginFlashing();
        bool ok = false;
        try
        {
            await _firmware.InstallAsync(device, package, progress, _cts.Token).ConfigureAwait(true);
            ok = true;
            Succeeded = true;
            Fraction = 1;
            Stage = FlashStage.Done;
            StageText = "Firmware installed";
            DetailText = $"Version {package.Version} is now on your board.";
            InstalledVersion = package.Version;
            _log.LogInformation("Firmware {Version} installed", package.Version);
        }
        catch (OperationCanceledException)
        {
            ErrorText = "Installation cancelled";
            ErrorHelp = IsWriting
                ? "The board may have no working firmware now. That's safe: you can install it again any time."
                : "Nothing was changed on the board.";
            _log.LogInformation("Firmware install cancelled at {Stage}", Stage);
        }
        catch (DeviceException ex)
        {
            ErrorKind = ex.Kind;
            ErrorText = "The firmware couldn't be installed";
            ErrorHelp = HelpText.ForError(ex.Kind);
            ErrorDetails = ex.Message;
            _log.LogWarning(ex, "Firmware install failed ({Kind})", ex.Kind);
        }
        catch (FirmwarePackageException ex)
        {
            ErrorText = "The firmware package was refused";
            ErrorHelp = HelpText.ForReject(ex.Reason);
            ErrorDetails = ex.Message;
            _log.LogWarning(ex, "Firmware package refused ({Reason})", ex.Reason);
        }
        catch (Exception ex)
        {
            ErrorText = "The firmware couldn't be installed";
            ErrorHelp = "Something unexpected went wrong. Unplug the board, plug it back in and try again. The board can't be damaged by a failed install.";
            ErrorDetails = ex.ToString();
            _log.LogError(ex, "Firmware install failed unexpectedly");
        }
        finally
        {
            IsInstalling = false;
            IsWriting = false;
            _cts.Dispose();
            _cts = null;
        }

        Completed?.Invoke(this, ok);
        return ok;
    }

    public void Cancel()
    {
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Reset()
    {
        Fraction = 0;
        Stage = FlashStage.Preparing;
        StageText = "";
        DetailText = "";
        IsWriting = false;
        Succeeded = false;
        ErrorText = null;
        ErrorHelp = null;
        ErrorKind = null;
        ErrorDetails = null;
    }

    private void OnProgress(FlashProgress p)
    {
        // Progress<T> captured the UI context; still guard in case it was created off-thread.
        _ui.Post(() =>
        {
            Stage = p.Stage;
            Fraction = Math.Clamp(p.Fraction, 0, 1);
            StageText = HelpText.StageText(p.Stage);
            DetailText = p.BytesTotal > 0 && p.Stage == FlashStage.Writing
                ? $"{p.BytesDone / 1024:N0} of {p.BytesTotal / 1024:N0} KB"
                : p.Message;
            IsWriting = p.Stage is FlashStage.Erasing or FlashStage.Writing or FlashStage.Verifying;
        });
    }
}
