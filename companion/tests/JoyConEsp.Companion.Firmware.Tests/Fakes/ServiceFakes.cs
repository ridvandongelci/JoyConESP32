using System.Net;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Settings;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Firmware.Tests.Fakes;

internal sealed class FakeAppPaths(string root) : IAppPaths
{
    public string DataDirectory => Path.Combine(root, "data");

    public string ProfilesDirectory => Path.Combine(root, "profiles");

    public string AmiiboDirectory => Path.Combine(root, "amiibo");

    public string SettingsFile => Path.Combine(root, "settings.json");

    public string LocalDirectory => Path.Combine(root, "local");

    public string LogDirectory => Path.Combine(root, "logs");

    public string FirmwareCacheDirectory => Path.Combine(root, "cache");

    public string BundledFirmwareDirectory => Path.Combine(root, "bundled");
}

/// <summary>Records flash calls; optionally throws.</summary>
internal sealed class FakeFlasher : IFirmwareFlasher
{
    public List<(string Port, string Version)> Flashes { get; } = [];

    public Exception? Throw { get; set; }

    public Action? OnFlash { get; set; }

    public Task<ChipInfo> DetectChipAsync(string portName, CancellationToken ct) =>
        Task.FromResult(new ChipInfo { Family = ChipFamily.Esp32, Description = "ESP32-D0WD-V3 (revision v3.1)" });

    public Task FlashAsync(string portName, FirmwarePackage package, IProgress<FlashProgress>? progress, CancellationToken ct)
    {
        Flashes.Add((portName, package.Version));
        progress?.Report(new FlashProgress(FlashStage.Writing, 0.5, "Writing firmware… 50%"));
        progress?.Report(new FlashProgress(FlashStage.Done, 1.0, "Firmware installed."));
        if (Throw is not null)
        {
            throw Throw;
        }

        OnFlash?.Invoke();
        return Task.CompletedTask;
    }
}

/// <summary>Just enough of a dongle manager: lends the port, then "reconnects" with a given firmware version.</summary>
internal sealed class FakeDongleManager : IDongleManager
{
    public string? ReconnectVersion { get; set; } = "1.0.0";

    public bool Reconnect { get; set; } = true;

    public List<string> LentPorts { get; } = [];

    public DongleState State { get; private set; } = DongleState.Connected;

    public string StateMessage => State.ToString();

    public DeviceError? LastError => null;

    public IDongleConnection? Connection => null;

    public SerialDeviceCandidate? Device => null;

    public DeviceInfo? Info { get; private set; }

    public DeviceStatus? Status => null;

    public string? PreferredDongleAddress { get; set; }

    public bool AutoReconnect { get; set; } = true;

    public event EventHandler? StateChanged;

    public event EventHandler<DeviceStatus>? StatusChanged { add { } remove { } }

    public event EventHandler<float>? RumbleChanged { add { } remove { } }

    public event EventHandler<byte[]>? AmiiboWritten { add { } remove { } }

    public event EventHandler<DeviceLogEntry>? LogReceived { add { } remove { } }

    public void Start()
    {
    }

    public Task<bool> ConnectAsync(SerialDeviceCandidate device, CancellationToken ct = default) => Task.FromResult(true);

    public Task DisconnectAsync() => Task.CompletedTask;

    public void SendInput(in ControllerInput input)
    {
    }

    public async Task<T> RunWithPortAsync<T>(SerialDeviceCandidate device, Func<string, CancellationToken, Task<T>> action, CancellationToken ct = default)
    {
        LentPorts.Add(device.PortName);
        SetState(DongleState.Busy, null);
        T result;
        try
        {
            result = await action(device.PortName, ct);
        }
        catch
        {
            SetState(DongleState.NeedsFirmware, null);
            throw;
        }

        if (Reconnect)
        {
            // Reconnect a little later, on another thread, like the real manager.
            _ = Task.Run(async () =>
            {
                await Task.Delay(50);
                SetState(DongleState.Connecting, null);
                SetState(DongleState.Connected, NewInfo(ReconnectVersion ?? "0.0.0"));
            });
        }

        return result;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public static DeviceInfo NewInfo(string version) => new()
    {
        ProtocolVersion = 1,
        FirmwareVersion = version,
        BuildId = "test",
        IdfVersion = "v5.5",
        BluetoothAddress = "24:0A:C4:12:34:56",
        ControllerType = ControllerType.Pro,
        Capabilities = DeviceCapabilities.Amiibo,
        MaxPayload = 1200,
        InputTimeoutMs = 500,
    };

    private void SetState(DongleState state, DeviceInfo? info)
    {
        State = state;
        Info = info;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>Serves canned responses by absolute URL; anything else is a network error.</summary>
internal sealed class FakeHttpHandler : HttpMessageHandler
{
    public Dictionary<string, Func<HttpResponseMessage>> Routes { get; } = new(StringComparer.Ordinal);

    public List<string> Requests { get; } = [];

    public void Add(string url, byte[] body, HttpStatusCode status = HttpStatusCode.OK) =>
        Routes[url] = () => new HttpResponseMessage(status) { Content = new ByteArrayContent(body) };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.AbsoluteUri;
        Requests.Add(url);
        if (!Routes.TryGetValue(url, out var make))
        {
            throw new HttpRequestException("No such host is known.");
        }

        var response = make();
        response.RequestMessage = request;
        return Task.FromResult(response);
    }
}
