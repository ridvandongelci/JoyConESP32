using CommunityToolkit.Mvvm.ComponentModel;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Input;

namespace JoyConEsp.Companion.App.ViewModels.Onboarding;

public enum OnboardingStep
{
    Welcome,
    Connect,
    Check,
    Install,
    ControllerType,
    Pair,
    Controls,
    Done,
}

public enum StepState
{
    Upcoming,
    Current,
    Done,
}

/// <summary>One dot in the wizard's progress rail.</summary>
public sealed partial class StepIndicator(OnboardingStep step, string title) : ObservableObject
{
    public OnboardingStep Step { get; } = step;
    public string Title { get; } = title;
    public int Number => (int)Step + 1;
    [ObservableProperty] private StepState _state;
}

/// <summary>A serial port in the "Connect your board" list.</summary>
public sealed class DeviceItem
{
    public DeviceItem(SerialDeviceCandidate candidate, bool remembered)
    {
        Candidate = candidate;
        IsRemembered = remembered;
        string name = candidate.FriendlyName;
        int paren = name.LastIndexOf(" (", StringComparison.Ordinal);
        Title = paren > 0 && name.EndsWith(")", StringComparison.Ordinal) ? name[..paren] : name;
    }

    public SerialDeviceCandidate Candidate { get; }
    public string Title { get; }
    public string Port => Candidate.PortName;
    public bool IsSimulated => Candidate.PortName == "SIMULATED";
    public string BridgeText => IsSimulated ? "No hardware needed" : HelpText.BridgeName(Candidate.Bridge);
    public bool IsLikelyEsp32 => Candidate.IsLikelyEsp32 && !HasDriverProblem;
    public bool HasDriverProblem => Candidate.DriverErrorCode is not null;
    public string? DriverUrl => HelpText.DriverUrl(Candidate.Bridge);
    public bool HasDriverUrl => DriverUrl is not null;
    public bool IsRemembered { get; }

    public string DriverProblemText =>
        $"Windows reports a problem with this device's driver (code {Candidate.DriverErrorCode}). " +
        (DriverUrl is null
            ? "Install the USB driver from your board's maker, then unplug and replug the board."
            : $"Install the {HelpText.BridgeName(Candidate.Bridge)} driver, then unplug and replug the board.");
}

/// <summary>A starting profile option.</summary>
public sealed class ProfileCard(MappingProfile profile)
{
    public MappingProfile Profile { get; } = profile;
    public Guid Id => Profile.Id;
    public string Name => Profile.Name;
    public string Description => Profile.Description ?? DescribeDefault(Profile);
    public bool IsTemplate => Profile.IsBuiltIn;

    public string Symbol => Profile.Name.Contains("pad", StringComparison.OrdinalIgnoreCase) ? "XboxController24"
        : Profile.Mouse.Target == MouseMotionTarget.Gyro ? "Cursor24"
        : Profile.Mouse.Target == MouseMotionTarget.None ? "Keyboard24"
        : "KeyboardMouse16";

    private static string DescribeDefault(MappingProfile p) => p.Mouse.Target switch
    {
        MouseMotionTarget.Gyro => "Mouse movement becomes motion aiming.",
        MouseMotionTarget.None => "Keyboard only.",
        _ => $"{p.Bindings.Count} keys mapped; the mouse moves the {(p.Mouse.Target == MouseMotionTarget.LeftStick ? "left" : "right")} stick.",
    };
}
