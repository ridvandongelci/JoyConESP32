using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.App.ViewModels.Controls;

/// <summary>What the gamepad layout rows call back into (the page view model).</summary>
public interface IGamepadLayoutHost
{
    void SetPadTarget(GamepadButton pad, SwitchButton target);

    void SetPadStick(bool leftStick, PadStickTarget target, bool invertX, bool invertY);

    /// <summary>"Push right, left, up, down": finds which HID axes the gamepad's stick is on.</summary>
    Task SetUpStickAxesAsync(bool leftStick);

    /// <summary>Puts the stick back on the automatic axes.</summary>
    Task ResetStickAxesAsync(bool leftStick);
}

/// <summary>A choice in a "presses" list: a Switch button, or nothing.</summary>
public sealed record SwitchTargetOption(SwitchButton Button, string Name)
{
    public override string ToString() => Name;

    /// <summary>The Switch buttons a gamepad button can press on this controller type, "Nothing" first.</summary>
    public static IReadOnlyList<SwitchTargetOption> For(ControllerType type)
    {
        var list = new List<SwitchTargetOption> { new(SwitchButton.None, "Nothing") };
        // A single Joy-Con gets the Pro buttons too: the app turns them into that Joy-Con's own buttons.
        var buttons = type == ControllerType.Pro ? ButtonOrder.For(ControllerType.Pro) : ButtonOrder.For(ControllerType.Pro).Concat(ButtonOrder.For(type)).Distinct();
        list.AddRange(buttons.Select(b => new SwitchTargetOption(b, ButtonOrder.LongLabel(b))));
        return list;
    }
}

/// <summary>A choice for where a gamepad stick goes.</summary>
public sealed record StickTargetOption(PadStickTarget Target, string Name)
{
    public static IReadOnlyList<StickTargetOption> All { get; } =
    [
        new(PadStickTarget.LeftStick, "Left stick"),
        new(PadStickTarget.RightStick, "Right stick"),
        new(PadStickTarget.DPad, "D-pad"),
        new(PadStickTarget.None, "Nothing"),
    ];

    public override string ToString() => Name;
}

/// <summary>One gamepad button or trigger and the Switch button it presses.</summary>
public sealed partial class PadButtonRow : ObservableObject
{
    private readonly IGamepadLayoutHost _host;
    private SwitchTargetOption? _selected;

    public PadButtonRow(IGamepadLayoutHost host, GamepadButton pad, IReadOnlyList<SwitchTargetOption> options, SwitchButton current)
    {
        _host = host;
        Pad = pad;
        Options = options;
        (Title, Subtitle) = Describe(pad);
        _selected = options.FirstOrDefault(o => o.Button == current)
                    ?? (current == SwitchButton.None ? options[0] : new SwitchTargetOption(current, current.ToString()));
    }

    public GamepadButton Pad { get; }

    public string Title { get; }

    public string Subtitle { get; }

    public IReadOnlyList<SwitchTargetOption> Options { get; }

    /// <summary>True while the button is held on the gamepad (lights the row up).</summary>
    [ObservableProperty] private bool _isHeld;

    public SwitchTargetOption? Selected
    {
        get => _selected;
        set
        {
            if (value is null || value == _selected) return;
            _selected = value;
            OnPropertyChanged();
            _host.SetPadTarget(Pad, value.Button);
        }
    }

    /// <summary>Shows a new value without telling the host (after a reset or a layout preset).</summary>
    public void Show(SwitchButton current)
    {
        _selected = Options.FirstOrDefault(o => o.Button == current) ?? Options[0];
        OnPropertyChanged(nameof(Selected));
    }

    /// <summary>Gamepad buttons in display order.</summary>
    public static IReadOnlyList<GamepadButton> Order { get; } =
    [
        GamepadButton.A, GamepadButton.B, GamepadButton.X, GamepadButton.Y,
        GamepadButton.LeftShoulder, GamepadButton.RightShoulder, GamepadButton.LeftTrigger, GamepadButton.RightTrigger,
        GamepadButton.LeftThumb, GamepadButton.RightThumb,
        GamepadButton.DPadUp, GamepadButton.DPadDown, GamepadButton.DPadLeft, GamepadButton.DPadRight,
        GamepadButton.Back, GamepadButton.Start, GamepadButton.Guide, GamepadButton.Share,
    ];

