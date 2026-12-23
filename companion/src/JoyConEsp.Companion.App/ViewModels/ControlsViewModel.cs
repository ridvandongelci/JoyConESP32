using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.App.ViewModels.Controls;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Switch;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.ViewModels;

/// <summary>
/// Controls page: choose the active profile and edit what each key, mouse button and gamepad button
/// does on the Switch, plus mouse aiming, stick feel and gamepad options. Edits auto-save and apply
/// live. Built-in templates are read-only: "Duplicate" makes an editable copy.
/// </summary>
public sealed partial class ControlsViewModel : ObservableObject, IPageViewModel, IBindingHost
{
    private const string ProfileFilter = "JoyConESP profile (*.json)|*.json";

    private readonly ProfileManager _profiles;
    private readonly IProfileStore _store;
    private readonly IDongleManager _dongle;
    private readonly ListenOverlayViewModel _listen;
    private readonly IDialogService _dialogs;
    private readonly INotificationService _notify;
    private readonly IUiDispatcher _ui;
    private readonly ILogger<ControlsViewModel> _log;
    private readonly IInputEngine _engine;
    private bool _syncing;

    public ControlsViewModel(ProfileManager profiles, IProfileStore store, ProfileEditSession session, IDongleManager dongle, ListenOverlayViewModel listen,
        IDialogService dialogs, INotificationService notify, IUiDispatcher ui, IInputEngine engine, ILogger<ControlsViewModel> log)
    {
        _engine = engine;
        _profiles = profiles;
        _store = store;
        _dongle = dongle;
        _listen = listen;
        _dialogs = dialogs;
        _notify = notify;
        _ui = ui;
        _log = log;
        Session = session; // shared with the Macros page, so both edit the same working copy
        _profiles.ActiveChanged += (_, _) => _ui.Post(() => _ = SyncToActiveAsync());
        _store.Changed += (_, _) => _ui.Post(RefreshProfileList);
        _engine.GamepadsChanged += (_, _) => _ui.Post(() => OnPropertyChanged(nameof(GamepadStatus)));
    }

    public ProfileEditSession Session { get; }

    public ObservableCollection<MappingProfile> Profiles { get; } = [];

    [ObservableProperty] private MappingProfile? _selectedProfile;

    public ObservableCollection<BindingRow> ButtonRows { get; } = [];

    public ObservableCollection<BindingRow> LeftStickRows { get; } = [];

    public ObservableCollection<BindingRow> RightStickRows { get; } = [];

    public ObservableCollection<BindingRow> ActionRows { get; } = [];

    public ObservableCollection<BindingRow> MacroRows { get; } = [];

    public bool HasMacros => MacroRows.Count > 0;

    public bool IsReadOnly => Session.IsReadOnly;

    public bool CanEdit => !Session.IsReadOnly;

    public string ProfileDescription => Session.Profile?.Description ?? "";

    public static IReadOnlyList<MouseMotionTarget> MouseTargets { get; } = Enum.GetValues<MouseMotionTarget>();

    // ----- mouse -----
    public MouseMotionTarget MouseTarget
    {
        get => Session.Profile?.Mouse.Target ?? MouseMotionTarget.None;
        set => Edit(p => p.Mouse.Target = value);
    }

    public double MouseSensitivity
    {
        get => Session.Profile?.Mouse.Sensitivity ?? 1;
        set => Edit(p => p.Mouse.Sensitivity = (float)Math.Round(value, 2));
    }

    public double MouseSmoothing
    {
        get => Session.Profile?.Mouse.Smoothing ?? 0;
        set => Edit(p => p.Mouse.Smoothing = (float)Math.Round(value, 2));
    }

    public double MouseAntiDeadzone
    {
        get => Session.Profile?.Mouse.AntiDeadzone ?? 0;
        set => Edit(p => p.Mouse.AntiDeadzone = (float)Math.Round(value, 2));
    }

    public double MouseExponent
    {
        get => Session.Profile?.Mouse.Exponent ?? 1;
        set => Edit(p => p.Mouse.Exponent = (float)Math.Round(value, 2));
    }

    public bool MouseInvertX
    {
        get => Session.Profile?.Mouse.InvertX ?? false;
        set => Edit(p => p.Mouse.InvertX = value);
    }

    public bool MouseInvertY
    {
        get => Session.Profile?.Mouse.InvertY ?? false;
        set => Edit(p => p.Mouse.InvertY = value);
    }

