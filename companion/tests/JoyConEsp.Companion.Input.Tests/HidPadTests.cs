using System.Runtime.CompilerServices;
using JoyConEsp.Companion.Input.Mapping;
using JoyConEsp.Companion.Input.Platform.Hid;

namespace JoyConEsp.Companion.Input.Tests;

public class HidPadTests
{
    [Fact]
    public void NativeStructSizesMatchTheWindowsHeaders()
    {
        Assert.Equal(12, Unsafe.SizeOf<HIDD_ATTRIBUTES>());
        Assert.Equal(64, Unsafe.SizeOf<HIDP_CAPS>());
        Assert.Equal(72, Unsafe.SizeOf<HIDP_VALUE_CAPS>());
        Assert.Equal(IntPtr.Size == 8 ? 32 : 20, Unsafe.SizeOf<OVERLAPPED>());
    }

    private static uint Bits(params GamepadButton[] buttons) => buttons.Aggregate(0u, (a, b) => a | GamepadState.Bit(b));

    [Theory]
    // Simple-mode HID button numbers of a Switch Pro Controller: B, A, Y, X, L, R, ZL, ZR, −, +, L3, R3, Home, Capture.
    [InlineData((int)HidPadLayout.Nintendo, 1, GamepadButton.A)]     // B: bottom
    [InlineData((int)HidPadLayout.Nintendo, 2, GamepadButton.B)]     // A: right
    [InlineData((int)HidPadLayout.Nintendo, 3, GamepadButton.X)]     // Y: left
    [InlineData((int)HidPadLayout.Nintendo, 4, GamepadButton.Y)]     // X: top
    [InlineData((int)HidPadLayout.Nintendo, 9, GamepadButton.Back)]
    [InlineData((int)HidPadLayout.Nintendo, 13, GamepadButton.Guide)]
    [InlineData((int)HidPadLayout.Nintendo, 14, GamepadButton.Share)]
    // PlayStation: Square, Cross, Circle, Triangle…
    [InlineData((int)HidPadLayout.Sony, 1, GamepadButton.X)]
    [InlineData((int)HidPadLayout.Sony, 2, GamepadButton.A)]
    [InlineData((int)HidPadLayout.Sony, 3, GamepadButton.B)]
    [InlineData((int)HidPadLayout.Sony, 4, GamepadButton.Y)]
    [InlineData((int)HidPadLayout.Generic, 1, GamepadButton.A)]
    [InlineData((int)HidPadLayout.Generic, 10, GamepadButton.Start)]
    public void HidButtonNumbersMapToPositions(int layout, ushort usage, GamepadButton expected)
    {
        var pad = new GamepadState();
        HidPadMapper.ApplyButtons((HidPadLayout)layout, [usage], ref pad);
        Assert.Equal(GamepadState.Bit(expected), pad.Buttons);
    }

    [Fact]
    public void TriggerButtonsBecomeFullTriggersAndKeepTheDpad()
    {
        var pad = new GamepadState { Buttons = Bits(GamepadButton.DPadUp) };
        HidPadMapper.ApplyButtons(HidPadLayout.Nintendo, [7, 8, 99], ref pad);
        Assert.Equal(1f, pad.LeftTrigger);
        Assert.Equal(1f, pad.RightTrigger);
        Assert.Equal(Bits(GamepadButton.DPadUp), pad.Buttons); // 99 is ignored, the hat's D-pad stays

        HidPadMapper.ApplyButtons(HidPadLayout.Nintendo, [], ref pad);
        Assert.Equal(0f, pad.LeftTrigger);
        Assert.Equal(0f, pad.RightTrigger);
    }

    [Theory]
    [InlineData(0, 8, new[] { GamepadButton.DPadUp })]
    [InlineData(1, 8, new[] { GamepadButton.DPadUp, GamepadButton.DPadRight })]
    [InlineData(4, 8, new[] { GamepadButton.DPadDown })]
    [InlineData(6, 8, new[] { GamepadButton.DPadLeft })]
    [InlineData(8, 8, new GamepadButton[0])]   // null state (the Pro Controller's "centred")
    [InlineData(-1, 8, new GamepadButton[0])]
    [InlineData(1, 4, new[] { GamepadButton.DPadRight })]
    [InlineData(3, 4, new[] { GamepadButton.DPadLeft })]
    public void HatSetsTheDpad(int position, int positions, GamepadButton[] expected)
    {
        var pad = new GamepadState { Buttons = Bits(GamepadButton.A, GamepadButton.DPadDown) };
        HidPadMapper.ApplyHat(position, positions, ref pad);
        Assert.Equal(Bits([GamepadButton.A, .. expected]), pad.Buttons);
    }

    /// <summary>A 0x30 report as the firmware builds it (bytes 3..5 = right, shared, left buttons; 12-bit sticks).</summary>
    private static byte[] FullReport(byte right, byte shared, byte left, int lx, int ly, int rx, int ry)
    {
        var r = new byte[49];
        r[0] = 0x30;
        r[3] = right; r[4] = shared; r[5] = left;
        r[6] = (byte)lx; r[7] = (byte)((lx >> 8) | ((ly & 0x0F) << 4)); r[8] = (byte)(ly >> 4);
        r[9] = (byte)rx; r[10] = (byte)((rx >> 8) | ((ry & 0x0F) << 4)); r[11] = (byte)(ry >> 4);
        return r;
    }

