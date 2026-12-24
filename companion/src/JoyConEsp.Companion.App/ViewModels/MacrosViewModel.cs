using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Switch;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.ViewModels;

/// <summary>
/// Macros page: record button sequences from live input (or build them step by step), tune timing,
/// test them on the Switch, and bind them to a key on the Controls page. Macros belong to the active
/// profile and share its working copy with the Controls page (<see cref="ProfileEditSession"/>).
/// </summary>
public sealed partial class MacrosViewModel : ObservableObject, IPageViewModel
{
    private readonly ProfileManager _profiles;
    private readonly IInputEngine _engine;
    private readonly IDialogService _dialogs;
    private readonly INotificationService _notify;
    private readonly IAppShell _shell;
    private readonly ListenOverlayViewModel _listen;
    private readonly ILogger<MacrosViewModel> _log;
    private readonly LicenceService _licence;

    /// <summary>True when the connected board has no licence for Macros: shows the Pro banner.</summary>
    [ObservableProperty] private bool _showProNotice;

    private void RefreshProNotice() =>
        ShowProNotice = _licence.State != LicenceState.NoBoard && !_licence.Has(Firmware.Licensing.LicensedFeature.Macros);

    [RelayCommand]
    private void OpenLicence() => _licence.ShowLicencePage();
    private readonly DispatcherTimer _recordTimer;
    private DateTime _recordStarted;

    public MacrosViewModel(ProfileManager profiles, ProfileEditSession session, IInputEngine engine, IDialogService dialogs,
        INotificationService notify, IAppShell shell, ListenOverlayViewModel listen, IUiDispatcher ui, LicenceService licence, ILogger<MacrosViewModel> log)
    {
        _licence = licence;
        _licence.Changed += (_, _) => ui.Post(RefreshProNotice);
        RefreshProNotice();
        _listen = listen;
        _profiles = profiles;
        Session = session;
        _engine = engine;
        _dialogs = dialogs;
        _notify = notify;
        _shell = shell;
        _log = log;
        _recordTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _recordTimer.Tick += (_, _) => RecordingText = $"Recording… {(DateTime.UtcNow - _recordStarted).TotalSeconds:0.0} s";
        _profiles.ActiveChanged += (_, _) => ui.Post(() => _ = ShowAsync());
    }

    public ProfileEditSession Session { get; }

    public ObservableCollection<MacroDefinition> Macros { get; } = [];

    public ObservableCollection<MacroStepItem> Steps { get; } = [];

    [ObservableProperty] private MacroDefinition? _selectedMacro;
    [ObservableProperty] private bool _isRecording;
    [ObservableProperty] private string _recordingText = "";
    [ObservableProperty] private SwitchButton _newStepButton = SwitchButton.A;
    [ObservableProperty] private int _newStepDuration = 100;

    public static IReadOnlyList<MacroPlayMode> PlayModes { get; } = Enum.GetValues<MacroPlayMode>();

    public static IReadOnlyList<SwitchButton> StepButtons => ButtonOrder.All;

    public string ProfileName => Session.Profile?.Name ?? "";

    public bool IsReadOnly => Session.IsReadOnly;

    public bool CanEdit => !Session.IsReadOnly;

    public bool HasSelection => SelectedMacro is not null;

    public bool HasMacros => Macros.Count > 0;

    public string MacroName
    {
        get => SelectedMacro?.Name ?? "";
        set
        {
            if (SelectedMacro is null || string.IsNullOrWhiteSpace(value) || value == SelectedMacro.Name) return;
            SelectedMacro.Name = value.Trim();
            Changed();
            RefreshMacroList();
        }
    }

    public MacroPlayMode PlayMode
    {
        get => SelectedMacro?.PlayMode ?? MacroPlayMode.Once;
        set
        {
            if (SelectedMacro is null) return;
            SelectedMacro.PlayMode = value;
            Changed();
        }
    }

    public int Repeat
    {
        get => SelectedMacro?.Repeat ?? 1;
        set
        {
            if (SelectedMacro is null) return;
            SelectedMacro.Repeat = Math.Clamp(value, 0, 999);
            Changed();
        }
    }

    public string TotalText => SelectedMacro is { } m
        ? $"{m.Steps.Count} steps · {m.Steps.Sum(s => s.DurationMs) / 1000.0:0.00} s" + (m.Repeat == 0 ? " · repeats until stopped" : m.Repeat > 1 ? $" · ×{m.Repeat}" : "")
        : "";

    public void OnNavigatedTo() => _ = ShowAsync();

    public void OnNavigatedFrom()
    {
        if (IsRecording) StopRecording();
        _ = Session.FlushAsync();
    }

    private async Task ShowAsync()
    {
        var active = _profiles.Active;
        if (Session.Profile?.Id != active.Id) await Session.LoadAsync(active).ConfigureAwait(true);
        RefreshMacroList();
        RaiseAll();
    }

    private void RefreshMacroList()
    {
        var selectedId = SelectedMacro?.Id;
        Macros.Clear();
        foreach (var m in Session.Profile?.Macros ?? []) Macros.Add(m);
        SelectedMacro = Macros.FirstOrDefault(m => m.Id == selectedId) ?? Macros.FirstOrDefault();
        OnPropertyChanged(nameof(HasMacros));
    }

