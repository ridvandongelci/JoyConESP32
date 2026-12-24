using JoyConEsp.Companion.Core.Protocol;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Core.Tests.Protocol;

public class PayloadTests
{
    private static DeviceInfo SampleInfo(byte proto = 1) => new()
    {
        ProtocolVersion = proto,
        FirmwareVersion = "1.2.3",
        BuildId = "0123456789abcdef",
        IdfVersion = "v5.5.7",
        BluetoothAddress = "24:0A:C4:01:02:03",
        ControllerType = ControllerType.RightJoyCon,
        Capabilities = (DeviceCapabilities)0x3F,
        MaxPayload = 1200,
        InputTimeoutMs = 500,
    };

    private static DeviceStatus SampleStatus() => new()
    {
        BluetoothState = BluetoothState.Connected,
        ControllerType = ControllerType.Pro,
        PlayerLights = 0x01,
        InputMode = 0x30,
        Flags = DeviceStatusFlags.Paired | DeviceStatusFlags.AmiiboLoaded | DeviceStatusFlags.HostInputActive,
        HostAddress = "98:B6:E9:12:34:56",
        Uptime = TimeSpan.FromMilliseconds(123456),
        ReportsSent = 1000,
        ReportsFailed = 3,
        FreeHeap = 100000,
        Rumble = 1f,
    };

    [Fact]
    public void Hello_round_trip()
    {
        byte[] p = Payloads.EncodeHello();
        Assert.Equal(TestUtil.Hex("01 00000000"), p);
        Assert.Equal(new HelloMessage(1, 0), Payloads.DecodeHello(p));
    }

    [Fact]
    public void HelloResp_round_trip_and_layout()
    {
        DeviceInfo info = SampleInfo();
        byte[] p = Payloads.EncodeHelloResponse(info);
        Assert.Equal(1, p[0]);
        Assert.Equal(5, p[1]); // "1.2.3"
        Assert.Equal(1 + 6 + 17 + 7 + 6 + 1 + 4 + 2 + 2, p.Length);
        Assert.Equal(info, Payloads.DecodeHelloResponse(p));
    }

    [Fact]
    public void HelloResp_ignores_extra_trailing_bytes()
    {
        byte[] p = [.. Payloads.EncodeHelloResponse(SampleInfo()), 0xAA, 0xBB, 0xCC];
        Assert.Equal(SampleInfo(), Payloads.DecodeHelloResponse(p));
    }

    [Fact]
    public void HelloResp_carries_the_chip_id_from_firmware_1_0_4()
    {
        DeviceInfo info = SampleInfo() with { ChipId = "24:0A:C4:AA:BB:CC" };
        byte[] p = Payloads.EncodeHelloResponse(info);
        Assert.Equal(Payloads.EncodeHelloResponse(SampleInfo()).Length + 6, p.Length);
        Assert.Equal([0x24, 0x0A, 0xC4, 0xAA, 0xBB, 0xCC], p[^6..]);
        Assert.Equal(info, Payloads.DecodeHelloResponse(p));
    }

    [Fact]
    public void HelloResp_zero_chip_id_means_unknown()
    {
        byte[] p = [.. Payloads.EncodeHelloResponse(SampleInfo()), 0, 0, 0, 0, 0, 0];
        Assert.Null(Payloads.DecodeHelloResponse(p).ChipId);
    }

    [Fact]
    public void HelloResp_too_short_throws()
    {
        byte[] p = Payloads.EncodeHelloResponse(SampleInfo());
        Assert.Throws<ProtocolException>(() => Payloads.DecodeHelloResponse(p.AsSpan(0, p.Length - 1)));
    }

    [Fact]
    public void Status_is_34_bytes_and_round_trips()
    {
        DeviceStatus s = SampleStatus();
        byte[] p = Payloads.EncodeStatus(s);
        Assert.Equal(34, p.Length);
        Assert.All(p[29..], b => Assert.Equal(0, b));
        DeviceStatus back = Payloads.DecodeStatus(p);
        Assert.Equal(s, back);
        Assert.Equal(1, back.PlayerNumber);
    }

    [Fact]
    public void Status_accepts_29_bytes_and_ignores_extra()
    {
        byte[] p = Payloads.EncodeStatus(SampleStatus());
        Assert.Equal(SampleStatus(), Payloads.DecodeStatus(p.AsSpan(0, 29)));
        Assert.Equal(SampleStatus(), Payloads.DecodeStatus([.. p, 1, 2, 3, 4]));
        Assert.Throws<ProtocolException>(() => Payloads.DecodeStatus(p.AsSpan(0, 28)));
    }

