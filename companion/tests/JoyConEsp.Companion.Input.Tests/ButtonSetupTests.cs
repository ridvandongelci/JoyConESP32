using JoyConEsp.Companion.Input.Mapping;
using JoyConEsp.Companion.Input.Platform.Hid;
using JoyConEsp.Companion.Input.Profiles;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Input.Tests;

public class ButtonSetupTests
{
    private static ulong B(params int[] numbers) => numbers.Aggregate(0UL, (m, n) => m | (1UL << (n - 1)));

    private static uint Bits(params GamepadButton[] buttons) => buttons.Aggregate(0u, (a, b) => a | GamepadState.Bit(b));

    /// <summary>What the 0075:0100 Bluetooth pad sends: the hat and a copy as buttons 13–16; Home is 17.</summary>
    private static GamepadState Report(HatCopyFilter filter, ulong raw, int hat)
    {
        var pad = new GamepadState();
        HidPadMapper.ApplyHat(hat, 8, ref pad);
        ulong kept = filter.Filter(raw, hat);
        var usages = HidPadMapper.Usages(kept).ToArray();
        HidPadMapper.ApplyButtons(HidPadLayout.Generic, usages, ref pad);
        return pad;
    }

    [Fact]
    public void DPadCopiesAreIgnoredSoUpNoLongerPressesHome()
    {
        var f = new HatCopyFilter();
        Assert.Equal(Bits(GamepadButton.DPadUp), Report(f, B(13), 0).Buttons);
        Assert.Equal(0u, Report(f, 0, 8).Buttons);
        Assert.Equal(Bits(GamepadButton.DPadDown), Report(f, B(14), 4).Buttons);
        Assert.Equal(0u, Report(f, 0, 8).Buttons);
        Assert.Equal(Bits(GamepadButton.DPadLeft), Report(f, B(15), 6).Buttons);
        Assert.Equal(Bits(GamepadButton.DPadUp, GamepadButton.DPadLeft), Report(f, B(13, 15), 7).Buttons); // to the diagonal
        Assert.Equal(0u, Report(f, 0, 8).Buttons);
        Assert.Equal(B(13, 14, 15), f.Copies);
    }

    [Fact]
    public void AButtonPressedOnItsOwnIsRealEvenAfterLookingLikeACopy()
    {
        var f = new HatCopyFilter();
        Report(f, B(13), 0); // looked like a copy
        Report(f, 0, 8);
        // A generic pad's Home (13) pressed without the D-pad.
        Assert.Equal(Bits(GamepadButton.Guide), Report(f, B(13), 8).Buttons);
        Assert.Equal(0UL, f.Copies);
    }

    [Fact]
    public void FaceButtonsWithTheDPadAreNeverTakenAsCopies()
    {
        var f = new HatCopyFilter();
        Assert.Equal(Bits(GamepadButton.A, GamepadButton.DPadRight), Report(f, B(1), 2).Buttons);
        Assert.Equal(0UL, f.Copies);
    }

    [Fact]
    public void AButtonLayoutUsesTheNumbersTheUserFound()
    {
        var map = new Dictionary<GamepadButton, int>
        {
            [GamepadButton.A] = 1, [GamepadButton.Guide] = 17, [GamepadButton.LeftTrigger] = 7, [GamepadButton.Back] = 9,
        };
        var pad = new GamepadState();
        HidPadMapper.ApplyHat(0, 8, ref pad);                       // D-pad up on the hat…
        HidPadMapper.ApplyButtonLayout(map, B(13, 17, 7), hasHat: true, ref pad); // …with its copy (13), Home and ZL
        Assert.Equal(Bits(GamepadButton.DPadUp, GamepadButton.Guide), pad.Buttons);
        Assert.Equal(1f, pad.LeftTrigger);
        Assert.Equal(0f, pad.RightTrigger);

        HidPadMapper.ApplyButtonLayout(map, 0, hasHat: true, ref pad);
        Assert.Equal(Bits(GamepadButton.DPadUp), pad.Buttons); // the hat's D-pad stays
        Assert.Equal(0f, pad.LeftTrigger);
    }

    [Fact]
    public void WithoutAHatTheDPadComesFromTheLayout()
    {
        var map = new Dictionary<GamepadButton, int> { [GamepadButton.DPadDown] = 14 };
        var pad = new GamepadState { Buttons = Bits(GamepadButton.DPadUp) };
        HidPadMapper.ApplyButtonLayout(map, B(14), hasHat: false, ref pad);
        Assert.Equal(Bits(GamepadButton.DPadDown), pad.Buttons);
    }

    [Fact]
    public void RawMasksRoundTrip()
    {
        Assert.Equal(B(1, 17, 64), HidPadMapper.RawMask([1, 17, 64, 65, 0]));
        Assert.Equal([1, 17, 64], HidPadMapper.Usages(B(64, 1, 17)).Select(u => (int)u));
    }

    private static readonly GamepadButton[] s_steps = [GamepadButton.A, GamepadButton.B, GamepadButton.Guide, GamepadButton.Share];

