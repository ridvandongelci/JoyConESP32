using JoyConEsp.Companion.Core.Connection;
using JoyConEsp.Companion.Core.Simulation;

namespace JoyConEsp.Companion.Core;

/// <summary>Options for the Core services, set through <see cref="ServiceCollectionExtensions.AddCompanionCore"/>.</summary>
public sealed class CoreOptions
{
    /// <summary>
    /// Lists the "Demo mode (no hardware)" device (<see cref="SimulatedDevice.Candidate"/>) in
    /// <c>IDeviceDiscovery.GetDevices()</c>. Can also be changed at runtime through
    /// <see cref="Discovery.DeviceDiscovery.IncludeSimulatedDevice"/>.
    /// </summary>
    public bool IncludeSimulatedDevice { get; set; }

    /// <summary>How the demo device behaves.</summary>
    public SimulatedDongleOptions SimulatedDevice { get; set; } = new() { SimulateGameScanning = true };

    /// <summary>Protocol timing for connections.</summary>
    public DongleConnectionOptions Connection { get; set; } = DongleConnectionOptions.Default;

    /// <summary>How long a probe waits for HELLO_RESP. Default 1.5 s.</summary>
    public TimeSpan ProbeHelloWindow { get; set; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>How long a probe waits for console text after sending "help". Default 1 s.</summary>
    public TimeSpan ProbeTextWindow { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long to retry HELLO after the board reboots (SET_TYPE, REBOOT, flashing). Default 10 s.</summary>
    public TimeSpan RebootReconnectWindow { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Polling interval that backs up the WMI device-change watcher. Default 3 s.</summary>
    public TimeSpan DevicePollInterval { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Overrides %AppData%\JoyConESP (tests, portable mode). Null for the default.</summary>
    public string? DataDirectory { get; set; }

    /// <summary>Overrides %LocalAppData%\JoyConESP. Null for the default.</summary>
    public string? LocalDirectory { get; set; }
}
