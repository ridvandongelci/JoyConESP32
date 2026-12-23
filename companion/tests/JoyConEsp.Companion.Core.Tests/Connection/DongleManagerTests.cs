using System.Collections.Concurrent;
using JoyConEsp.Companion.Core.Connection;
using JoyConEsp.Companion.Core.Discovery;
using JoyConEsp.Companion.Core.Simulation;
using JoyConEsp.Companion.Core.Transport;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Core.Tests.Connection;

public sealed class DongleManagerTests : IAsyncLifetime
{
    private SimulatedDongle _sim = null!;
    private DeviceDiscovery _discovery = null!;
    private DongleManager _manager = null!;
    private readonly ConcurrentQueue<DongleState> _states = new();

    private void Build(SimulatedDongleOptions? simOptions = null)
    {
        _sim = new SimulatedDongle(simOptions ?? TestUtil.FastSim());
        var options = new CoreOptions
        {
            IncludeSimulatedDevice = true,
            Connection = DongleConnectionOptions.Default with { HandshakeTimeout = TimeSpan.FromSeconds(1.5) },
            DevicePollInterval = TimeSpan.FromMilliseconds(500),
        };
        var factory = new SerialTransportFactory(_sim);
        var prober = new DeviceProber(factory, helloWindow: TimeSpan.FromMilliseconds(600), textWindow: TimeSpan.FromMilliseconds(400));
        _discovery = new DeviceDiscovery(new FakeEnumerator(), prober, options, _sim);
        _manager = new DongleManager(_discovery, factory, options);
        _manager.StateChanged += (_, _) => _states.Enqueue(_manager.State);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_manager is not null)
        {
            await _manager.DisposeAsync();
            _discovery.Dispose();
            await _sim.DisposeAsync();
        }
    }

    [Fact]
    public async Task Connect_and_disconnect()
    {
        Build();
        Assert.Equal(DongleState.NoDevice, _manager.State);
        Assert.True(await _manager.ConnectAsync(SimulatedDevice.Candidate));
        Assert.Equal(DongleState.Connected, _manager.State);
        Assert.NotNull(_manager.Connection);
        Assert.Equal("02:4A:43:45:53:50", _manager.Info?.BluetoothAddress);
        Assert.Equal("Connected to the demo device.", _manager.StateMessage);

        var statuses = new ConcurrentQueue<DeviceStatus>();
        _manager.StatusChanged += (_, s) => statuses.Enqueue(s);
        Assert.True(await TestUtil.WaitUntilAsync(() => !statuses.IsEmpty));
        Assert.NotNull(_manager.Status);

        _manager.SendInput(new ControllerInput(SwitchButton.X, default, default));
        Assert.True(await TestUtil.WaitUntilAsync(() => _sim.LastInput.Buttons == (uint)SwitchButton.X));

        await _manager.DisconnectAsync();
        Assert.Equal(DongleState.NoDevice, _manager.State);
        Assert.Null(_manager.Connection);
        Assert.Equal(1, _sim.ByesReceived);
        _manager.SendInput(ControllerInput.Neutral); // ignored, doesn't throw
    }

    [Fact]
    public async Task Reconnects_after_set_type_reboot()
    {
        Build();
        Assert.True(await _manager.ConnectAsync(SimulatedDevice.Candidate));
        await _manager.Connection!.SetControllerTypeAsync(ControllerType.LeftJoyCon);
        Assert.True(await TestUtil.WaitUntilAsync(
            () => _manager.State == DongleState.Connected && _manager.Info?.ControllerType == ControllerType.LeftJoyCon,
            TimeSpan.FromSeconds(15)));
        Assert.Contains(DongleState.Connecting, _states.SkipWhile(s => s != DongleState.Connected));
        Assert.True(_sim.HellosReceived >= 2);
    }

    [Fact]
    public async Task Reconnects_after_factory_reset_and_reboot()
    {
        Build();
        Assert.True(await _manager.ConnectAsync(SimulatedDevice.Candidate));
        await _manager.Connection!.RebootAsync();
        Assert.True(await TestUtil.WaitUntilAsync(
            () => _sim.RebootCount == 1 && _manager.State == DongleState.Connected,
            TimeSpan.FromSeconds(15)));
        await _manager.Connection!.LoadAmiiboAsync(TestUtil.RawAmiibo(), false);
        await _manager.Connection!.FactoryResetAsync();
        Assert.True(await TestUtil.WaitUntilAsync(
            () => _sim.RebootCount == 2 && _manager.State == DongleState.Connected,
            TimeSpan.FromSeconds(15)));
        Assert.Null(_sim.AmiiboData);
        Assert.Null(await _manager.Connection!.ReadAmiiboAsync());
    }

    [Fact]
    public async Task Unplug_then_replug_reconnects()
    {
        Build();
        _manager.Start();
        Assert.True(await _manager.ConnectAsync(SimulatedDevice.Candidate));
        _sim.Unplug();
        Assert.True(await TestUtil.WaitUntilAsync(() => _manager.State == DongleState.NoDevice));
        Assert.Contains("unplugged", _manager.StateMessage, StringComparison.OrdinalIgnoreCase);
        _sim.PlugIn();
        Assert.True(await TestUtil.WaitUntilAsync(() => _manager.State == DongleState.Connected, TimeSpan.FromSeconds(15)));
    }

    [Fact]
    public async Task Auto_connects_to_the_preferred_dongle()
    {
        Build();
        _manager.PreferredDongleAddress = "02:4a:43:45:53:50";
        _manager.Start();
        Assert.True(await TestUtil.WaitUntilAsync(() => _manager.State == DongleState.Connected, TimeSpan.FromSeconds(15)));
        Assert.Equal(SimulatedDevice.PortName, _manager.Device?.PortName);
    }

    [Fact]
    public async Task Does_not_auto_connect_without_a_preferred_dongle()
    {
        Build();
        _manager.Start();
        await Task.Delay(1000);
        Assert.Equal(DongleState.NoDevice, _manager.State);
        Assert.Equal(0, _sim.HellosReceived);
    }

    [Fact]
    public async Task Ignores_a_dongle_with_another_address()
    {
        Build();
        _manager.PreferredDongleAddress = "AA:BB:CC:DD:EE:FF";
        _manager.Start();
        Assert.True(await TestUtil.WaitUntilAsync(() => _sim.HellosReceived >= 1));
        await Task.Delay(800);
        Assert.NotEqual(DongleState.Connected, _manager.State);
    }

    [Fact]
    public async Task Legacy_firmware_needs_firmware()
    {
        Build(TestUtil.FastSim(o => o with { Firmware = SimulatedFirmware.Legacy }));
        Assert.False(await _manager.ConnectAsync(SimulatedDevice.Candidate));
        Assert.Equal(DongleState.NeedsFirmware, _manager.State);
        Assert.Contains("old JoyConESP firmware", _manager.StateMessage, StringComparison.Ordinal);
        Assert.Equal(SimulatedDevice.PortName, _manager.Device?.PortName);
    }

    [Fact]
    public async Task Older_protocol_needs_firmware_newer_is_an_error()
    {
        Build(TestUtil.FastSim(o => o with { ProtocolVersion = 0 }));
        Assert.False(await _manager.ConnectAsync(SimulatedDevice.Candidate));
        Assert.Equal(DongleState.NeedsFirmware, _manager.State);
        Assert.Equal(DeviceErrorKind.ProtocolMismatch, _manager.LastError?.Kind);
        Assert.NotNull(_manager.Info);
    }

    [Fact]
    public async Task Run_with_port_lends_the_port_and_reconnects()
    {
        Build();
        Assert.True(await _manager.ConnectAsync(SimulatedDevice.Candidate));
        int result = await _manager.RunWithPortAsync(SimulatedDevice.Candidate, async (port, ct) =>
        {
            Assert.Equal(SimulatedDevice.PortName, port);
            Assert.Equal(DongleState.Busy, _manager.State);
            Assert.Null(_manager.Connection);
            Assert.True(await TestUtil.WaitUntilAsync(() => !_sim.IsAttached));
            await Task.Delay(50, ct);
            return 42;
        });
        Assert.Equal(42, result);
        Assert.Equal(DongleState.Connected, _manager.State);
    }

    [Fact]
    public async Task Run_with_port_reconnects_even_when_the_action_throws()
    {
        Build();
        Assert.True(await _manager.ConnectAsync(SimulatedDevice.Candidate));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _manager.RunWithPortAsync<int>(SimulatedDevice.Candidate, (_, _) => throw new InvalidOperationException("flash failed")));
        Assert.Equal(DongleState.Connected, _manager.State);
    }

    [Fact]
    public async Task Events_are_forwarded()
    {
        Build();
        Assert.True(await _manager.ConnectAsync(SimulatedDevice.Candidate));
        var logs = new ConcurrentQueue<DeviceLogEntry>();
        var rumble = new ConcurrentQueue<float>();
        var written = new ConcurrentQueue<byte[]>();
        _manager.LogReceived += (_, e) => logs.Enqueue(e);
        _manager.RumbleChanged += (_, a) => rumble.Enqueue(a);
        _manager.AmiiboWritten += (_, d) => written.Enqueue(d);

        await _manager.Connection!.LoadAmiiboAsync(TestUtil.RawAmiibo(), true);
        Assert.True(_sim.SimulateGameWrite());
        Assert.True(await TestUtil.WaitUntilAsync(() => _manager.Status?.BluetoothState == BluetoothState.Connected));
        _manager.SendInput(new ControllerInput(SwitchButton.ZR, default, default));
        Assert.True(await TestUtil.WaitUntilAsync(() => !written.IsEmpty && rumble.Any(a => a > 0) && !logs.IsEmpty));
    }
}
