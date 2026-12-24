using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.App.ViewModels.Controls;

/// <summary>What the gamepad layout rows call back into (the page view model).</summary>
public interface IGamepadLayoutHost
{
    void SetPadStick(bool leftStick, PadStickTarget target, bool invertX, bool invertY);

    /// <summary>"Push right, left, up, down": finds which HID axes the gamepad's stick is on.</summary>
    Task SetUpStickAxesAsync(bool leftStick);

    /// <summary>Puts the stick back on the automatic axes.</summary>
    Task ResetStickAxesAsync(bool leftStick);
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