    public bool MouseUsesStick => MouseTarget is MouseMotionTarget.LeftStick or MouseMotionTarget.RightStick;

    // ----- sticks -----
    public double WalkSpeed
    {
        get => Session.Profile?.Sticks.ModifierScale ?? 0.5;
        set => Edit(p => p.Sticks.ModifierScale = (float)Math.Round(value, 2));
    }

    public bool NormalizeDiagonals
    {
        get => Session.Profile?.Sticks.NormalizeDiagonals ?? true;
        set => Edit(p => p.Sticks.NormalizeDiagonals = value);
    }

    public double StickRampMs
    {
        get => Session.Profile?.Sticks.RampMs ?? 0;
        set => Edit(p => p.Sticks.RampMs = (int)Math.Round(value));
    }

    // ----- gamepad -----
    /// <summary>Which pads are connected, for the Gamepad tab.</summary>
    public string GamepadStatus
    {
        get
        {
            var pads = _engine.GetGamepads();
            return pads.Count switch
            {
                0 => "No gamepad found. Connect one by USB or Bluetooth; it shows up here within a few seconds.",
                1 => $"Connected: {pads[0].Name}",
                _ => $"Connected: {string.Join(", ", pads.Select(p => p.Name))}. The one you used last is the one that plays.",
            };
        }
    }

    public bool GamepadEnabled
    {
        get => Session.Profile?.Gamepad.Enabled ?? true;
        set => Edit(p => p.Gamepad.Enabled = value);
    }

    public bool GamepadMatchPositions
    {
        get => Session.Profile?.Gamepad.MatchButtonPositions ?? true;
        set => Edit(p => p.Gamepad.MatchButtonPositions = value);
    }

    public bool GamepadRumble
    {
        get => Session.Profile?.Gamepad.Rumble ?? true;
        set => Edit(p => p.Gamepad.Rumble = value);
    }

    public double GamepadRumbleStrength
    {
        get => Session.Profile?.Gamepad.RumbleStrength ?? 1;
        set => Edit(p => p.Gamepad.RumbleStrength = (float)Math.Round(value, 2));
    }

    public double GamepadDeadzone
    {
        get => Session.Profile?.Gamepad.StickDeadzone ?? 0.12;
        set => Edit(p => p.Gamepad.StickDeadzone = (float)Math.Round(value, 2));
    }

    public void OnNavigatedTo() => _ = ShowAsync();

    private async Task ShowAsync()
    {
        await SyncToActiveAsync().ConfigureAwait(true);
        Rebuild(); // the Macros page may have changed the shared working copy
    }

    public void OnNavigatedFrom() => _ = Session.FlushAsync();

    private void RefreshProfileList()
    {
        _syncing = true;
        try
        {
            Profiles.Clear();
            foreach (var p in _store.Profiles.OrderBy(p => p.IsBuiltIn).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                Profiles.Add(p);
            }

            SelectedProfile = Profiles.FirstOrDefault(p => p.Id == _profiles.Active.Id);
        }
        finally
        {
            _syncing = false;
        }
    }

    private async Task SyncToActiveAsync()
    {
        var active = _profiles.Active;
        RefreshProfileList();
        if (Session.Profile?.Id == active.Id) return; // our own save coming back: keep the working copy
        await Session.LoadAsync(_store.Profiles.FirstOrDefault(p => p.Id == active.Id) ?? active).ConfigureAwait(true);
        Rebuild();
    }

    partial void OnSelectedProfileChanged(MappingProfile? value)
    {
        if (_syncing || value is null || value.Id == _profiles.Active.Id) return;
        _ = ActivateAsync(value.Id);
    }

    private async Task ActivateAsync(Guid id)
    {
        try
        {
            await Session.FlushAsync().ConfigureAwait(true);
            await _profiles.ActivateAsync(id).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Activating profile failed");
            _notify.Notify("Couldn't switch profile", HelpText.ForException(ex), NotifyKind.Error);
        }
    }

    private void Edit(Action<MappingProfile> change, bool rebuild = false)
    {
        if (Session.Profile is not { } p || Session.IsReadOnly) return;
        change(p);
        Session.MarkChanged();
        if (rebuild) Rebuild();
        else RaiseSettingProperties();
    }

