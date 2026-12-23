using JoyConEsp.Companion.Core.Protocol;
using JoyConEsp.Companion.Core.Transport;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Core.Discovery;

/// <summary>
/// Identifies what is on a serial port: JoyConESP firmware (HELLO), legacy JoyConESP
/// (text console), or, through the ROM bootloader, the chip type. Stateless and thread-safe;
/// each probe opens and closes the port itself.
/// </summary>
public sealed class DeviceProber
{
    private static readonly string[] LegacyMarkers = ["amiibo load", "JoyConESP"];

    private readonly ISerialTransportFactory _factory;
    private readonly Func<IFirmwareFlasher?> _flasher;
    private readonly ILogger _logger;
    private readonly TimeSpan _helloWindow;
    private readonly TimeSpan _textWindow;

    /// <summary>Creates a prober.</summary>
    /// <param name="factory">Opens ports (including the simulated one).</param>
    /// <param name="flasher">Resolves the ROM bootloader client, or returns null when none is available.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="helloWindow">How long to wait for HELLO_RESP. Default 1.5 s.</param>
    /// <param name="textWindow">How long to wait for console text after "help". Default 1 s.</param>
    public DeviceProber(
        ISerialTransportFactory factory,
        Func<IFirmwareFlasher?>? flasher = null,
        ILogger<DeviceProber>? logger = null,
        TimeSpan? helloWindow = null,
        TimeSpan? textWindow = null)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _flasher = flasher ?? (() => null);
        _logger = logger ?? NullLogger<DeviceProber>.Instance;
        _helloWindow = helloWindow ?? TimeSpan.FromMilliseconds(1500);
        _textWindow = textWindow ?? TimeSpan.FromSeconds(1);
    }

    /// <summary>See <see cref="IDeviceDiscovery.ProbeAsync"/>.</summary>
    public async Task<DeviceProbeResult> ProbeAsync(SerialDeviceCandidate device, bool allowBootloader, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (string.IsNullOrEmpty(device.PortName))
        {
            string hint = UsbIds.DriverHint(device.Bridge);
            return Result(device, ProbeOutcome.PortError, hint, error: new DeviceError(DeviceErrorKind.DriverProblem, hint));
        }

        _logger.LogInformation("Probing {Port} ({Name})", device.PortName, device.FriendlyName);
        bool sawText;
        ISerialTransport transport = _factory.Create(device.PortName);
        try
        {
            try
            {
                await transport.OpenAsync(ct).ConfigureAwait(false);
            }
            catch (DeviceException ex)
            {
                return PortError(device, ex);
            }

            var session = new ProbeSession(transport, ct);
            DeviceProbeResult? hello = await TryHelloAsync(device, session).ConfigureAwait(false);
            if (hello is not null)
            {
                return hello;
            }

            if (session.TextContainsAny(LegacyMarkers))
            {
                return Legacy(device);
            }

            await session.WriteAsync("\r\nhelp\r\n"u8.ToArray()).ConfigureAwait(false);
            await session.ReadUntilAsync(_textWindow, () => session.TextContainsAny(LegacyMarkers)).ConfigureAwait(false);
            if (session.TextContainsAny(LegacyMarkers))
            {
                return Legacy(device);
            }

            sawText = session.Lines.Count > 0;
        }
        catch (DeviceException ex)
        {
            return PortError(device, ex);
        }
        finally
        {
            await transport.DisposeAsync().ConfigureAwait(false);
        }

        if (allowBootloader && _flasher() is { } flasher)
        {
            return await ProbeBootloaderAsync(device, flasher, ct).ConfigureAwait(false);
        }

        string message = sawText
            ? "This board runs other firmware. Install the JoyConESP firmware to use it."
            : $"Nothing answered on {device.PortName}. If this is your ESP32, install the JoyConESP firmware.";
        return Result(device, ProbeOutcome.NoResponse, message);
    }

    private async Task<DeviceProbeResult?> TryHelloAsync(SerialDeviceCandidate device, ProbeSession session)
    {
        byte seq = (byte)Random.Shared.Next(1, 255);
        byte[] hello = FrameEncoder.Encode(MessageType.Hello, seq, Payloads.EncodeHello());
        Frame? response = null;
        DateTime deadline = DateTime.UtcNow + _helloWindow;
        while (response is null && DateTime.UtcNow < deadline)
        {
            await session.WriteAsync(hello).ConfigureAwait(false);
            TimeSpan window = TimeSpan.FromMilliseconds(Math.Min(500, Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds)));
            response = await session.ReadUntilFrameAsync(window, f => f.Type == MessageType.HelloResp).ConfigureAwait(false);
        }

        if (response is null)
        {
            return null;
        }

        byte proto = Payloads.PeekProtocolVersion(response.Payload);
        DeviceInfo? info = null;
        try
        {
            info = Payloads.DecodeHelloResponse(response.Payload);
        }
        catch (ProtocolException ex)
        {
            _logger.LogDebug("Couldn't parse HELLO_RESP on {Port}: {Message}", device.PortName, ex.Message);
        }

        if (proto == ProtocolConstants.ProtocolVersion && info is not null)
        {
            // Leave companion mode right away so the next connection starts cleanly.
            await session.WriteAsync(FrameEncoder.Encode(MessageType.Bye, (byte)(seq + 1), [])).ConfigureAwait(false);
            await session.ReadUntilFrameAsync(TimeSpan.FromMilliseconds(200), f => f.Type == MessageType.Ack).ConfigureAwait(false);
            return new DeviceProbeResult
            {
                Outcome = ProbeOutcome.JoyConEsp,
                Device = device,
                Info = info,
                Message = $"JoyConESP {info.FirmwareVersion} found on {device.PortName}.",
            };
        }

        string fw = info?.FirmwareVersion is { Length: > 0 } v ? $" ({v})" : "";
        if (proto < ProtocolConstants.ProtocolVersion || info is null)
        {
            return new DeviceProbeResult
            {
                Outcome = ProbeOutcome.LegacyJoyConEsp,
                Device = device,
                Info = info,
                Message = $"This board has an older JoyConESP firmware{fw}. Install the update to use it with the app.",
                Error = new DeviceError(DeviceErrorKind.ProtocolMismatch, "The firmware is out of date."),
            };
        }

        string newer = $"This board has a newer JoyConESP firmware{fw} than this app understands. Update the app.";
        return new DeviceProbeResult
        {
            Outcome = ProbeOutcome.JoyConEsp,
            Device = device,
            Info = info,
            Message = newer,
            Error = new DeviceError(DeviceErrorKind.ProtocolMismatch, newer),
        };
    }

    private async Task<DeviceProbeResult> ProbeBootloaderAsync(SerialDeviceCandidate device, IFirmwareFlasher flasher, CancellationToken ct)
    {
        try
        {
            ChipInfo chip = await flasher.DetectChipAsync(device.PortName, ct).ConfigureAwait(false);
            if (chip.HasBluetoothClassic)
            {
                return new DeviceProbeResult
                {
                    Outcome = ProbeOutcome.CompatibleEsp32,
                    Device = device,
                    Chip = chip,
                    Message = $"Compatible ESP32 found ({chip.Description}). Install the JoyConESP firmware to use it.",
                };
            }

            string family = FamilyName(chip.Family);
            return new DeviceProbeResult
            {
                Outcome = ProbeOutcome.IncompatibleChip,
                Device = device,
                Chip = chip,
                Message = $"This board has an {family} chip, which has no Bluetooth Classic. Only the original ESP32 can act as a Switch controller.",
                Error = new DeviceError(DeviceErrorKind.WrongChip, $"{family} has no Bluetooth Classic."),
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DeviceException ex) when (ex.Kind is DeviceErrorKind.PortBusy or DeviceErrorKind.PortNotFound or DeviceErrorKind.AccessDenied or DeviceErrorKind.DriverProblem)
        {
            return PortError(device, ex);
        }
        catch (DeviceException ex)
        {
            _logger.LogInformation("Bootloader probe on {Port} failed: {Message}", device.PortName, ex.Message);
            return Result(
                device,
                ProbeOutcome.NoResponse,
                "The board didn't respond, not even in download mode. Hold the BOOT button while plugging it in, then try again.",
                ex.ToError());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bootloader probe on {Port} threw", device.PortName);
            return Result(device, ProbeOutcome.NoResponse, "The board didn't respond in download mode.", new DeviceError(DeviceErrorKind.Unknown, ex.Message));
        }
    }

    /// <summary>"ESP32-S3" for <see cref="ChipFamily.Esp32S3"/>.</summary>
    public static string FamilyName(ChipFamily family) => family switch
    {
        ChipFamily.Unknown => "unknown",
        ChipFamily.Esp32 => "ESP32",
        ChipFamily.Esp8266 => "ESP8266",
        _ => "ESP32-" + family.ToString()[5..].ToUpperInvariant(),
    };

    private static DeviceProbeResult Legacy(SerialDeviceCandidate device) => Result(
        device,
        ProbeOutcome.LegacyJoyConEsp,
        "This board has an old JoyConESP firmware. Install the update to use it with the app.");

    private static DeviceProbeResult PortError(SerialDeviceCandidate device, DeviceException ex) =>
        Result(device, ProbeOutcome.PortError, ex.Message, ex.ToError());

    private static DeviceProbeResult Result(SerialDeviceCandidate device, ProbeOutcome outcome, string message, DeviceError? error = null) =>
        new() { Outcome = outcome, Device = device, Message = message, Error = error };

    /// <summary>Reads frames and text from an open port during a probe.</summary>
    private sealed class ProbeSession
    {
        private readonly ISerialTransport _transport;
        private readonly CancellationToken _ct;
        private readonly FrameReader _reader = new();
        private readonly byte[] _buffer = new byte[2048];
        private readonly List<FrameReaderItem> _items = [];

        public ProbeSession(ISerialTransport transport, CancellationToken ct)
        {
            _transport = transport;
            _ct = ct;
        }

        public List<string> Lines { get; } = [];

        public bool TextContainsAny(string[] markers) =>
            Lines.Any(l => markers.Any(m => l.Contains(m, StringComparison.OrdinalIgnoreCase)));

        public ValueTask WriteAsync(byte[] data) => _transport.WriteAsync(data, _ct);

        public async Task<Frame?> ReadUntilFrameAsync(TimeSpan window, Func<Frame, bool> match)
        {
            Frame? found = null;
            await ReadAsync(window, f =>
            {
                if (match(f))
                {
                    found = f;
                }
            }, () => found is not null).ConfigureAwait(false);
            return found;
        }

        public Task ReadUntilAsync(TimeSpan window, Func<bool> done) => ReadAsync(window, _ => { }, done);

        private async Task ReadAsync(TimeSpan window, Action<Frame> onFrame, Func<bool> done)
        {
            DateTime deadline = DateTime.UtcNow + window;
            while (!done())
            {
                TimeSpan left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero)
                {
                    break;
                }

                int n = await _transport.ReadAsync(_buffer, left < TimeSpan.FromMilliseconds(100) ? left : TimeSpan.FromMilliseconds(100), _ct).ConfigureAwait(false);
                _items.Clear();
                if (n > 0)
                {
                    _reader.Feed(_buffer.AsSpan(0, n), _items);
                }
                else
                {
                    _reader.FlushIdle(_items);
                }

                foreach (FrameReaderItem item in _items)
                {
                    if (item.Frame is { } f)
                    {
                        onFrame(f);
                    }
                    else if (item.Text is { } t)
                    {
                        Lines.Add(t);
                    }
                }
            }
        }
    }
}
