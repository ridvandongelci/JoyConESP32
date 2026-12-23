using System.Runtime.CompilerServices;
using JoyConEsp.Companion.Input.Mapping;
using JoyConEsp.Companion.Input.Platform;
using JoyConEsp.Companion.Input.Platform.XInput;
using JoyConEsp.Companion.Input.Profiles;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.DependencyInjection;
using VK = JoyConEsp.Companion.Input.VirtualKey;

namespace JoyConEsp.Companion.Input.Tests;

public class PlatformTests
{
    [Fact]
    public void NativeStructSizesMatchTheWindowsHeaders()
    {
        bool x64 = IntPtr.Size == 8;
        Assert.Equal(x64 ? 24 : 16, Unsafe.SizeOf<RAWINPUTHEADER>());
        Assert.Equal(24, Unsafe.SizeOf<RAWMOUSE>());
        Assert.Equal(16, Unsafe.SizeOf<RAWKEYBOARD>());
        Assert.Equal(x64 ? 24 : 20, Unsafe.SizeOf<KBDLLHOOKSTRUCT>());
        Assert.Equal(x64 ? 32 : 24, Unsafe.SizeOf<MSLLHOOKSTRUCT>());
        Assert.Equal(x64 ? 48 : 28, Unsafe.SizeOf<MSG>());
        Assert.Equal(x64 ? 16 : 12, Unsafe.SizeOf<RAWINPUTDEVICE>());
        Assert.Equal(x64 ? 80 : 48, Unsafe.SizeOf<WNDCLASSEXW>());
        Assert.Equal(12, Unsafe.SizeOf<XINPUT_GAMEPAD>());
        Assert.Equal(16, Unsafe.SizeOf<XINPUT_STATE>());
        Assert.Equal(4, Unsafe.SizeOf<XINPUT_VIBRATION>());
        Assert.Equal(20, Unsafe.SizeOf<XINPUT_CAPABILITIES>());
    }

    [Theory]
    [InlineData(VK.Shift, 0x2A, false, VK.LeftShift)]
    [InlineData(VK.Shift, 0x36, false, VK.RightShift)]
    [InlineData(VK.Control, 0x1D, false, VK.LeftControl)]
    [InlineData(VK.Control, 0x1D, true, VK.RightControl)]
    [InlineData(VK.Alt, 0x38, false, VK.LeftAlt)]
    [InlineData(VK.Alt, 0x38, true, VK.RightAlt)]
    [InlineData(VK.LeftShift, 0x2A, false, VK.LeftShift)]
    [InlineData(VK.A, 0x1E, false, VK.A)]
    public void SidedModifiersAreResolved(int vk, int scan, bool extended, int expected)
    {
        Assert.Equal(expected, Win32CaptureHost.NormalizeVk(vk, scan, extended));
    }

    [Theory]
    [InlineData(ModifierKeys.Control | ModifierKeys.Alt, ModifierKeys.Control | ModifierKeys.Alt, true)]
    [InlineData(ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift, ModifierKeys.Control | ModifierKeys.Alt, true)] // Shift held for L
    [InlineData(ModifierKeys.Control, ModifierKeys.Control | ModifierKeys.Alt, false)]
    [InlineData(ModifierKeys.None, ModifierKeys.Control | ModifierKeys.Alt, false)]
    [InlineData(ModifierKeys.None, ModifierKeys.None, true)]
    [InlineData(ModifierKeys.Shift, ModifierKeys.None, false)]
    public void HotkeyAllowsExtraHeldModifiers(ModifierKeys held, ModifierKeys wanted, bool match)
    {
        Assert.Equal(match, Win32CaptureHost.ModifiersMatch(held, wanted));
    }

    [Theory]
    [InlineData(false, CaptureMode.Global, true, false, true, false, CaptureState.Off)]
    [InlineData(true, CaptureMode.Global, false, false, true, false, CaptureState.Active)]
    [InlineData(true, CaptureMode.Global, false, true, true, false, CaptureState.Suspended)]
    [InlineData(true, CaptureMode.Global, false, true, false, false, CaptureState.Active)]
    [InlineData(true, CaptureMode.WhenAppFocused, false, false, true, false, CaptureState.Suspended)]
    [InlineData(true, CaptureMode.WhenAppFocused, true, false, true, false, CaptureState.Active)]
    [InlineData(true, CaptureMode.Global, true, false, true, true, CaptureState.Suspended)]
    [InlineData(false, CaptureMode.Global, true, false, true, true, CaptureState.Off)]
    public void CaptureStateRules(bool enabled, CaptureMode mode, bool focused, bool locked, bool autoRelease, bool listening, CaptureState expected)
    {
        Assert.Equal(expected, CaptureStateLogic.Compute(enabled, mode, focused, locked, autoRelease, listening));
    }

