using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.Input;

namespace JoyConEsp.Companion.App.ViewModels.Controls;

/// <summary>What the binding rows call back into (the page view model).</summary>
public interface IBindingHost
{
    bool IsReadOnly { get; }

    Task AddBindingAsync(BindingRow row);

    void RemoveBinding(BindingChip chip);

    void SetMode(BindingChip chip, BindingMode mode, int turboHz);
}

/// <summary>One target (a Switch button, a stick direction, an action) and the inputs bound to it.</summary>
public sealed partial class BindingRow : ObservableObject
{
    private readonly IBindingHost _host;

    public BindingRow(IBindingHost host, BindingTarget target, string title, string? subtitle = null)
    {
        _host = host;
        Target = target;
        Title = title;
        Subtitle = subtitle;
    }

    public BindingTarget Target { get; }

    public string Title { get; }

    public string? Subtitle { get; }

    public ObservableCollection<BindingChip> Chips { get; } = [];

    public bool IsEmpty => Chips.Count == 0;

    public void NotifyChipsChanged() => OnPropertyChanged(nameof(IsEmpty));

    [RelayCommand]
    private Task AddAsync() => _host.AddBindingAsync(this);
}

/// <summary>One bound input shown as a chip ("W", "Left click · Turbo 10 Hz").</summary>
public sealed partial class BindingChip : ObservableObject
{
    private readonly IBindingHost _host;

    public BindingChip(IBindingHost host, Binding binding, string? conflictText)
    {
        _host = host;
        Binding = binding;
        ConflictText = conflictText;
    }

    public Binding Binding { get; }

    public string SourceText => InputNames.Describe(Binding.Source);

    public BindingMode Mode => Binding.Mode;

    public bool IsHold => Binding.Mode == BindingMode.Hold;

    public bool IsToggle => Binding.Mode == BindingMode.Toggle;

    public bool IsTurbo => Binding.Mode == BindingMode.Turbo;

    public string? ModeText => Binding.Mode switch
    {
        BindingMode.Toggle => "Toggle",
        BindingMode.Turbo => $"Turbo {Binding.TurboHz} Hz",
        _ => null,
    };

    /// <summary>Other targets the same input also presses, or null.</summary>
    public string? ConflictText { get; }

    public bool HasConflict => ConflictText is not null;

    public string ToolTipText => HasConflict
        ? $"{SourceText} also presses {ConflictText}. Both happen together. Click for options."
        : $"{SourceText}. Click for options.";

    public string AutomationName => $"{SourceText}{(ModeText is null ? "" : ", " + ModeText)}";

    [RelayCommand]
    private void Remove() => _host.RemoveBinding(this);

    [RelayCommand]
    private void SetHold() => _host.SetMode(this, BindingMode.Hold, Binding.TurboHz);

    [RelayCommand]
    private void SetToggle() => _host.SetMode(this, BindingMode.Toggle, Binding.TurboHz);

    [RelayCommand]
    private void SetTurbo(string? hz) =>
        _host.SetMode(this, BindingMode.Turbo, int.TryParse(hz, out int v) ? Math.Clamp(v, 1, 30) : 10);
}

/// <summary>Labels for binding targets.</summary>
public static class TargetText
{
    public static string Describe(BindingTarget t, MappingProfile? profile) => t.Kind switch
    {
        TargetKind.Button => ButtonOrder.LongLabel(t.Button),
        TargetKind.StickDirection => $"{t.Stick} stick {t.Direction.ToString().ToLowerInvariant()}",
        TargetKind.Macro => "macro “" + (profile?.Macros.FirstOrDefault(m => m.Id == t.MacroId)?.Name ?? "?") + "”",
        TargetKind.Action => ActionName(t.Action),
        _ => "?",
    };

    public static string ActionName(EngineAction a) => a switch
    {
        EngineAction.ToggleCapture => "Turn capture on/off",
        EngineAction.NextProfile => "Next profile",
        EngineAction.PreviousProfile => "Previous profile",
        EngineAction.ToggleAmiiboOnReader => "Tap / remove amiibo",
        EngineAction.StickModifier => "Walk (slower sticks while held)",
        EngineAction.RecenterGyro => "Recenter motion aim",
        EngineAction.ReleaseAll => "Release everything",
        _ => "Nothing",
    };

    public static string? ActionHint(EngineAction a) => a switch
    {
        EngineAction.ToggleCapture => "Works even while capturing. The global shortcut is set in Settings.",
        EngineAction.NextProfile or EngineAction.PreviousProfile => "Switch profiles mid-game.",
        EngineAction.ToggleAmiiboOnReader => "Uses the amiibo selected on the Amiibo page.",
        EngineAction.StickModifier => "Keyboard sticks move at the walk speed set on the Sticks tab.",
        EngineAction.RecenterGyro => "For mouse aiming with motion controls.",
        EngineAction.ReleaseAll => "Lets go of every button and stops running macros.",
        _ => null,
    };

    public static bool Same(BindingTarget a, BindingTarget b) => a.Kind == b.Kind && a.Kind switch
    {
        TargetKind.Button => a.Button == b.Button,
        TargetKind.StickDirection => a.Stick == b.Stick && a.Direction == b.Direction,
        TargetKind.Macro => a.MacroId == b.MacroId,
        TargetKind.Action => a.Action == b.Action,
        _ => false,
    };
}