    partial void OnSelectedMacroChanged(MacroDefinition? value)
    {
        RefreshSteps();
        RaiseAll();
    }

    private void RefreshSteps()
    {
        Steps.Clear();
        if (SelectedMacro is null) return;
        for (int i = 0; i < SelectedMacro.Steps.Count; i++) Steps.Add(new MacroStepItem(this, SelectedMacro.Steps[i], i + 1));
        OnPropertyChanged(nameof(TotalText));
    }

    private void RaiseAll()
    {
        foreach (var n in new[] { nameof(MacroName), nameof(PlayMode), nameof(Repeat), nameof(TotalText), nameof(HasSelection), nameof(IsReadOnly), nameof(CanEdit), nameof(ProfileName), nameof(BoundKeysText) })
        {
            OnPropertyChanged(n);
        }
    }

    private void Changed()
    {
        Session.MarkChanged();
        OnPropertyChanged(nameof(TotalText));
    }

    internal void StepChanged() => Changed();

    internal void RemoveStep(MacroStepItem item)
    {
        if (SelectedMacro is null || IsReadOnly) return;
        SelectedMacro.Steps.Remove(item.Step);
        Changed();
        RefreshSteps();
    }

    internal void MoveStep(MacroStepItem item, int delta)
    {
        if (SelectedMacro is null || IsReadOnly) return;
        var list = SelectedMacro.Steps;
        int i = list.IndexOf(item.Step);
        int j = i + delta;
        if (i < 0 || j < 0 || j >= list.Count) return;
        (list[i], list[j]) = (list[j], list[i]);
        Changed();
        RefreshSteps();
    }

    private async Task<bool> EnsureEditableAsync()
    {
        if (Session.Profile is null) return false;
        if (!Session.IsReadOnly) return true;
        bool go = await _dialogs.ConfirmAsync("This is a built-in template",
            "Macros are saved in your own profiles. Make a copy of this profile on the Controls page first.",
            "Open Controls", "Cancel").ConfigureAwait(true);
        if (go) _shell.Navigate(AppPage.Controls);
        return false;
    }

    [RelayCommand]
    private async Task NewMacroAsync()
    {
        if (!await EnsureEditableAsync().ConfigureAwait(true)) return;
        var name = await _dialogs.PromptAsync("New macro", "Name", $"Macro {Session.Profile!.Macros.Count + 1}",
            v => string.IsNullOrWhiteSpace(v) ? "Enter a name." : null).ConfigureAwait(true);
        if (name is null) return;
        var macro = new MacroDefinition { Name = name.Trim() };
        Session.Profile!.Macros.Add(macro);
        Changed();
        RefreshMacroList();
        SelectedMacro = macro;
    }

    [RelayCommand]
    private async Task DeleteMacroAsync()
    {
        if (SelectedMacro is not { } macro || !await EnsureEditableAsync().ConfigureAwait(true)) return;
        bool ok = await _dialogs.ConfirmAsync("Delete macro?", $"“{macro.Name}” and any keys bound to it are removed.", "Delete", "Cancel", destructive: true).ConfigureAwait(true);
        if (!ok) return;
        Session.Profile!.Macros.Remove(macro);
        Session.Profile.Bindings.RemoveAll(b => b.Target.Kind == TargetKind.Macro && b.Target.MacroId == macro.Id);
        Changed();
        SelectedMacro = null;
        RefreshMacroList();
    }

    [RelayCommand]
    private async Task ToggleRecordingAsync()
    {
        if (IsRecording)
        {
            StopRecording();
            return;
        }

        if (!await EnsureEditableAsync().ConfigureAwait(true)) return;
        if (SelectedMacro is null)
        {
            var macro = new MacroDefinition { Name = $"Macro {Session.Profile!.Macros.Count + 1}" };
            Session.Profile.Macros.Add(macro);
            RefreshMacroList();
            SelectedMacro = macro;
        }
        else if (SelectedMacro.Steps.Count > 0)
        {
            bool replace = await _dialogs.ConfirmAsync("Record over this macro?", "The new recording replaces its current steps.", "Record", "Cancel").ConfigureAwait(true);
            if (!replace) return;
        }

        _engine.StartMacroRecording();
        _recordStarted = DateTime.UtcNow;
        IsRecording = true;
        RecordingText = "Recording…";
        _recordTimer.Start();
        if (!_engine.CaptureEnabled)
        {
            _notify.Notify("Recording", "Turn capture on to record keyboard and mouse moves; gamepad moves are recorded either way. Click Stop when you're done.");
        }
    }

    private void StopRecording()
    {
        _recordTimer.Stop();
        IsRecording = false;
        RecordingText = "";
        var steps = _engine.StopMacroRecording();
        if (SelectedMacro is null) return;
        if (steps.Count == 0)
        {
            _notify.Notify("Nothing recorded", "No buttons or sticks moved while recording. Is capture on?", NotifyKind.Warning);
            return;
        }

        SelectedMacro.Steps = [.. steps];
        Changed();
        RefreshSteps();
        _log.LogInformation("Recorded {Count} macro steps", steps.Count);
    }