    [Theory]
    [InlineData(BluetoothState.Connected, 0x00, false)] // linked, but the Switch hasn't set the controller up
    [InlineData(BluetoothState.Connected, 0x01, true)]
    [InlineData(BluetoothState.Connected, 0xF0, true)]  // flashing on Change Grip/Order
    [InlineData(BluetoothState.Pairing, 0x01, false)]
    public void Status_is_set_up_once_the_Switch_sets_player_lights(BluetoothState state, byte lights, bool setUp)
    {
        DeviceStatus s = SampleStatus() with { BluetoothState = state, PlayerLights = lights };
        Assert.Equal(setUp, s.IsSetUp);
    }

    [Fact]
    public void Status_zero_host_address_is_null()
    {
        DeviceStatus s = SampleStatus() with { HostAddress = null };
        Assert.Null(Payloads.DecodeStatus(Payloads.EncodeStatus(s)).HostAddress);
    }

    [Theory]
    [InlineData(0f, 0)]
    [InlineData(1f, 32767)]
    [InlineData(-1f, -32767)]
    [InlineData(0.5f, 16384)]
    [InlineData(-0.5f, -16384)]
    [InlineData(2f, 32767)]
    [InlineData(-3f, -32767)]
    [InlineData(float.NaN, 0)]
    public void Stick_conversion(float value, short expected)
    {
        Assert.Equal(expected, InputReport.StickToWire(value));
    }

    [Fact]
    public void Input_without_motion_is_17_bytes()
    {
        var input = new ControllerInput(SwitchButton.A | SwitchButton.ZL, new StickVector(1, -1), new StickVector(0, 0.5f));
        InputReport r = InputReport.FromInput(input);
        byte[] p = Payloads.EncodeInput(r);
        Assert.Equal(17, p.Length);
        Assert.Equal(0, p[16]);
        Assert.Equal(TestUtil.Hex("08 00 80 00 FF7F 0180 0000 0040 00000000"), p[..16]);
        Assert.True(Payloads.TryDecodeInput(p, out InputReport back));
        Assert.Equal(r, back);
    }

    [Fact]
    public void Input_with_gyro_and_accel_is_29_bytes_gyro_first()
    {
        var input = new ControllerInput(SwitchButton.None, default, default, new MotionVector(12.34f, -1f, 0), new MotionVector(0, 0, 1f));
        InputReport r = InputReport.FromInput(input);
        Assert.Equal(new RawMotion(123, -10, 0), r.Gyro);
        Assert.Equal(new RawMotion(0, 0, 1000), r.Accel);
        byte[] p = Payloads.EncodeInput(r);
        Assert.Equal(29, p.Length);
        Assert.Equal(3, p[16]);
        Assert.Equal(TestUtil.Hex("7B00 F6FF 0000"), p[17..23]);
        Assert.Equal(TestUtil.Hex("0000 0000 E803"), p[23..29]);
        Assert.True(Payloads.TryDecodeInput(p, out InputReport back));
        Assert.Equal(r, back);
        Assert.False(r.IsNeutral);
    }

    [Fact]
    public void Input_with_gyro_only_is_23_bytes()
    {
        InputReport r = InputReport.FromInput(new ControllerInput(SwitchButton.None, default, default, new MotionVector(1, 2, 3)));
        byte[] p = Payloads.EncodeInput(r);
        Assert.Equal(23, p.Length);
        Assert.Equal(1, p[16]);
        Assert.True(Payloads.TryDecodeInput(p, out InputReport back));
        Assert.Equal(r, back);
    }

    [Fact]
    public void Input_with_wrong_length_for_flags_is_rejected()
    {
        byte[] p = Payloads.EncodeInput(new InputReport(1, 0, 0, 0, 0));
        p[16] = 1; // claims gyro but has none
        Assert.False(Payloads.TryDecodeInput(p, out _));
        Assert.False(Payloads.TryDecodeInput(p.AsSpan(0, 16), out _));
        Assert.False(Payloads.TryDecodeInput([.. Payloads.EncodeInput(new InputReport(1, 0, 0, 0, 0)), 0], out _));
    }

    [Fact]
    public void Reserved_button_bits_are_cleared()
    {
        InputReport r = InputReport.FromInput(new ControllerInput((SwitchButton)0xFFFFFFFF, default, default));
        Assert.Equal(ProtocolConstants.ValidButtonMask, r.Buttons);
    }