    private void RaiseSettingProperties()
    {
        foreach (var name in new[]
                 {
                     nameof(MouseTarget), nameof(MouseSensitivity), nameof(MouseSmoothing), nameof(MouseAntiDeadzone), nameof(MouseExponent),
                     nameof(MouseInvertX), nameof(MouseInvertY), nameof(MouseUsesStick), nameof(WalkSpeed), nameof(NormalizeDiagonals),
                     nameof(StickRampMs), nameof(GamepadEnabled), nameof(GamepadMatchPositions), nameof(GamepadRumble),
                     nameof(GamepadRumbleStrength), nameof(GamepadDeadzone), nameof(IsReadOnly), nameof(CanEdit), nameof(ProfileDescription),
                 })
        {
            OnPropertyChanged(name);
        }
    }

    /// <summary>Rebuilds every row from the working copy (after load or a binding change).</summary>
    private void Rebuild()
    {
        var profile = Session.Profile;
        ButtonRows.Clear();
        LeftStickRows.Clear();
        RightStickRows.Clear();
        ActionRows.Clear();
        MacroRows.Clear();
        if (profile is not null)
        {
            var type = _dongle.Info?.ControllerType ?? ControllerType.Pro;
            foreach (var b in ButtonOrder.For(type))
            {
                ButtonRows.Add(Row(profile, BindingTarget.ForButton(b), ButtonOrder.LongLabel(b)));
            }

            foreach (var d in Enum.GetValues<StickDirection>())
            {
                LeftStickRows.Add(Row(profile, BindingTarget.ForStick(StickSide.Left, d), d.ToString()));
                RightStickRows.Add(Row(profile, BindingTarget.ForStick(StickSide.Right, d), d.ToString()));
            }

            foreach (var a in Enum.GetValues<EngineAction>().Where(a => a != EngineAction.None))
            {
                ActionRows.Add(Row(profile, BindingTarget.ForAction(a), TargetText.ActionName(a), TargetText.ActionHint(a)));
            }

            foreach (var m in profile.Macros)
            {
                MacroRows.Add(Row(profile, BindingTarget.ForMacro(m.Id), m.Name, $"{m.Steps.Count} steps · {m.PlayMode}"));
            }
        }

        OnPropertyChanged(nameof(HasMacros));
        RaiseSettingProperties();
        DeleteProfileCommand.NotifyCanExecuteChanged();
        RenameProfileCommand.NotifyCanExecuteChanged();
    }

    private BindingRow Row(MappingProfile profile, BindingTarget target, string title, string? subtitle = null)
    {
        var row = new BindingRow(this, target, title, subtitle);
        foreach (var b in profile.Bindings.Where(b => TargetText.Same(b.Target, target)))
        {
            var others = profile.Bindings
                .Where(o => o.Source == b.Source && !TargetText.Same(o.Target, target))
                .Select(o => TargetText.Describe(o.Target, profile))
                .Distinct()
                .ToList();
            row.Chips.Add(new BindingChip(this, b, others.Count == 0 ? null : string.Join(", ", others)));
        }

        row.NotifyChipsChanged();
        return row;
    }

    // ----- IBindingHost -----
    public async Task AddBindingAsync(BindingRow row)
    {
        if (Session.Profile is not { } profile) return;
        if (Session.IsReadOnly)
        {
            await OfferDuplicateAsync().ConfigureAwait(true);
            return;
        }

        var source = await _listen.ListenForInputAsync($"Bind {TargetText.Describe(row.Target, profile)}").ConfigureAwait(true);
        if (source is null) return;
        if (profile.Bindings.Any(b => b.Source == source && TargetText.Same(b.Target, row.Target))) return; // already there

        var binding = new Binding { Source = source, Target = row.Target.Clone() };
        Edit(p => p.Bindings.Add(binding), rebuild: true);
    }

    public void RemoveBinding(BindingChip chip) =>
        Edit(p => p.Bindings.RemoveAll(b => b.Id == chip.Binding.Id), rebuild: true);

    public void SetMode(BindingChip chip, BindingMode mode, int turboHz) => Edit(p =>
    {
        var b = p.Bindings.FirstOrDefault(x => x.Id == chip.Binding.Id);
        if (b is null) return;
        b.Mode = mode;
        b.TurboHz = Math.Clamp(turboHz, 1, 30);
    }, rebuild: true);

