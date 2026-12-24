using System.Collections.Concurrent;
using System.Diagnostics;
using JoyConEsp.Companion.Core.Connection;
using JoyConEsp.Companion.Core.Protocol;
using JoyConEsp.Companion.Core.Simulation;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Core.Tests.Connection;

public sealed class DongleConnectionTests : IAsyncLifetime
{
    private SimulatedDongle _sim = null!;

    public Task InitializeAsync()
    {
        _sim = new SimulatedDongle(TestUtil.FastSim());
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _sim.DisposeAsync();

    private Task<DongleConnection> ConnectAsync(DongleConnectionOptions? options = null) =>
        DongleConnection.ConnectAsync(_sim.CreateHostTransport(), null, options, CancellationToken.None);

    [Fact]
    public async Task Handshake_reports_device_info_and_status()
    {
        await using DongleConnection conn = await ConnectAsync();
        Assert.True(conn.IsOpen);
        Assert.Equal(SimulatedDevice.PortName, conn.PortName);
        Assert.Equal("02:4A:43:45:53:50", conn.Info.BluetoothAddress);
        Assert.Equal(1, conn.Info.ProtocolVersion);
        Assert.Equal((DeviceCapabilities)0xFF, conn.Info.Capabilities);
        Assert.Equal("02:4A:43:45:53:4E", conn.Info.ChipId);
        Assert.Equal(ControllerType.Pro, conn.Info.ControllerType);
        Assert.Equal(500, conn.Info.InputTimeoutMs);
        Assert.NotNull(conn.LastStatus);
        Assert.True(_sim.IsCompanionMode);
    }

    [Fact]
    public async Task Get_status_and_periodic_status_events()
    {
        await using DongleConnection conn = await ConnectAsync();
        var statuses = new ConcurrentQueue<DeviceStatus>();
        conn.StatusChanged += (_, s) => statuses.Enqueue(s);
        DeviceStatus s = await conn.GetStatusAsync();
        Assert.Equal(ControllerType.Pro, s.ControllerType);
        Assert.True(await TestUtil.WaitUntilAsync(() => statuses.Any(x => x.BluetoothState == BluetoothState.Connected)));
        DeviceStatus connected = statuses.Last();
        Assert.Equal(1, connected.PlayerNumber);
        Assert.Equal(0x30, connected.InputMode);
        Assert.True(connected.Has(DeviceStatusFlags.Paired));
    }

    [Fact]
    public async Task Licence_is_stored_on_the_board_and_erased()
    {
        await using DongleConnection conn = await ConnectAsync();
        Assert.Empty(await conn.GetLicenceAsync());

        byte[] lic = System.Text.Encoding.UTF8.GetBytes("{\"licence\":\"x\"}");
        await conn.SetLicenceAsync(lic);
        Assert.Equal(lic, await conn.GetLicenceAsync());

        await conn.SetLicenceAsync([]);
        Assert.Empty(await conn.GetLicenceAsync());
    }

    [Fact]
    public async Task Licence_larger_than_1024_bytes_is_refused_before_sending()
    {
        await using DongleConnection conn = await ConnectAsync();
        await Assert.ThrowsAnyAsync<ArgumentException>(() => conn.SetLicenceAsync(new byte[ProtocolConstants.LicenceMaxSize + 1]));
    }

    [Fact]
    public async Task Old_firmware_has_no_chip_id_and_refuses_licences()
    {
        await _sim.DisposeAsync();
        _sim = new SimulatedDongle(TestUtil.FastSim(o => o with { ChipId = null }));
        await using DongleConnection conn = await ConnectAsync();
        Assert.Null(conn.Info.ChipId);
        Assert.False(conn.Info.Capabilities.HasFlag(DeviceCapabilities.Licence));
        await Assert.ThrowsAsync<DeviceException>(() => conn.GetLicenceAsync());
    }

    [Fact]
    public async Task Amiibo_round_trip()
    {
        await using DongleConnection conn = await ConnectAsync();
        Assert.Null(await conn.ReadAmiiboAsync());

        var ex = await Assert.ThrowsAsync<DeviceException>(() => conn.SetAmiiboOnReaderAsync(true));
        Assert.Equal(DeviceErrorKind.Rejected, ex.Kind);
        Assert.Equal((byte)AckStatus.NotFound, ex.AckStatus);

        byte[] dump = TestUtil.RawAmiibo(seed: 9);
        await conn.LoadAmiiboAsync(dump, placeOnReader: false);
        Assert.False(_sim.AmiiboOnReader);
        await conn.SetAmiiboOnReaderAsync(true);
        Assert.True(_sim.AmiiboOnReader);
        Assert.Equal(dump, await conn.ReadAmiiboAsync());

        await conn.ClearAmiiboAsync();
        Assert.Null(await conn.ReadAmiiboAsync());
    }

    [Fact]
    public async Task Decrypted_amiibo_is_rejected_by_the_board()
    {
        await using DongleConnection conn = await ConnectAsync();
        var ex = await Assert.ThrowsAsync<DeviceException>(() => conn.LoadAmiiboAsync(TestUtil.DecryptedAmiibo(), true));
        Assert.Equal(DeviceErrorKind.Rejected, ex.Kind);
        Assert.Equal((byte)AckStatus.BadArgument, ex.AckStatus);
        Assert.Contains("encrypted", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wrong_size_amiibo_is_rejected_before_sending()
    {
        await using DongleConnection conn = await ConnectAsync();
        var ex = await Assert.ThrowsAsync<DeviceException>(() => conn.LoadAmiiboAsync(new byte[100], true));
        Assert.Equal(DeviceErrorKind.Rejected, ex.Kind);
        Assert.False(_sim.CommandCounts.ContainsKey(MessageType.AmiiboLoad));
    }

    [Fact]
    public async Task Amiibo_written_event()
    {
        await using DongleConnection conn = await ConnectAsync();
        await conn.LoadAmiiboAsync(TestUtil.RawAmiibo(), true);
        var written = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.AmiiboWritten += (_, d) => written.TrySetResult(d);
        Assert.True(_sim.SimulateGameWrite());
        byte[] data = await written.Task.WaitAsync(TestUtil.Generous);
        Assert.Equal(540, data.Length);
        Assert.Equal(_sim.AmiiboData, data);
    }

    [Fact]
    public async Task Colors_and_wifi()
    {
        await using DongleConnection conn = await ConnectAsync();
        Assert.Equal(ControllerColors.Default, await conn.GetColorsAsync());
        var colors = new ControllerColors(true, 0x112233, 0x445566, 0x778899, 0xAABBCC);
        await conn.SetColorsAsync(colors);
        Assert.Equal(colors, await conn.GetColorsAsync());
        await conn.SetWifiEnabledAsync(true);
        Assert.True(_sim.WifiEnabled);
        await conn.StartPairingAsync();
        await conn.ClearInputAsync();
    }

    [Fact]
    public async Task Ping_returns_uptime()
    {
        await using DongleConnection conn = await ConnectAsync();
        TimeSpan uptime = await conn.PingAsync();
        Assert.True(uptime > TimeSpan.Zero);
    }

    [Fact]
    public async Task Disconnect_stays_off_until_connect()
    {
        await using DongleConnection conn = await ConnectAsync();
        Assert.True(await TestUtil.WaitUntilAsync(() => conn.LastStatus?.BluetoothState == BluetoothState.Connected));

        await conn.SetLinkEnabledAsync(false);
        Assert.True(await TestUtil.WaitUntilAsync(() => conn.LastStatus?.BluetoothState == BluetoothState.Off));

        await conn.SetLinkEnabledAsync(true);
        Assert.True(await TestUtil.WaitUntilAsync(() => conn.LastStatus?.BluetoothState == BluetoothState.Connected));
    }

    [Fact]
    public async Task Rumble_while_holding_zr()
    {
        await using DongleConnection conn = await ConnectAsync();
        var rumble = new ConcurrentQueue<float>();
        conn.RumbleChanged += (_, a) => rumble.Enqueue(a);
        Assert.True(await TestUtil.WaitUntilAsync(() => conn.LastStatus?.BluetoothState == BluetoothState.Connected));

        conn.SendInput(new ControllerInput(SwitchButton.ZR, default, default));
        Assert.True(await TestUtil.WaitUntilAsync(() => rumble.Any(a => a > 0.5f)));
        conn.SendInput(ControllerInput.Neutral);
        Assert.True(await TestUtil.WaitUntilAsync(() => rumble.LastOrDefault() == 0f));
    }

    [Fact]
    public async Task Commands_survive_dropped_frames()
    {
        await using DongleConnection conn = await ConnectAsync();
        _sim.Faults.DropEveryNthResponse = 2;
        for (int i = 0; i < 10; i++)
        {
            await conn.GetColorsAsync();
        }

        await conn.LoadAmiiboAsync(TestUtil.RawAmiibo(), true);
        Assert.Equal(TestUtil.RawAmiibo(), await conn.ReadAmiiboAsync());
        Assert.True(conn.Retries >= 5);
        Assert.True(conn.IsOpen);
    }

    [Fact]
    public async Task Connection_survives_random_frame_loss()
    {
        await using DongleConnection conn = await ConnectAsync();
        _sim.Faults.DropEveryNthOutgoing = 4;
        for (int i = 0; i < 5; i++)
        {
            await conn.GetStatusAsync();
        }

        Assert.True(conn.IsOpen);
    }

    [Fact]
    public async Task Commands_survive_corrupt_frames_and_injected_text()
    {
        await using DongleConnection conn = await ConnectAsync();
        var raw = new ConcurrentQueue<string>();
        conn.LogReceived += (_, e) =>
        {
            if (e.Level == DeviceLogLevel.Raw)
            {
                raw.Enqueue(e.Text);
            }
        };

        _sim.Faults.CorruptCrcEveryNthOutgoing = 3;
        _sim.Faults.InjectTextEveryNth = 2;
        _sim.Faults.InjectedText = "E (42) BT_HCI: raw print";
        for (int i = 0; i < 8; i++)
        {
            await conn.GetStatusAsync();
        }

        Assert.True(conn.BadFrames > 0);
        Assert.True(await TestUtil.WaitUntilAsync(() => raw.Any(t => t.Contains("BT_HCI: raw print", StringComparison.Ordinal))));
    }

    [Fact]
    public async Task Log_frames_become_log_entries()
    {
        await using DongleConnection conn = await ConnectAsync();
        var logs = new ConcurrentQueue<DeviceLogEntry>();
        conn.LogReceived += (_, e) => logs.Enqueue(e);
        Assert.True(await TestUtil.WaitUntilAsync(() => logs.Any(l => l.Level is DeviceLogLevel.Info or DeviceLogLevel.Debug)));
        Assert.Contains(logs, l => l.Text.Contains("(", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Silent_board_times_out_and_closes()
    {
        var options = DongleConnectionOptions.Default with { ReceiveTimeout = TimeSpan.FromMilliseconds(700) };
        await using DongleConnection conn = await ConnectAsync(options);
        var closed = new TaskCompletionSource<DeviceError?>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.Closed += (_, e) => closed.TrySetResult(e);
        _sim.Faults.Silent = true;
        DeviceError? error = await closed.Task.WaitAsync(TestUtil.Generous);
        Assert.Equal(DeviceErrorKind.Timeout, error?.Kind);
        Assert.Equal(ConnectionCloseReason.Timeout, conn.CloseReason);
        Assert.False(conn.IsOpen);
        await Assert.ThrowsAsync<DeviceException>(() => conn.GetStatusAsync());
    }

    [Fact]
    public async Task Command_times_out_after_three_attempts()
    {
        await using DongleConnection conn = await ConnectAsync();
        _sim.Faults.DropEveryNthIncoming = 1; // board ignores everything but the port stays open
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<DeviceException>(() => conn.GetColorsAsync());
        Assert.Equal(DeviceErrorKind.Timeout, ex.Kind);
        Assert.InRange(sw.ElapsedMilliseconds, 850, 3000);
        Assert.Equal(2, conn.Retries);
    }

    [Fact]
    public async Task Dispose_sends_bye_and_raises_closed_once()
    {
        DongleConnection conn = await ConnectAsync();
        int closedCount = 0;
        DeviceError? closedError = new(DeviceErrorKind.Unknown, "not raised");
        conn.Closed += (_, e) =>
        {
            Interlocked.Increment(ref closedCount);
            closedError = e;
        };

        await conn.DisposeAsync();
        await conn.DisposeAsync();
        Assert.True(await TestUtil.WaitUntilAsync(() => Volatile.Read(ref closedCount) == 1));
        await Task.Delay(100);
        Assert.Equal(1, closedCount);
        Assert.Null(closedError);
        Assert.Equal(1, _sim.ByesReceived);
        Assert.Equal(ConnectionCloseReason.Disposed, conn.CloseReason);
        Assert.True(await TestUtil.WaitUntilAsync(() => !_sim.IsAttached));
    }

    [Fact]
    public async Task Input_is_coalesced_to_at_most_one_frame_per_8ms()
    {
        await using DongleConnection conn = await ConnectAsync();
        long sentBefore = conn.InputReportsSent; // only count frames sent inside the timed window
        var sw = Stopwatch.StartNew();
        int calls = 0;
        while (sw.ElapsedMilliseconds < 300)
        {
            float x = (calls % 200) / 200f;
            conn.SendInput(new ControllerInput(SwitchButton.A, new StickVector(x, 0), default));
            calls++;
            if (calls % 50 == 0)
            {
                await Task.Yield();
            }
        }

        // Count first, then read the clock, so a frame sent in between can't exceed the bound.
        long sent = conn.InputReportsSent - sentBefore;
        long elapsed = sw.ElapsedMilliseconds;
        Assert.True(calls > 1000, $"only {calls} calls");
        Assert.InRange(sent, 5, (elapsed / 8) + 3);

        // The last state is what the board ends up with.
        conn.SendInput(new ControllerInput(SwitchButton.B, new StickVector(-1, 1), default));
        Assert.True(await TestUtil.WaitUntilAsync(() => _sim.LastInput.Buttons == (uint)SwitchButton.B && _sim.LastInput.LeftX == -32767));
    }

    [Fact]
    public async Task Held_input_repeats_every_100ms_and_release_sends_one_neutral()
    {
        await using DongleConnection conn = await ConnectAsync();
        conn.SendInput(new ControllerInput(SwitchButton.A, default, default));
        await Task.Delay(560);
        int whileHeld = _sim.InputReportsReceived;
        Assert.InRange(whileHeld, 4, 9);

        conn.SendInput(ControllerInput.Neutral);
        conn.SendInput(ControllerInput.Neutral);
        Assert.True(await TestUtil.WaitUntilAsync(() => _sim.NeutralInputReportsReceived == 1));
        int afterRelease = _sim.InputReportsReceived;

        await Task.Delay(400);
        conn.SendInput(ControllerInput.Neutral);
        await Task.Delay(100);
        Assert.Equal(1, _sim.NeutralInputReportsReceived);
        Assert.Equal(afterRelease, _sim.InputReportsReceived);
    }

    [Fact]
    public async Task Neutral_before_any_input_sends_nothing()
    {
        await using DongleConnection conn = await ConnectAsync();
        conn.SendInput(ControllerInput.Neutral);
        await Task.Delay(150);
        Assert.Equal(0, _sim.InputReportsReceived);
    }

    [Fact]
    public async Task Motion_input_reaches_the_board()
    {
        await using DongleConnection conn = await ConnectAsync();
        conn.SendInput(new ControllerInput(SwitchButton.None, default, default, new MotionVector(10, 0, 0), new MotionVector(0, 0, 1)));
        Assert.True(await TestUtil.WaitUntilAsync(() => _sim.LastInput.Gyro == new RawMotion(100, 0, 0) && _sim.LastInput.Accel == new RawMotion(0, 0, 1000)));
    }

    [Fact]
    public async Task Protocol_mismatch_keeps_device_info()
    {
        await using var sim = new SimulatedDongle(TestUtil.FastSim(o => o with { ProtocolVersion = 2, FirmwareVersion = "2.0.0" }));
        var ex = await Assert.ThrowsAsync<ProtocolMismatchException>(() =>
            DongleConnection.ConnectAsync(sim.CreateHostTransport(), null, CancellationToken.None));
        Assert.Equal(DeviceErrorKind.ProtocolMismatch, ex.Kind);
        Assert.Equal(2, ex.DeviceProtocolVersion);
        Assert.True(ex.FirmwareIsNewer);
        Assert.Equal("2.0.0", ex.Info?.FirmwareVersion);
        Assert.Contains("Update the app", ex.Message, StringComparison.Ordinal);
        Assert.False(sim.IsCompanionMode);
        Assert.True(await TestUtil.WaitUntilAsync(() => !sim.IsAttached));
    }

    [Fact]
    public async Task No_firmware_times_out_the_handshake()
    {
        await using var sim = new SimulatedDongle(TestUtil.FastSim(o => o with { Firmware = SimulatedFirmware.Legacy }));
        var options = DongleConnectionOptions.Default with { HandshakeTimeout = TimeSpan.FromSeconds(1) };
        var ex = await Assert.ThrowsAsync<DeviceException>(() =>
            DongleConnection.ConnectAsync(sim.CreateHostTransport(), null, options, CancellationToken.None));
        Assert.Equal(DeviceErrorKind.Timeout, ex.Kind);
        Assert.True(await TestUtil.WaitUntilAsync(() => !sim.IsAttached));
    }

    [Fact]
    public async Task Busy_port_is_reported()
    {
        await using DongleConnection first = await ConnectAsync();
        var ex = await Assert.ThrowsAsync<DeviceException>(() => ConnectAsync());
        Assert.Equal(DeviceErrorKind.PortBusy, ex.Kind);
    }

    [Fact]
    public async Task Set_type_reboots_and_closes_with_reason()
    {
        await using DongleConnection conn = await ConnectAsync();
        var closed = new TaskCompletionSource<DeviceError?>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.Closed += (_, e) => closed.TrySetResult(e);
        await conn.SetControllerTypeAsync(ControllerType.LeftJoyCon);
        await closed.Task.WaitAsync(TestUtil.Generous);
        Assert.Equal(ConnectionCloseReason.Rebooting, conn.CloseReason);
        Assert.Equal(ControllerType.LeftJoyCon, _sim.ControllerType);
        Assert.True(await TestUtil.WaitUntilAsync(() => _sim.RebootCount >= 1));

        // After the reboot the board answers HELLO again with the new type.
        await Task.Delay(300);
        await using DongleConnection again = await ConnectAsync();
        Assert.Equal(ControllerType.LeftJoyCon, again.Info.ControllerType);
    }

    [Fact]
    public async Task Unexpected_reset_is_detected_from_boot_messages()
    {
        await using DongleConnection conn = await ConnectAsync();
        var closed = new TaskCompletionSource<DeviceError?>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.Closed += (_, e) => closed.TrySetResult(e);
        _sim.PressReset();
        await closed.Task.WaitAsync(TestUtil.Generous);
        Assert.Equal(ConnectionCloseReason.BoardRestarted, conn.CloseReason);
    }

    [Fact]
    public async Task Unplug_closes_with_port_lost()
    {
        await using DongleConnection conn = await ConnectAsync();
        var closed = new TaskCompletionSource<DeviceError?>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.Closed += (_, e) => closed.TrySetResult(e);
        _sim.Unplug();
        DeviceError? error = await closed.Task.WaitAsync(TestUtil.Generous);
        Assert.Equal(DeviceErrorKind.Disconnected, error?.Kind);
        Assert.Equal(ConnectionCloseReason.PortLost, conn.CloseReason);
    }

    [Fact]
    public async Task Event_handlers_run_in_order_and_may_block_without_stalling_reads()
    {
        await using DongleConnection conn = await ConnectAsync();
        var gate = new ManualResetEventSlim(false);
        int statusEvents = 0;
        conn.StatusChanged += (_, _) =>
        {
            Interlocked.Increment(ref statusEvents);
            gate.Wait(TimeSpan.FromSeconds(2));
        };

        // A handler blocks; commands still complete because the reader isn't blocked.
        await conn.GetColorsAsync();
        await conn.GetStatusAsync();
        gate.Set();
        Assert.True(await TestUtil.WaitUntilAsync(() => statusEvents >= 1));
    }

    [Fact]
    public void Boot_banner_detection()
    {
        Assert.True(DongleConnection.IsBootBanner("rst:0xc (SW_CPU_RESET),boot:0x13"));
        Assert.True(DongleConnection.IsBootBanner("JoyConESP console ready, type 'help'"));
        Assert.False(DongleConnection.IsBootBanner("I (5) bt_hid: first"));
    }
}
