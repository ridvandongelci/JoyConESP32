using JoyConEsp.Companion.Core.Discovery;
using JoyConEsp.Companion.Core.Simulation;
using JoyConEsp.Companion.Core.Transport;
using JoyConEsp.Companion.Device;

namespace JoyConEsp.Companion.Core.Tests.Discovery;

public class UsbIdsTests
{
    [Fact]
    public void Parses_ch9102_with_serial()
    {
        UsbDeviceId id = UsbIds.Parse(@"USB\VID_1A86&PID_55D4\5434012345")!.Value;
        Assert.Equal(0x1A86, id.VendorId);
        Assert.Equal(0x55D4, id.ProductId);
        Assert.Null(id.Interface);
        Assert.Equal("5434012345", id.SerialNumber);
        Assert.Equal(UsbBridgeKind.Ch9102, UsbIds.Classify(id.VendorId, id.ProductId));
    }

    [Fact]
    public void Generated_instance_id_is_not_a_serial()
    {
        UsbDeviceId id = UsbIds.Parse(@"USB\VID_1A86&PID_7523\5&2B6C1A3&0&2")!.Value;
        Assert.Null(id.SerialNumber);
        Assert.Equal(UsbBridgeKind.Ch340, UsbIds.Classify(id.VendorId, id.ProductId));
    }

    [Fact]
    public void Parses_composite_interface()
    {
        UsbDeviceId id = UsbIds.Parse(@"USB\VID_303A&PID_1001&MI_00\6&1234ABCD&0&0000")!.Value;
        Assert.Equal(0, id.Interface);
        Assert.Null(id.SerialNumber);
        Assert.Equal(UsbBridgeKind.EspressifUsbJtag, UsbIds.Classify(id.VendorId, id.ProductId));
    }

    [Fact]
    public void Parses_ftdi_bus_id()
    {
        UsbDeviceId id = UsbIds.Parse(@"FTDIBUS\VID_0403+PID_6001+A50285BIA\0000")!.Value;
        Assert.Equal(0x0403, id.VendorId);
        Assert.Equal(0x6001, id.ProductId);
        Assert.Equal("A50285BI", id.SerialNumber);
        Assert.Equal(UsbBridgeKind.Ftdi, UsbIds.Classify(id.VendorId, id.ProductId));
    }

    [Theory]
    [InlineData(0x1A86, 0x55D3, UsbBridgeKind.Ch9102)]
    [InlineData(0x1A86, 0x55D5, UsbBridgeKind.Ch9102)]
    [InlineData(0x1A86, 0x55D8, UsbBridgeKind.Ch9102)]
    [InlineData(0x1A86, 0x5523, UsbBridgeKind.Ch340)]
    [InlineData(0x10C4, 0xEA60, UsbBridgeKind.Cp210x)]
    [InlineData(0x10C4, 0xEA71, UsbBridgeKind.Cp210x)]
    [InlineData(0x0403, 0x6015, UsbBridgeKind.Ftdi)]
    [InlineData(0x2341, 0x0043, UsbBridgeKind.Unknown)]
    public void Classifies_bridges(int vid, int pid, UsbBridgeKind expected)
    {
        Assert.Equal(expected, UsbIds.Classify((ushort)vid, (ushort)pid));
    }

    [Fact]
    public void Non_usb_ids_return_null()
    {
        Assert.Null(UsbIds.Parse(@"ACPI\PNP0501\1"));
        Assert.Null(UsbIds.Parse(null));
    }

    [Theory]
    [InlineData("USB-Enhanced-SERIAL CH9102 (COM4)", "COM4")]
    [InlineData("Silicon Labs CP210x USB to UART Bridge (com12)", "COM12")]
    [InlineData("USB Serial Device", null)]
    public void Port_name_from_friendly_name(string friendly, string? expected)
    {
        Assert.Equal(expected, UsbIds.PortNameFromFriendlyName(friendly));
    }

    [Fact]
    public void Sort_puts_known_bridges_first_then_by_number()
    {
        var list = WmiSerialPortEnumerator.Sort(
        [
            new SerialDeviceCandidate { PortName = "COM1", FriendlyName = "Communications Port (COM1)" },
            new SerialDeviceCandidate { PortName = "COM10", FriendlyName = "CH340 (COM10)", Bridge = UsbBridgeKind.Ch340 },
            new SerialDeviceCandidate { PortName = "", FriendlyName = "USB Serial", Bridge = UsbBridgeKind.Ch9102, DriverErrorCode = 28 },
            new SerialDeviceCandidate { PortName = "COM4", FriendlyName = "CH9102 (COM4)", Bridge = UsbBridgeKind.Ch9102 },
            new SerialDeviceCandidate { PortName = "COM3", FriendlyName = "Bluetooth (COM3)" },
        ]);
        Assert.Equal(["COM4", "COM10", "", "COM1", "COM3"], list.Select(c => c.PortName));
    }
}