    [RelayCommand]
    private async Task AddStepAsync()
    {
        if (SelectedMacro is null || !await EnsureEditableAsync().ConfigureAwait(true)) return;
        SelectedMacro.Steps.Add(new MacroStep { Buttons = NewStepButton, DurationMs = Math.Clamp(NewStepDuration, 10, 60_000) });
        SelectedMacro.Steps.Add(new MacroStep { DurationMs = 50 }); // release, so repeated presses register
        Changed();
        RefreshSteps();
    }

    [RelayCommand]
    private async Task AddPauseAsync()
    {
        if (SelectedMacro is null || !await EnsureEditableAsync().ConfigureAwait(true)) return;
        SelectedMacro.Steps.Add(new MacroStep { DurationMs = Math.Clamp(NewStepDuration, 10, 60_000) });
        Changed();
        RefreshSteps();
    }

    [RelayCommand]
    private async Task TestAsync()
    {
        if (SelectedMacro is not { } macro) return;
        await Session.FlushAsync().ConfigureAwait(true); // the engine plays the saved copy
        _engine.PlayMacro(macro.Id);
    }

    [RelayCommand]
    private void StopAll() => _engine.StopAllMacros();

    /// <summary>The inputs that play the selected macro, for example "F1, Mouse button 4"; empty if none.</summary>
    public string BoundKeysText
    {
        get
        {
            if (SelectedMacro is not { } macro || Session.Profile is not { } profile) return "";
            var keys = profile.Bindings
                .Where(b => b.Target.Kind == TargetKind.Macro && b.Target.MacroId == macro.Id)
                .Select(b => InputNames.Describe(b.Source))
                .Distinct()
                .ToList();
            return keys.Count == 0 ? "Not bound to a key yet" : "Plays on " + string.Join(", ", keys);
        }
    }

    [RelayCommand]
    private async Task BindToKeyAsync()
    {
        if (SelectedMacro is not { } macro || !await EnsureEditableAsync().ConfigureAwait(true)) return;
        var source = await _listen.ListenForInputAsync($"Bind {macro.Name}").ConfigureAwait(true);
        if (source is null || Session.Profile is not { } profile || !ReferenceEquals(SelectedMacro, macro)) return;
        bool exists = profile.Bindings.Any(b => b.Source == source && b.Target.Kind == TargetKind.Macro && b.Target.MacroId == macro.Id);
        if (!exists)
        {
            profile.Bindings.Add(new Binding { Source = source, Target = BindingTarget.ForMacro(macro.Id) });
            Changed();
        }
        OnPropertyChanged(nameof(BoundKeysText));
        _notify.Notify("Macro bound", $"{InputNames.Describe(source)} plays {macro.Name} while capture is on.", NotifyKind.Success);
    }
}

/// <summary>One step of the selected macro.</summary>
public sealed partial class MacroStepItem : ObservableObject
{
    private readonly MacrosViewModel _owner;

    public MacroStepItem(MacrosViewModel owner, MacroStep step, int number)
    {
        _owner = owner;
        Step = step;
        Number = number;
    }

    public MacroStep Step { get; }

    public int Number { get; }

    public string Description
    {
        get
        {
            var parts = new List<string>();
            if (Step.Buttons != SwitchButton.None)
            {
                parts.Add(string.Join(" + ", ButtonOrder.All.Where(b => Step.Buttons.HasFlag(b)).Select(SwitchButtonInfo.Label)));
            }

            if (Step.LeftStick is { } l) parts.Add($"Left stick {Direction(l)}");
            if (Step.RightStick is { } r) parts.Add($"Right stick {Direction(r)}");
            return parts.Count == 0 ? "Nothing pressed (pause)" : string.Join(", ", parts);
        }
    }

    public int DurationMs
    {
        get => Step.DurationMs;
        set
        {
            int v = Math.Clamp(value, 10, 60_000);
            if (v == Step.DurationMs) return;
            Step.DurationMs = v;
            OnPropertyChanged();
            _owner.StepChanged();
        }
    }

    [RelayCommand]
    private void Remove() => _owner.RemoveStep(this);

    [RelayCommand]
    private void MoveUp() => _owner.MoveStep(this, -1);

    [RelayCommand]
    private void MoveDown() => _owner.MoveStep(this, +1);

    private static string Direction(StickVector v)
    {
        double angle = Math.Atan2(v.Y, v.X) * 180 / Math.PI;
        string dir = angle switch
        {
            >= -22.5 and < 22.5 => "right",
            >= 22.5 and < 67.5 => "up-right",
            >= 67.5 and < 112.5 => "up",
            >= 112.5 and < 157.5 => "up-left",
            >= -67.5 and < -22.5 => "down-right",
            >= -112.5 and < -67.5 => "down",
            >= -157.5 and < -112.5 => "down-left",
            _ => "left",
        };
        double amount = Math.Min(1, Math.Sqrt((v.X * v.X) + (v.Y * v.Y)));
        return $"{dir} {amount:P0}";
    }
}