    [Fact]
    public void DetectorTakesOneButtonPerStepWithReleasesInBetween()
    {
        var d = new ButtonDetector(s_steps, heldAtStart: 0);
        Assert.Equal(ButtonDetectResult.Waiting, d.Feed(0));
        Assert.Equal(ButtonDetectResult.Captured, d.Feed(B(1)));
        Assert.Equal(GamepadButton.B, d.Step);
        Assert.Equal(ButtonDetectResult.NeedRelease, d.Feed(B(1)));
        Assert.Equal(ButtonDetectResult.NeedRelease, d.Feed(B(1, 2))); // still holding the first
        Assert.Equal(ButtonDetectResult.Waiting, d.Feed(0));
        Assert.Equal(ButtonDetectResult.Captured, d.Feed(B(2)));
        d.Feed(0);
        Assert.Equal(ButtonDetectResult.Captured, d.Feed(B(17)));
        d.Feed(0);
        Assert.Equal(ButtonDetectResult.Finished, d.Skip()); // no Capture button
        Assert.True(d.IsFinished);
        Assert.Equal(new Dictionary<GamepadButton, int> { [GamepadButton.A] = 1, [GamepadButton.B] = 2, [GamepadButton.Guide] = 17 }, d.Found);
    }

    [Fact]
    public void DetectorRefusesAButtonAlreadyTaken()
    {
        var d = new ButtonDetector(s_steps, 0);
        d.Feed(B(1)); d.Feed(0);
        Assert.Equal(ButtonDetectResult.Retry, d.Feed(B(1)));
        Assert.Equal(GamepadButton.A, d.Duplicate);
        Assert.Equal(GamepadButton.B, d.Step);
        d.Feed(0);
        Assert.Equal(ButtonDetectResult.Captured, d.Feed(B(2)));
        Assert.Null(d.Duplicate);
    }

    [Fact]
    public void DetectorIgnoresButtonsHeldWhenItStarts()
    {
        var d = new ButtonDetector(s_steps, heldAtStart: B(24));
        Assert.Equal(ButtonDetectResult.Waiting, d.Feed(B(24)));
        Assert.Equal(ButtonDetectResult.Captured, d.Feed(B(24, 3)));
        Assert.Equal(3, d.Found[GamepadButton.A]);
    }

    [Fact]
    public void ALayoutWithOnlyButtonsIsNotEmptyAndClonesDeeply()
    {
        var layout = new PadAxisLayout { Buttons = new() { [GamepadButton.Guide] = 17 } };
        Assert.False(layout.IsEmpty);
        var copy = layout.Clone();
        copy.Buttons![GamepadButton.Guide] = 13;
        Assert.Equal(17, layout.Buttons[GamepadButton.Guide]);
    }

    [Fact]
    public void HomeOnButton17ComesThroughByNumberWithoutASetUp()
    {
        var f = new HatCopyFilter();
        Assert.Equal(Bits(GamepadButton.Button17), Report(f, B(17), 8).Buttons);
        // The D-pad copies on 15 and 16 never come through as numbered buttons.
        Assert.Equal(Bits(GamepadButton.DPadLeft), Report(f, B(15), 6).Buttons);
        Assert.Equal(Bits(GamepadButton.DPadRight), Report(f, B(16), 2).Buttons);
        Assert.Equal(0u, Report(f, 0, 8).Buttons);
        Assert.Equal("Gamepad button 17", InputNames.Describe(InputSource.Pad(GamepadButton.Button17)));
        Assert.Null(NumberedPadButtons.For(25));
        Assert.Equal(24, NumberedPadButtons.NumberOf(GamepadButton.Button24));
    }

    [Fact]
    public void AfterASetUpButtonsTheLayoutDoesNotUseComeThroughByNumber()
    {
        var map = new Dictionary<GamepadButton, int> { [GamepadButton.A] = 1, [GamepadButton.Guide] = 17 };
        var pad = new GamepadState();
        HidPadMapper.ApplyButtonLayout(map, B(17, 18, 15), hasHat: true, ref pad, numbered: B(17, 18)); // 15 is a D-pad copy
        Assert.Equal(Bits(GamepadButton.Guide, GamepadButton.Button18), pad.Buttons);
    }

    [Fact]
    public void ANumberedButtonPressesNothingUntilBound()
    {
        var free = new Rig(P.Empty(p => p.Gamepad.Enabled = true));
        free.Input.Gamepad = new GamepadState { Connected = true, Buttons = Bits(GamepadButton.Button17) };
        Assert.Equal(SwitchButton.None, free.Tick().Buttons);

        var bound = new Rig(P.Empty(p =>
        {
            p.Gamepad.Enabled = true;
            p.Bindings.Add(new Binding { Source = InputSource.Pad(GamepadButton.Button17), Target = BindingTarget.ForButton(SwitchButton.Home) });
        }));
        bound.Input.Gamepad = new GamepadState { Connected = true, Buttons = Bits(GamepadButton.Button17) };
        Assert.Equal(SwitchButton.Home, bound.Tick().Buttons);

        // A saved binding on it survives the profile checks.
        var p = P.Empty(x => x.Bindings.Add(new Binding { Source = InputSource.Pad(GamepadButton.Button24), Target = BindingTarget.ForButton(SwitchButton.Home) }));
        ProfileValidator.Sanitize(p);
        Assert.Single(p.Bindings);
    }
}
