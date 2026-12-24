using JoyConEsp.Companion.Amiibo;
using JoyConEsp.Companion.Core.Connection;
using JoyConEsp.Companion.Core.Discovery;
using JoyConEsp.Companion.Core.Settings;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace JoyConEsp.Companion.Core.Tests.Settings;

public sealed class SettingsTests : IDisposable
{
    private readonly string _dir = TestUtil.TempDir();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void App_paths_use_the_roots_and_create_folders_lazily()
    {
        var paths = new AppPaths(Path.Combine(_dir, "data"), Path.Combine(_dir, "local"));
        Assert.False(Directory.Exists(Path.Combine(_dir, "data")));
        Assert.Equal(Path.Combine(_dir, "data", "settings.json"), paths.SettingsFile);
        Assert.False(Directory.Exists(Path.Combine(_dir, "data")));
        Assert.Equal(Path.Combine(_dir, "data", "amiibo"), paths.AmiiboDirectory);
        Assert.True(Directory.Exists(paths.AmiiboDirectory));
        Assert.Equal(Path.Combine(_dir, "data", "profiles"), paths.ProfilesDirectory);
        Assert.Equal(Path.Combine(_dir, "local", "logs"), paths.LogDirectory);
        Assert.Equal(Path.Combine(_dir, "local", "firmware"), paths.FirmwareCacheDirectory);
        Assert.True(Directory.Exists(paths.LogDirectory));
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "firmware"), paths.BundledFirmwareDirectory);
    }

    // These use a temporary base folder: the default AppPaths() would rename the real %AppData%\JoyConESP.

    [Fact]
    public void App_folder_is_espcon_on_a_fresh_install()
    {
        string baseDir = Path.Combine(_dir, "fresh");
        Assert.Equal(Path.Combine(baseDir, "ESPCon"), AppPaths.ResolveAppFolder(baseDir));
        Assert.False(Directory.Exists(Path.Combine(baseDir, "JoyConESP")));
    }

    [Fact]
    public void Old_joyconesp_folder_is_moved_to_espcon()
    {
        string baseDir = Path.Combine(_dir, "upgrade");
        Directory.CreateDirectory(Path.Combine(baseDir, "JoyConESP", "profiles"));
        File.WriteAllText(Path.Combine(baseDir, "JoyConESP", "settings.json"), "{}");
        File.WriteAllText(Path.Combine(baseDir, "JoyConESP", "profiles", "mine.json"), "{}");

        string folder = AppPaths.ResolveAppFolder(baseDir);

        Assert.Equal(Path.Combine(baseDir, "ESPCon"), folder);
        Assert.True(File.Exists(Path.Combine(folder, "settings.json")));
        Assert.True(File.Exists(Path.Combine(folder, "profiles", "mine.json")));
        Assert.False(Directory.Exists(Path.Combine(baseDir, "JoyConESP")));
        Assert.Contains(AppPaths.MigrationNotes, n => n.Contains(folder, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(folder, AppPaths.ResolveAppFolder(baseDir));
    }

    [Fact]
    public void Existing_espcon_folder_wins_and_the_old_one_is_left_alone()
    {
        string baseDir = Path.Combine(_dir, "both");
        Directory.CreateDirectory(Path.Combine(baseDir, "JoyConESP"));
        Directory.CreateDirectory(Path.Combine(baseDir, "ESPCon"));

        Assert.Equal(Path.Combine(baseDir, "ESPCon"), AppPaths.ResolveAppFolder(baseDir));
        Assert.True(Directory.Exists(Path.Combine(baseDir, "JoyConESP")));
    }

    [Fact]
    public void Old_folder_is_used_when_it_cannot_be_moved()
    {
        string baseDir = Path.Combine(_dir, "locked");
        string legacy = Path.Combine(baseDir, "JoyConESP");
        Directory.CreateDirectory(legacy);
        using (new FileStream(Path.Combine(legacy, "app.log"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(legacy, AppPaths.ResolveAppFolder(baseDir));
        }

        Assert.False(Directory.Exists(Path.Combine(baseDir, "ESPCon")));
    }

    [Fact]
    public async Task Round_trip()
    {
        string file = Path.Combine(_dir, "settings.json");
        var store = new JsonSettingsStore(file);
        await store.LoadAsync();
        Assert.False(store.Current.OnboardingCompleted);
        int saved = 0;
        store.Saved += (_, _) => saved++;

        Guid profile = Guid.NewGuid();
        await store.UpdateAsync(s =>
        {
            s.OnboardingCompleted = true;
            s.DongleAddress = "02:4A:43:45:53:50";
            s.Theme = AppTheme.Dark;
            s.ActiveProfileId = profile;
            s.Window = new WindowPlacement { Left = 10, Top = 20, Width = 800, Height = 600 };
        });
        Assert.Equal(1, saved);

        string json = File.ReadAllText(file);
        Assert.Contains("\"onboardingCompleted\": true", json, StringComparison.Ordinal);
        Assert.Contains("\"Dark\"", json, StringComparison.Ordinal);

        var again = new JsonSettingsStore(file);
        await again.LoadAsync();
        Assert.True(again.Current.OnboardingCompleted);
        Assert.Equal("02:4A:43:45:53:50", again.Current.DongleAddress);
        Assert.Equal(AppTheme.Dark, again.Current.Theme);
        Assert.Equal(profile, again.Current.ActiveProfileId);
        Assert.Equal(800, again.Current.Window!.Width);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public async Task Gamepad_stick_axes_round_trip()
    {
        string file = Path.Combine(_dir, "settings.json");
        var store = new JsonSettingsStore(file);
        await store.LoadAsync();
        Assert.Empty(store.Current.PadAxisLayouts);
        await store.UpdateAsync(s => s.PadAxisLayouts["ABCD:12EF"] = new PadAxisLayout
        {
            Name = "Generic pad",
            RightX = new PadAxisBinding(PadAxis.Z, false),
            RightY = new PadAxisBinding(PadAxis.Slider, true),
            Buttons = new() { [GamepadButton.Guide] = 17, [GamepadButton.A] = 1 },
        });

        string json = File.ReadAllText(file);
        Assert.Contains("\"ABCD:12EF\"", json, StringComparison.Ordinal); // keys aren't camel-cased
        Assert.Contains("\"Slider\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("isEmpty", json, StringComparison.Ordinal);

        var again = new JsonSettingsStore(file);
        await again.LoadAsync();
        var layout = again.Current.PadAxisLayouts["ABCD:12EF"];
        Assert.Equal("Generic pad", layout.Name);
        Assert.Null(layout.LeftX);
        Assert.Equal(new PadAxisBinding(PadAxis.Z, false), layout.RightX);
        Assert.Equal(new PadAxisBinding(PadAxis.Slider, true), layout.RightY);
        Assert.Contains("\"Guide\": 17", json, StringComparison.Ordinal);
        Assert.Equal(17, layout.Buttons![GamepadButton.Guide]);
        Assert.Equal(1, layout.Buttons[GamepadButton.A]);
    }

    [Fact]
    public async Task Corrupt_file_is_kept_aside_and_defaults_used()
    {
        string file = Path.Combine(_dir, "settings.json");
        File.WriteAllText(file, "{ \"onboardingCompleted\": tru");
        var store = new JsonSettingsStore(file);
        await store.LoadAsync();
        Assert.True(store.RecoveredFromCorruptFile);
        Assert.False(store.Current.OnboardingCompleted);
        Assert.False(File.Exists(file));
        Assert.Single(Directory.GetFiles(_dir, "settings.corrupt-*.json"));
        await store.SaveAsync();
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task File_with_utf8_bom_loads()
    {
        // Notepad and PowerShell's Set-Content -Encoding utf8 write a byte-order mark.
        string file = Path.Combine(_dir, "settings.json");
        File.WriteAllText(file, "{\"onboardingCompleted\": true, \"lastPortName\": \"COM4\"}", new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var store = new JsonSettingsStore(file);
        await store.LoadAsync();
        Assert.False(store.RecoveredFromCorruptFile);
        Assert.True(store.Current.OnboardingCompleted);
        Assert.Equal("COM4", store.Current.LastPortName);
    }

    [Fact]
    public async Task Unknown_properties_and_comments_are_tolerated()
    {
        string file = Path.Combine(_dir, "settings.json");
        File.WriteAllText(file, "{\n // a comment\n \"futureThing\": 5, \"theme\": \"Light\", \"autoConnect\": false, }");
        var store = new JsonSettingsStore(file);
        await store.LoadAsync();
        Assert.False(store.RecoveredFromCorruptFile);
        Assert.Equal(AppTheme.Light, store.Current.Theme);
        Assert.False(store.Current.AutoConnect);
    }

    [Fact]
    public async Task Concurrent_updates_are_serialised()
    {
        var store = new JsonSettingsStore(Path.Combine(_dir, "settings.json"));
        await store.LoadAsync();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => store.UpdateAsync(s => s.LastPortName = $"COM{i}")));
        var again = new JsonSettingsStore(Path.Combine(_dir, "settings.json"));
        await again.LoadAsync();
        Assert.StartsWith("COM", again.Current.LastPortName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Di_registration_resolves_everything()
    {
        var services = new ServiceCollection();
        services.AddCompanionCore(o =>
        {
            o.IncludeSimulatedDevice = true;
            o.DataDirectory = Path.Combine(_dir, "data");
            o.LocalDirectory = Path.Combine(_dir, "local");
        });

        await using ServiceProvider sp = services.BuildServiceProvider();
        IAppPaths paths = sp.GetRequiredService<IAppPaths>();
        Assert.StartsWith(_dir, paths.DataDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.Same(sp.GetRequiredService<ISettingsStore>(), sp.GetRequiredService<JsonSettingsStore>());
        Assert.Same(sp.GetRequiredService<IDongleManager>(), sp.GetRequiredService<DongleManager>());
        Assert.Same(sp.GetRequiredService<IDeviceDiscovery>(), sp.GetRequiredService<DeviceDiscovery>());
        Assert.NotNull(sp.GetRequiredService<IAmiiboLibrary>());
        Assert.True(sp.GetRequiredService<CoreOptions>().IncludeSimulatedDevice);
        Assert.True(sp.GetRequiredService<DeviceDiscovery>().IncludeSimulatedDevice);

        // Demo mode works end to end through DI.
        IDongleManager manager = sp.GetRequiredService<IDongleManager>();
        Assert.True(await manager.ConnectAsync(Simulation.SimulatedDevice.Candidate));
        Assert.Equal(DongleState.Connected, manager.State);
    }
}