    // ----- profile commands -----
    private async Task OfferDuplicateAsync()
    {
        bool ok = await _dialogs.ConfirmAsync("This is a built-in template",
            "Built-in profiles can't be changed, so updates can improve them. Make your own copy to customise it?",
            "Make a copy", "Cancel").ConfigureAwait(true);
        if (ok) await DuplicateProfileAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task NewProfileAsync()
    {
        var name = await _dialogs.PromptAsync("New profile", "Name", "My profile", ValidateName).ConfigureAwait(true);
        if (name is null) return;
        await RunAsync("Couldn't create the profile", async () =>
        {
            var profile = new MappingProfile { Name = name.Trim() };
            await _store.SaveAsync(profile).ConfigureAwait(true);
            await _profiles.ActivateAsync(profile.Id).ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DuplicateProfileAsync()
    {
        if (Session.Profile is not { } current) return;
        var name = await _dialogs.PromptAsync("Duplicate profile", "Name of the copy", current.Name + " (copy)", ValidateName).ConfigureAwait(true);
        if (name is null) return;
        await RunAsync("Couldn't duplicate the profile", async () =>
        {
            await Session.FlushAsync().ConfigureAwait(true);
            var copy = _store.Duplicate(_store.GetOrDefault(current.Id), name.Trim());
            await _store.SaveAsync(copy).ConfigureAwait(true);
            await _profiles.ActivateAsync(copy.Id).ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    private bool CanChangeProfile() => Session.Profile is { IsBuiltIn: false };

    [RelayCommand(CanExecute = nameof(CanChangeProfile))]
    private async Task RenameProfileAsync()
    {
        if (Session.Profile is not { } current) return;
        var name = await _dialogs.PromptAsync("Rename profile", "Name", current.Name, ValidateName).ConfigureAwait(true);
        if (name is null) return;
        Edit(p => p.Name = name.Trim());
        await Session.FlushAsync().ConfigureAwait(true);
        RefreshProfileList();
    }

    [RelayCommand(CanExecute = nameof(CanChangeProfile))]
    private async Task DeleteProfileAsync()
    {
        if (Session.Profile is not { IsBuiltIn: false } current) return;
        bool ok = await _dialogs.ConfirmAsync("Delete profile?", $"“{current.Name}” and its macros will be deleted. Export it first to keep a copy.",
            "Delete", "Cancel", destructive: true).ConfigureAwait(true);
        if (!ok) return;
        await RunAsync("Couldn't delete the profile", () => _store.DeleteAsync(current.Id)).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ImportProfileAsync()
    {
        var files = _dialogs.PickFiles("Import profile", ProfileFilter, multiple: false);
        if (files.Length == 0) return;
        await RunAsync("Couldn't import the profile", async () =>
        {
            var imported = await _store.ImportAsync(files[0]).ConfigureAwait(true);
            await _profiles.ActivateAsync(imported.Id).ConfigureAwait(true);
            _notify.Notify("Profile imported", $"“{imported.Name}” is now active.", NotifyKind.Success);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ExportProfileAsync()
    {
        if (Session.Profile is not { } current) return;
        var path = _dialogs.PickSaveFile("Export profile", ProfileFilter, SafeFileName(current.Name) + ".json");
        if (path is null) return;
        await RunAsync("Couldn't export the profile", async () =>
        {
            await Session.FlushAsync().ConfigureAwait(true);
            await _store.ExportAsync(current.Id, path).ConfigureAwait(true);
            _notify.Notify("Profile exported", "Share the file; others can import it on their Controls page.", NotifyKind.Success,
                onClick: () => AppInfo.RevealInExplorer(path));
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ClearAllBindingsAsync()
    {
        if (Session.IsReadOnly || Session.Profile is null) return;
        bool ok = await _dialogs.ConfirmAsync("Clear all bindings?", "Every key, mouse and gamepad binding in this profile is removed. Macros are kept.",
            "Clear", "Cancel", destructive: true).ConfigureAwait(true);
        if (ok) Edit(p => p.Bindings.Clear(), rebuild: true);
    }

    private string? ValidateName(string name)
    {
        var n = name.Trim();
        if (n.Length == 0) return "Enter a name.";
        if (n.Length > 60) return "Use 60 characters or fewer.";
        return _store.Profiles.Any(p => p.Id != Session.Profile?.Id && string.Equals(p.Name, n, StringComparison.CurrentCultureIgnoreCase))
            ? "A profile with this name already exists."
            : null;
    }

    private async Task RunAsync(string title, Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "{Title}", title);
            await _dialogs.ShowErrorAsync(title, HelpText.ForException(ex), ex.ToString()).ConfigureAwait(true);
        }

        RefreshProfileList();
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return clean.Length == 0 ? "profile" : clean;
    }
}