    [Fact]
    public void HookFilterMarksMappedInputs()
    {
        var p = BuiltInProfiles.KeyboardMouse();
        p.Bindings.Add(new Binding { Source = InputSource.Key(VK.Control), Target = BindingTarget.ForButton(Switch.SwitchButton.A) });
        var f = HookFilter.From(p);
        Assert.True(f.Keys[VK.W]);
        Assert.True(f.Keys[VK.LeftAlt]);
        Assert.True(f.Keys[VK.RightControl]); // via generic Ctrl
        Assert.False(f.Keys[VK.F12]);
        Assert.True(f.MouseButtons[(int)MouseButton.Left]);
        Assert.False(f.MouseButtons[(int)MouseButton.X1]);
        Assert.True(f.Wheel[(int)WheelDirection.Up]);
        Assert.False(f.Wheel[(int)WheelDirection.Left]);
        Assert.True(f.MouseMotionMapped);
        Assert.False(HookFilter.From(BuiltInProfiles.Gamepad()).MouseMotionMapped);
    }

    [Fact]
    public void SharedStateHandsOverLevelsAndAccumulators()
    {
        var shared = new SharedInputState();
        var snap = new InputSnapshot();
        shared.SetKey(VK.W, true);
        shared.SetMouseButton((int)MouseButton.Right, true);
        shared.AddMotion(3, -2);
        shared.AddMotion(4, 1);
        shared.AddWheel((int)WheelDirection.Down, 2);
        shared.TakeInto(snap);
        Assert.True(snap.IsKeyDown(VK.W));
        Assert.True(snap.IsMouseButtonDown(MouseButton.Right));
        Assert.Equal(7, snap.MouseDeltaX);
        Assert.Equal(-1, snap.MouseDeltaY);
        Assert.Equal(2, snap.GetWheelNotches(WheelDirection.Down));

        shared.TakeInto(snap); // accumulators were reset, levels stay
        Assert.True(snap.IsKeyDown(VK.W));
        Assert.Equal(0, snap.MouseDeltaX);
        Assert.Equal(0, snap.GetWheelNotches(WheelDirection.Down));

        shared.Clear();
        shared.TakeInto(snap);
        Assert.False(snap.AnyKeyboardMouseDown());
    }

    [Fact]
    public void HookConfigFromSettings()
    {
        var c = HookConfig.From(new CaptureSettings { ToggleHotkey = new Hotkey(ModifierKeys.Shift, VK.F9), BlockMappedKeys = false, LockMouse = false });
        Assert.Equal(VK.F9, c.HotkeyVk);
        Assert.Equal(ModifierKeys.Shift, c.HotkeyModifiers);
        Assert.False(c.BlockMappedKeys);
        Assert.False(c.LockMouse);
    }

    [Fact]
    public void DependencyInjectionRegistersSingletons()
    {
        using var paths = new TempAppPaths();
        var services = new ServiceCollection();
        services.AddSingleton<IAppPaths>(paths);
        services.AddCompanionInput();
        using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IProfileStore>();
        Assert.IsType<ProfileStore>(store);
        Assert.Same(store, provider.GetRequiredService<IProfileStore>());
        var engine = provider.GetRequiredService<IInputEngine>(); // constructing doesn't start anything
        Assert.IsType<InputEngine>(engine);
        Assert.Same(engine, provider.GetRequiredService<IInputEngine>());
        Assert.Equal(CaptureState.Off, engine.CaptureState);
        Assert.False(engine.CaptureEnabled);
        Assert.Equal(BuiltInProfiles.KeyboardMouseId, engine.Profile.Id);
    }

    [Fact]
    public async Task EngineIsSafeToUseBeforeStart()
    {
        using var engine = new InputEngine();
        engine.SetProfile(BuiltInProfiles.Gamepad());
        engine.ApplySettings(new CaptureSettings { Mode = CaptureMode.WhenAppFocused });
        engine.SetAppFocused(true);
        engine.SetRumble(0.5f);
        engine.PlayMacro(Guid.NewGuid());
        engine.StopAllMacros();
        engine.StartMacroRecording();
        Assert.True(engine.IsRecordingMacro);
        Assert.Empty(engine.StopMacroRecording());
        Assert.Equal(BuiltInProfiles.GamepadId, engine.Profile.Id);
        Assert.Equal(ControllerInputNeutral(), engine.CurrentInput);
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.ListenForInputAsync(TimeSpan.FromSeconds(1), CancellationToken.None));
    }

    private static Switch.ControllerInput ControllerInputNeutral() => Switch.ControllerInput.Neutral;
}
