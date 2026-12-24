using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Core.Simulation;

/// <summary>The demo device ("Demo mode (no hardware)") as the app sees it.</summary>
public static class SimulatedDevice
{
    /// <summary>The pseudo port name that routes to the in-process simulator instead of a COM port.</summary>
    public const string PortName = "SIMULATED";

    /// <summary>The candidate to offer in device lists.</summary>
    public static SerialDeviceCandidate Candidate { get; } = new()
    {
        PortName = PortName,
        FriendlyName = "Demo mode (no hardware)",
        InstanceId = @"SIMULATED\JOYCONESP\0",
        SerialNumber = "SIM0001",
        Bridge = UsbBridgeKind.Unknown,
    };

    /// <summary>True when <paramref name="portName"/> is the simulated port.</summary>
    public static bool IsSimulated(string? portName) =>
        string.Equals(portName, PortName, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="device"/> is the simulated device.</summary>
    public static bool IsSimulated(SerialDeviceCandidate? device) => IsSimulated(device?.PortName);
}

/// <summary>Which firmware the simulator pretends to run.</summary>
public enum SimulatedFirmware
{
    /// <summary>Current ESPCon firmware with the companion protocol.</summary>
    Current,

    /// <summary>ESPCon from before the protocol: text console only.</summary>
    Legacy,

    /// <summary>Something that never answers (blank chip, other firmware with no output).</summary>
    Silent,
}

/// <summary>How the simulated board behaves. The defaults look like a real board.</summary>
public sealed record SimulatedDongleOptions
{
    /// <summary>The board's Bluetooth address.</summary>
    public string BluetoothAddress { get; init; } = "02:4A:43:45:53:50";

    /// <summary>The chip's factory MAC (HELLO_RESP chip id), or null to leave it out like firmware before 1.0.4.</summary>
    public string? ChipId { get; init; } = "02:4A:43:45:53:4E";

    /// <summary>Reported firmware version.</summary>
    public string FirmwareVersion { get; init; } = "1.0.0";

    /// <summary>Reported protocol version (set to something else to test mismatches).</summary>
    public byte ProtocolVersion { get; init; } = 1;

    /// <summary>Which firmware it runs.</summary>
    public SimulatedFirmware Firmware { get; init; } = SimulatedFirmware.Current;

    /// <summary>Controller type at power-on.</summary>
    public ControllerType InitialType { get; init; } = ControllerType.Pro;

    /// <summary>Paired to a (pretend) Switch at power-on, so it reconnects by itself.</summary>
    public bool StartPaired { get; init; } = true;

    /// <summary>Time from reset until the console answers. Real boards: about 1.5 s.</summary>
    public TimeSpan BootDelay { get; init; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>Time from boot until the pretend Switch connects.</summary>
    public TimeSpan BluetoothConnectDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Periodic STATUS interval.</summary>
    public TimeSpan StatusInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Periodic LOG interval, or zero for none.</summary>
    public TimeSpan LogInterval { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>Leave companion mode after this long without a host frame.</summary>
    public TimeSpan KeepaliveTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Host input is released this long after the last SET_INPUT.</summary>
    public TimeSpan InputTimeout { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Pretend a game scans for an amiibo for 6 s every 30 s while connected (demo).</summary>
    public bool SimulateGameScanning { get; init; }

    /// <summary>Rumble amplitude while the host holds ZR (0 = off).</summary>
    public byte ZrRumbleAmplitude { get; init; } = 200;
}

/// <summary>Faults to inject (tests). Changes take effect immediately. Thread-safe.</summary>
public sealed class SimulatedFaults
{
    private volatile int _dropEveryNthOutgoing;
    private volatile int _dropEveryNthIncoming;
    private volatile int _dropEveryNthResponse;
    private volatile int _corruptEveryNthOutgoing;
    private volatile int _injectTextEveryNth;
    private volatile string? _injectedText = "W (1234) BT_HCI: hci cmd send: sniff mode";
    private volatile bool _silent;

    /// <summary>Drop every Nth frame the board sends (0 = off).</summary>
    public int DropEveryNthOutgoing { get => _dropEveryNthOutgoing; set => _dropEveryNthOutgoing = Math.Max(0, value); }

    /// <summary>Drop every Nth answer to a command (ACK, PONG, HELLO_RESP, data replies), not counting events (0 = off).</summary>
    public int DropEveryNthResponse { get => _dropEveryNthResponse; set => _dropEveryNthResponse = Math.Max(0, value); }

    /// <summary>Ignore every Nth valid frame the board receives (0 = off).</summary>
    public int DropEveryNthIncoming { get => _dropEveryNthIncoming; set => _dropEveryNthIncoming = Math.Max(0, value); }

    /// <summary>Corrupt the CRC of every Nth frame the board sends (0 = off).</summary>
    public int CorruptCrcEveryNthOutgoing { get => _corruptEveryNthOutgoing; set => _corruptEveryNthOutgoing = Math.Max(0, value); }

    /// <summary>Send <see cref="InjectedText"/> as raw text before every Nth outgoing frame (0 = off).</summary>
    public int InjectTextEveryNth { get => _injectTextEveryNth; set => _injectTextEveryNth = Math.Max(0, value); }

    /// <summary>The raw text to inject (a newline is added).</summary>
    public string? InjectedText { get => _injectedText; set => _injectedText = value; }

    /// <summary>Stop sending and answering anything (as if the firmware hung).</summary>
    public bool Silent { get => _silent; set => _silent = value; }

    /// <summary>Turns every fault off.</summary>
    public void Clear()
    {
        DropEveryNthOutgoing = 0;
        DropEveryNthIncoming = 0;
        DropEveryNthResponse = 0;
        CorruptCrcEveryNthOutgoing = 0;
        InjectTextEveryNth = 0;
        Silent = false;
    }
}