public sealed class DeviceDiscoveryTests : IAsyncLifetime
{
    private readonly SimulatedDongle _sim = new(TestUtil.FastSim());

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _sim.DisposeAsync();

    private DeviceDiscovery Create(FakeEnumerator e, bool includeSim = false, FakeFlasher? flasher = null, SimulatedDongle? sim = null)
    {
        var factory = new SerialTransportFactory(sim ?? _sim);
        var prober = new DeviceProber(factory, () => flasher, helloWindow: TimeSpan.FromMilliseconds(600), textWindow: TimeSpan.FromMilliseconds(500));
        return new DeviceDiscovery(e, prober, new CoreOptions { IncludeSimulatedDevice = includeSim, DevicePollInterval = TimeSpan.FromHours(1) }, sim ?? _sim);
    }

    [Fact]
    public void Simulated_device_listed_only_when_enabled()
    {
        var e = new FakeEnumerator { Devices = [new SerialDeviceCandidate { PortName = "COM4", FriendlyName = "CH9102 (COM4)", Bridge = UsbBridgeKind.Ch9102 }] };
        using DeviceDiscovery d = Create(e);
        Assert.Equal(["COM4"], d.GetDevices().Select(x => x.PortName));
        d.IncludeSimulatedDevice = true;
        Assert.Equal(["COM4", SimulatedDevice.PortName], d.GetDevices().Select(x => x.PortName));
        _sim.Unplug();
        Assert.Equal(["COM4"], d.GetDevices().Select(x => x.PortName));
        _sim.PlugIn();
    }