    [Fact]
    public void Neutral_input_is_neutral()
    {
        Assert.True(InputReport.FromInput(ControllerInput.Neutral).IsNeutral);
        Assert.True(InputReport.FromInput(new ControllerInput(SwitchButton.None, new StickVector(0.00001f, 0), default)).IsNeutral);
    }

    [Fact]
    public void Colors_round_trip()
    {
        var c = new ControllerColors(true, 0xFF0000, 0x00FF00, 0x0000FF, 0x123456);
        byte[] p = Payloads.EncodeColors(c);
        Assert.Equal(17, p.Length);
        Assert.Equal(TestUtil.Hex("01 0000FF00"), p[..5]);
        Assert.Equal(c, Payloads.DecodeColors(p));
        Assert.Equal(ControllerColors.Default, Payloads.DecodeColors(Payloads.EncodeColors(ControllerColors.Default)));
    }

    [Fact]
    public void Ack_round_trip()
    {
        byte[] p = Payloads.EncodeAck(MessageType.AmiiboLoad, AckStatus.BadArgument);
        Assert.Equal(TestUtil.Hex("20 02"), p);
        Assert.Equal(new AckMessage(MessageType.AmiiboLoad, AckStatus.BadArgument), Payloads.DecodeAck(p));
    }

    [Fact]
    public void Log_round_trip_and_truncation()
    {
        LogMessage m = Payloads.DecodeLog(Payloads.EncodeLog(DeviceLogLevel.Warning, "W (1234) bt_hid: connected to 98:B6"));
        Assert.Equal(DeviceLogLevel.Warning, m.Level);
        Assert.Equal("W (1234) bt_hid: connected to 98:B6", m.Text);
        Assert.Equal(257, Payloads.EncodeLog(DeviceLogLevel.Info, new string('x', 400)).Length);
        Assert.Equal(DeviceLogLevel.Info, Payloads.DecodeLog([9, (byte)'a']).Level);
    }

    [Fact]
    public void Small_payloads_round_trip()
    {
        Assert.Equal(1f, Payloads.DecodeRumble(Payloads.EncodeRumble(255)));
        Assert.Equal(0u, Payloads.DecodePong(Payloads.EncodePong(0)));
        Assert.Equal(0xDEADBEEF, Payloads.DecodePong(Payloads.EncodePong(0xDEADBEEF)));
        Assert.Equal(ControllerType.LeftJoyCon, Payloads.DecodeSetType(Payloads.EncodeSetType(ControllerType.LeftJoyCon)));
        Assert.True(Payloads.DecodeBool(Payloads.EncodeBool(true)));
        Assert.False(Payloads.DecodeBool(Payloads.EncodeBool(false)));
        Assert.Equal(128, Payloads.RumbleToWire(0.5f));
    }

    [Fact]
    public void Amiibo_load_round_trip()
    {
        byte[] data = TestUtil.RawAmiibo();
        byte[] p = Payloads.EncodeAmiiboLoad(data, placeOnReader: true);
        Assert.Equal(541, p.Length);
        (bool place, byte[] back) = Payloads.DecodeAmiiboLoad(p);
        Assert.True(place);
        Assert.Equal(data, back);
        Assert.Throws<ProtocolException>(() => Payloads.DecodeAmiiboImage(new byte[100]));
    }

    [Fact]
    public void Address_formatting()
    {
        Assert.Equal("AA:BB:0C:DD:EE:01", Payloads.FormatAddress([0xAA, 0xBB, 0x0C, 0xDD, 0xEE, 0x01]));
        Assert.Equal(TestUtil.Hex("AABB0CDDEE01"), Payloads.ParseAddress("aa-bb-0c-dd-ee-01"));
        Assert.True(Payloads.AddressEquals("aa:bb:0c:dd:ee:01", "AABB0CDDEE01"));
        Assert.False(Payloads.AddressEquals(null, "AABB0CDDEE01"));
    }

    [Fact]
    public void Ack_messages_are_friendly()
    {
        Assert.Contains("encrypted", AckMessages.Describe(MessageType.AmiiboLoad, AckStatus.BadArgument), StringComparison.Ordinal);
        Assert.Contains("Load one first", AckMessages.Describe(MessageType.AmiiboPresent, AckStatus.NotFound), StringComparison.Ordinal);
        foreach (AckStatus s in Enum.GetValues<AckStatus>())
        {
            Assert.False(string.IsNullOrWhiteSpace(AckMessages.Describe(MessageType.Pair, s)));
        }
    }
}