    private static (string Title, string Subtitle) Describe(GamepadButton b) => b switch
    {
        GamepadButton.A => ("Bottom face button", "Xbox A · Switch Pro B · PlayStation ✕"),
        GamepadButton.B => ("Right face button", "Xbox B · Switch Pro A · PlayStation ○"),
        GamepadButton.X => ("Left face button", "Xbox X · Switch Pro Y · PlayStation □"),
        GamepadButton.Y => ("Top face button", "Xbox Y · Switch Pro X · PlayStation △"),
        GamepadButton.LeftShoulder => ("Left bumper", "LB · L · L1"),
        GamepadButton.RightShoulder => ("Right bumper", "RB · R · R1"),
        GamepadButton.LeftTrigger => ("Left trigger", "LT · ZL · L2"),
        GamepadButton.RightTrigger => ("Right trigger", "RT · ZR · R2"),
        GamepadButton.LeftThumb => ("Left stick press", "LS · L3"),
        GamepadButton.RightThumb => ("Right stick press", "RS · R3"),
        GamepadButton.DPadUp => ("D-pad up", ""),
        GamepadButton.DPadDown => ("D-pad down", ""),
        GamepadButton.DPadLeft => ("D-pad left", ""),
        GamepadButton.DPadRight => ("D-pad right", ""),
        GamepadButton.Back => ("Left menu button", "View · − · Create/Share"),
        GamepadButton.Start => ("Right menu button", "Menu · + · Options"),
        GamepadButton.Guide => ("Home button", "Xbox · Home · PS"),
        GamepadButton.Share => ("Capture button", "Share · Capture · touchpad click"),
        _ => (b.ToString(), ""),
    };
}

/// <summary>Where one gamepad stick goes, and whether its axes are flipped.</summary>
public sealed partial class PadStickRow : ObservableObject
{
    private readonly IGamepadLayoutHost _host;
    private StickTargetOption _selected;
    private bool _invertX;
    private bool _invertY;

    public PadStickRow(IGamepadLayoutHost host, bool leftStick, PadStickMapping current)
    {
        _host = host;
        IsLeft = leftStick;
        Title = leftStick ? "Left stick" : "Right stick";
        _selected = StickTargetOption.All.FirstOrDefault(o => o.Target == current.Target) ?? StickTargetOption.All[^1];
        _invertX = current.InvertX;
        _invertY = current.InvertY;
    }

    public bool IsLeft { get; }

    public string Title { get; }

    public static IReadOnlyList<StickTargetOption> Options => StickTargetOption.All;

    public StickTargetOption Selected
    {
        get => _selected;
        set
        {
            if (value is null || value == _selected) return;
            _selected = value;
            OnPropertyChanged();
            Push();
        }
    }

    public bool InvertX
    {
        get => _invertX;
        set
        {
            if (value == _invertX) return;
            _invertX = value;
            OnPropertyChanged();
            Push();
        }
    }

    public bool InvertY
    {
        get => _invertY;
        set
        {
            if (value == _invertY) return;
            _invertY = value;
            OnPropertyChanged();
            Push();
        }
    }

    private void Push() => _host.SetPadStick(IsLeft, _selected.Target, _invertX, _invertY);

    /// <summary>Which axes of the connected gamepad this stick reads, e.g. "DualSense: Z axis and Rz axis, set up by you".</summary>
    [ObservableProperty] private string _axesText = "";

    [ObservableProperty] private bool _hasCustomAxes;

    [ObservableProperty] private bool _canSetUpAxes;

    /// <summary>Shows the axes for <paramref name="pad"/> (null: no HID gamepad connected).</summary>
    public void ShowAxes(PadAxesSnapshot? pad, PadAxisLayout? layout)
    {
        var (x, y) = IsLeft ? (layout?.LeftX, layout?.LeftY) : (layout?.RightX, layout?.RightY);
        CanSetUpAxes = pad is not null;
        HasCustomAxes = pad is not null && x is not null && y is not null;
        AxesText = pad is null
            ? "Connect a gamepad to set up its axes. Xbox controllers don't need it."
            : HasCustomAxes
                ? $"{pad.Name}: reads the {StickSetupViewModel.Describe(x!, y!)}, set up by you"
                : $"{pad.Name}: axes found automatically. Using another controller? Move its stick first.";
    }

    [RelayCommand]
    private Task SetUpAxesAsync() => _host.SetUpStickAxesAsync(IsLeft);

    [RelayCommand]
    private Task ResetAxesAsync() => _host.ResetStickAxesAsync(IsLeft);
}