    [Fact]
    public async Task Devices_changed_only_on_actual_change()
    {
        var e = new FakeEnumerator { Devices = [new SerialDeviceCandidate { PortName = "COM4", FriendlyName = "a", InstanceId = "X" }] };
        using DeviceDiscovery d = Create(e);
        int raised = 0;
        d.DevicesChanged += (_, _) => Interlocked.Increment(ref raised);
        d.GetDevices();
        d.CheckForChanges();
        d.CheckForChanges();
        await Task.Delay(100);
        Assert.Equal(0, raised);

        e.Devices = [.. e.Devices, new SerialDeviceCandidate { PortName = "COM7", FriendlyName = "b", InstanceId = "Y" }];
        d.CheckForChanges();
        Assert.True(await TestUtil.WaitUntilAsync(() => raised == 1));
        d.CheckForChanges();
        await Task.Delay(100);
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task Probe_finds_current_firmware()
    {
        using DeviceDiscovery d = Create(new FakeEnumerator());
        DeviceProbeResult r = await d.ProbeAsync(SimulatedDevice.Candidate, allowBootloader: false, CancellationToken.None);
        Assert.Equal(ProbeOutcome.JoyConEsp, r.Outcome);
        Assert.Equal("02:4A:43:45:53:50", r.Info?.BluetoothAddress);
        Assert.Null(r.Error);
        Assert.Contains("found", r.Message, StringComparison.Ordinal);
        Assert.True(await TestUtil.WaitUntilAsync(() => !_sim.IsCompanionMode && !_sim.IsAttached));
    }

    [Fact]
    public async Task Probe_detects_legacy_firmware_from_help_text()
    {
        await using var legacy = new SimulatedDongle(TestUtil.FastSim(o => o with { Firmware = SimulatedFirmware.Legacy }));
        using DeviceDiscovery d = Create(new FakeEnumerator(), sim: legacy);
        DeviceProbeResult r = await d.ProbeAsync(SimulatedDevice.Candidate, allowBootloader: true, CancellationToken.None);
        Assert.Equal(ProbeOutcome.LegacyJoyConEsp, r.Outcome);
    }

    [Fact]
    public async Task Probe_of_silent_board_without_bootloader_is_no_response()
    {
        await using var silent = new SimulatedDongle(TestUtil.FastSim(o => o with { Firmware = SimulatedFirmware.Silent }));
        var flasher = new FakeFlasher { Detect = _ => throw new InvalidOperationException("must not be called") };
        using DeviceDiscovery d = Create(new FakeEnumerator(), flasher: flasher, sim: silent);
        DeviceProbeResult r = await d.ProbeAsync(SimulatedDevice.Candidate, allowBootloader: false, CancellationToken.None);
        Assert.Equal(ProbeOutcome.NoResponse, r.Outcome);
        Assert.Equal(0, flasher.DetectCalls);
    }

    [Theory]
    [InlineData(ChipFamily.Esp32, ProbeOutcome.CompatibleEsp32)]
    [InlineData(ChipFamily.Esp32S3, ProbeOutcome.IncompatibleChip)]
    [InlineData(ChipFamily.Esp32C3, ProbeOutcome.IncompatibleChip)]
    public async Task Probe_uses_the_bootloader_when_allowed(ChipFamily family, ProbeOutcome expected)
    {
        await using var silent = new SimulatedDongle(TestUtil.FastSim(o => o with { Firmware = SimulatedFirmware.Silent }));
        var flasher = new FakeFlasher { Detect = _ => new ChipInfo { Family = family, Description = family.ToString() } };
        using DeviceDiscovery d = Create(new FakeEnumerator(), flasher: flasher, sim: silent);
        DeviceProbeResult r = await d.ProbeAsync(SimulatedDevice.Candidate, allowBootloader: true, CancellationToken.None);
        Assert.Equal(expected, r.Outcome);
        Assert.Equal(1, flasher.DetectCalls);
        Assert.NotNull(r.Chip);
        if (expected == ProbeOutcome.IncompatibleChip)
        {
            Assert.Contains("Bluetooth Classic", r.Message, StringComparison.Ordinal);
            Assert.Contains("ESP32-", r.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Probe_bootloader_no_sync_suggests_boot_button()
    {
        await using var silent = new SimulatedDongle(TestUtil.FastSim(o => o with { Firmware = SimulatedFirmware.Silent }));
        var flasher = new FakeFlasher { Detect = _ => throw new DeviceException(DeviceErrorKind.BootloaderNoSync, "no sync") };
        using DeviceDiscovery d = Create(new FakeEnumerator(), flasher: flasher, sim: silent);
        DeviceProbeResult r = await d.ProbeAsync(SimulatedDevice.Candidate, allowBootloader: true, CancellationToken.None);
        Assert.Equal(ProbeOutcome.NoResponse, r.Outcome);
        Assert.Contains("BOOT", r.Message, StringComparison.Ordinal);
        Assert.Equal(DeviceErrorKind.BootloaderNoSync, r.Error?.Kind);
    }

    [Fact]
    public async Task Probe_of_driverless_device_explains_the_driver()
    {
        using DeviceDiscovery d = Create(new FakeEnumerator());
        var candidate = new SerialDeviceCandidate { PortName = "", FriendlyName = "USB Serial", Bridge = UsbBridgeKind.Ch340, DriverErrorCode = 28 };
        DeviceProbeResult r = await d.ProbeAsync(candidate, allowBootloader: true, CancellationToken.None);
        Assert.Equal(ProbeOutcome.PortError, r.Outcome);
        Assert.Equal(DeviceErrorKind.DriverProblem, r.Error?.Kind);
        Assert.Contains("CH34x", r.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Probe_of_busy_port_is_port_error()
    {
        await using ISerialTransport holder = _sim.CreateHostTransport();
        await holder.OpenAsync(CancellationToken.None);
        using DeviceDiscovery d = Create(new FakeEnumerator());
        DeviceProbeResult r = await d.ProbeAsync(SimulatedDevice.Candidate, allowBootloader: false, CancellationToken.None);
        Assert.Equal(ProbeOutcome.PortError, r.Outcome);
        Assert.Equal(DeviceErrorKind.PortBusy, r.Error?.Kind);
    }

    [Fact]
    public async Task Probe_reports_newer_protocol_as_app_update()
    {
        await using var newer = new SimulatedDongle(TestUtil.FastSim(o => o with { ProtocolVersion = 2 }));
        using DeviceDiscovery d = Create(new FakeEnumerator(), sim: newer);
        DeviceProbeResult r = await d.ProbeAsync(SimulatedDevice.Candidate, allowBootloader: false, CancellationToken.None);
        Assert.Equal(ProbeOutcome.JoyConEsp, r.Outcome);
        Assert.Equal(DeviceErrorKind.ProtocolMismatch, r.Error?.Kind);
        Assert.Contains("Update the app", r.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Serial_port_open_errors_are_friendly()
    {
        DeviceException busy = SerialPortTransport.MapOpenException("COM4", new UnauthorizedAccessException());
        Assert.Equal(DeviceErrorKind.PortBusy, busy.Kind);
        Assert.Equal("COM4 is in use by another program (close Arduino IDE / serial monitors).", busy.Message);
        Assert.Equal(DeviceErrorKind.PortNotFound, SerialPortTransport.MapOpenException("COM9", new FileNotFoundException()).Kind);
        Assert.Equal(DeviceErrorKind.PortNotFound, SerialPortTransport.MapOpenException("COM9", new IOException()).Kind);
    }

    [Fact]
    public void Chip_family_names()
    {
        Assert.Equal("ESP32-S3", DeviceProber.FamilyName(ChipFamily.Esp32S3));
        Assert.Equal("ESP32-C61", DeviceProber.FamilyName(ChipFamily.Esp32C61));
        Assert.Equal("ESP32", DeviceProber.FamilyName(ChipFamily.Esp32));
        Assert.Equal("ESP8266", DeviceProber.FamilyName(ChipFamily.Esp8266));
    }
}