    [Fact]
    public void FullReportButtonsMapByPosition()
    {
        var axes = HidPadMapper.NewFullReportAxes();
        var pad = new GamepadState();
        // right byte: Y 0x01, X 0x02, B 0x04, A 0x08, R 0x40, ZR 0x80; shared: − 0x01, Capture 0x20; left: Up 0x02, L 0x40, ZL 0x80
        Assert.True(HidPadMapper.TryParseNintendoFull(FullReport(0x04 | 0x40, 0x01 | 0x20, 0x02 | 0x40 | 0x80, 2048, 2048, 2048, 2048), axes, ref pad));
        Assert.Equal(Bits(GamepadButton.A, GamepadButton.RightShoulder, GamepadButton.Back, GamepadButton.Share,
            GamepadButton.DPadUp, GamepadButton.LeftShoulder), pad.Buttons);
        Assert.Equal(1f, pad.LeftTrigger);
        Assert.Equal(0f, pad.RightTrigger);
        Assert.True(pad.Connected);

        Assert.True(HidPadMapper.TryParseNintendoFull(FullReport(0x08 | 0x01 | 0x02 | 0x80, 0x10, 0x01, 2048, 2048, 2048, 2048), axes, ref pad));
        Assert.Equal(Bits(GamepadButton.B, GamepadButton.X, GamepadButton.Y, GamepadButton.Guide, GamepadButton.DPadDown), pad.Buttons);
        Assert.Equal(1f, pad.RightTrigger);

        Assert.False(HidPadMapper.TryParseNintendoFull(new byte[11], axes, ref pad));
    }

    [Fact]
    public void FullReportSticksAreCentredOnTheFirstReading()
    {
        // The real controller's left stick rests near (1857, 1955), not 2048.
        var axes = HidPadMapper.NewFullReportAxes();
        var pad = new GamepadState();
        HidPadMapper.TryParseNintendoFull(FullReport(0, 0, 0, 1857, 1955, 1893, 2034), axes, ref pad);
        Assert.Equal(0f, pad.LeftX);
        Assert.Equal(0f, pad.LeftY);

        HidPadMapper.TryParseNintendoFull(FullReport(0, 0, 0, 4095, 1955, 1893, 2034 + 600), axes, ref pad);
        Assert.Equal(1f, pad.LeftX);         // clamped
        Assert.True(pad.RightY > 0.3f);      // up is positive
        HidPadMapper.TryParseNintendoFull(FullReport(0, 0, 0, 1857 - 1000, 1955, 1893, 2034), axes, ref pad);
        Assert.InRange(pad.LeftX, -0.8f, -0.6f); // 1000 of a 70 % reach (0.7 × 1857 ≈ 1300)
    }

    [Fact]
    public void AxisReachGrowsToTheLargestDeflection()
    {
        var axis = new HidAxis(0, 255);
        Assert.Equal(0f, axis.Normalize(128));             // first reading near the middle: the centre
        Assert.Equal(1f, axis.Normalize(255));             // beyond 70 % of the reach
        Assert.InRange(axis.Normalize(128 + 89), 0.68f, 0.72f); // the reach is now the full 127
    }

    [Fact]
    public void AnOffCentreFirstReadingIsntTakenAsTheCentre()
    {
        var axis = new HidAxis(0, 4095);
        Assert.Equal(1f, axis.Normalize(4000)); // held at power-on: keep the nominal centre
        Assert.Equal(0f, axis.Normalize(2048), 3);
    }

    [Fact]
    public void AnAxisParkedAtOneEndReadsCentredUntilItMoves()
    {
        // A Bluetooth pad (0075:0100) declares Rz as -127..127 and sends -127 forever.
        var axis = new HidAxis(-127, 127);
        Assert.Equal(0f, axis.Normalize(-127));
        Assert.Equal(0f, axis.Normalize(-127));
        Assert.InRange(axis.Normalize(-60), -0.75f, -0.6f); // it moved: a real axis after all (60 of a 70 % reach)
        Assert.Equal(-1f, axis.Normalize(-127));

        var top = new HidAxis(0, 255);
        Assert.Equal(0f, top.Normalize(255));
        Assert.Equal(1f, new HidAxis(0, 4095).Normalize(4094)); // nearly at the end is a stick held at power-on
    }

    [Theory]
    [InlineData(0xFFu, 8, true, -1)]
    [InlineData(0x80u, 8, true, -128)]
    [InlineData(0x7Fu, 8, true, 127)]
    [InlineData(0xFFu, 8, false, 255)]
    [InlineData(0xFFFFu, 16, true, -1)]
    public void SignExtension(uint raw, int bits, bool signed, int expected) =>
        Assert.Equal(expected, HidPadMapper.SignExtend(raw, bits, signed));

    [Fact]
    public void KnownControllersGetFriendlyNamesAndLayouts()
    {
        Assert.Equal("Switch Pro Controller", HidPadMapper.KnownName(0x057E, 0x2009));
        Assert.Equal(HidPadLayout.Nintendo, HidPadMapper.LayoutFor(0x057E));
        Assert.Equal(HidPadLayout.Sony, HidPadMapper.LayoutFor(0x054C));
        Assert.Equal(HidPadLayout.Generic, HidPadMapper.LayoutFor(0x0075));
        Assert.Null(HidPadMapper.KnownName(0x0075, 0x0100));
    }

    [Fact]
    public void PadButtonNamesShowBothLabels()
    {
        Assert.Equal("Gamepad bottom (A/B)", InputNames.Describe(InputSource.Pad(GamepadButton.A)));
        Assert.Equal("Gamepad Share/Capture", InputNames.Describe(InputSource.Pad(GamepadButton.Share)));
        Assert.Equal("Gamepad LT/ZL", InputNames.Describe(InputSource.Pad(GamepadButton.LeftTrigger)));
    }
}
