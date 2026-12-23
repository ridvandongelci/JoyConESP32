using System.Text;
using JoyConEsp.Companion.Input.Profiles;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Input.Tests;

public sealed class ProfileStoreTests : IDisposable
{
    private readonly TempAppPaths _paths = new();

    public void Dispose() => _paths.Dispose();

    private string[] JsonFiles() => Directory.GetFiles(_paths.ProfilesDirectory, "*.json");

    [Fact]
    public async Task FirstRunSeedsEditableCopiesOfTemplates()
    {
        var store = new ProfileStore(_paths);
        int changed = 0;
        store.Changed += (_, _) => changed++;
        await store.LoadAsync();

        Assert.Equal(1, changed);
        Assert.Equal(4, JsonFiles().Length);
        Assert.Equal(8, store.Profiles.Count);
        var user = store.Profiles.Where(p => !p.IsBuiltIn).ToList();
        Assert.Equal(4, user.Count);
        Assert.All(user, p => Assert.False(BuiltInProfiles.IsBuiltInId(p.Id)));
        Assert.Equal(4, store.Profiles.Count(p => p.IsBuiltIn));
        Assert.True(store.Profiles.Take(4).All(p => !p.IsBuiltIn)); // user profiles first

        // Second load doesn't seed again.
        var store2 = new ProfileStore(_paths);
        await store2.LoadAsync();
        Assert.Equal(4, JsonFiles().Length);
        Assert.Equal(user.Select(p => p.Id).Order(), store2.Profiles.Where(p => !p.IsBuiltIn).Select(p => p.Id).Order());
    }

    [Fact]
    public async Task GetOrDefaultReturnsKeyboardMouse()
    {
        var store = new ProfileStore(_paths);
        Assert.Equal(BuiltInProfiles.KeyboardMouseId, store.GetOrDefault(null).Id); // before load: the template

        await store.LoadAsync();
        var def = store.GetOrDefault(null);
        Assert.Equal(BuiltInProfiles.KeyboardMouseName, def.Name);
        Assert.False(def.IsBuiltIn); // the editable copy
        Assert.Same(def, store.GetOrDefault(Guid.NewGuid()));
        var gamepad = store.GetOrDefault(BuiltInProfiles.GamepadId);
        Assert.True(gamepad.IsBuiltIn);
    }

    [Fact]
    public async Task SaveIsAtomicAndRoundTrips()
    {
        var store = new ProfileStore(_paths);
        await store.LoadAsync();
        var p = ProfileTests.Rich();
        await store.SaveAsync(p);

        var path = Path.Combine(_paths.ProfilesDirectory, p.Id.ToString("D") + ".json");
        Assert.True(File.Exists(path));
        Assert.Empty(Directory.GetFiles(_paths.ProfilesDirectory, "*.tmp"));

        var store2 = new ProfileStore(_paths);
        await store2.LoadAsync();
        var back = store2.GetOrDefault(p.Id);
        Assert.Equal(p.Name, back.Name);
        Assert.Equal(Encoding.UTF8.GetString(ProfileJson.Serialize(p)), Encoding.UTF8.GetString(ProfileJson.Serialize(back)));

        // Saving again replaces the file; the store holds its own copy.
        p.Name = "Renamed";
        Assert.Equal("Everything", store.GetOrDefault(p.Id).Name);
        await store.SaveAsync(p);
        Assert.Equal("Renamed", store.GetOrDefault(p.Id).Name);
        Assert.Single(store.Profiles, x => x.Id == p.Id);
    }

    [Fact]
    public async Task InterruptedWriteLeavesOldFileAndTempIsCleanedUp()
    {
        var store = new ProfileStore(_paths);
        await store.LoadAsync();
        var p = ProfileTests.Rich();
        await store.SaveAsync(p);
        var path = Path.Combine(_paths.ProfilesDirectory, p.Id.ToString("D") + ".json");
        File.WriteAllText(path + ".abc.tmp", "{ half a fi");

        var store2 = new ProfileStore(_paths);
        await store2.LoadAsync();
        Assert.Equal("Everything", store2.GetOrDefault(p.Id).Name);
        Assert.Empty(Directory.GetFiles(_paths.ProfilesDirectory, "*.tmp"));
    }

    [Fact]
    public async Task BuiltInsCantBeSavedOrDeleted()
    {
        var store = new ProfileStore(_paths);
        await store.LoadAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(BuiltInProfiles.KeyboardMouse()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteAsync(BuiltInProfiles.GamepadId));
    }

    [Fact]
    public async Task DeleteRemovesFileAndProfile()
    {
        var store = new ProfileStore(_paths);
        await store.LoadAsync();
        var victim = store.Profiles.First(p => !p.IsBuiltIn);
        await store.DeleteAsync(victim.Id);
        Assert.DoesNotContain(store.Profiles, p => p.Id == victim.Id);
        Assert.Equal(3, JsonFiles().Length);
    }

    [Fact]
    public async Task CorruptFileIsRenamedAndSkipped()
    {
        Directory.CreateDirectory(_paths.ProfilesDirectory);
        var good = ProfileTests.Rich();
        await File.WriteAllBytesAsync(Path.Combine(_paths.ProfilesDirectory, good.Id + ".json"), ProfileJson.Serialize(good));
        var bad = Path.Combine(_paths.ProfilesDirectory, "broken.json");
        await File.WriteAllTextAsync(bad, "{ \"name\": \"x\", \"bindings\": [ { ");
        var noId = Path.Combine(_paths.ProfilesDirectory, "noid.json");
        await File.WriteAllTextAsync(noId, "{ \"name\": \"x\", \"id\": \"00000000-0000-0000-0000-000000000000\" }");

        var store = new ProfileStore(_paths);
        await store.LoadAsync();

        Assert.False(File.Exists(bad));
        Assert.True(File.Exists(bad + ".corrupt"));
        Assert.True(File.Exists(noId + ".corrupt"));
        var user = store.Profiles.Where(p => !p.IsBuiltIn).ToList();
        Assert.Single(user);
        Assert.Equal(good.Id, user[0].Id);
    }

    [Fact]
    public async Task AllCorruptMeansTemplatesAreSeeded()
    {
        Directory.CreateDirectory(_paths.ProfilesDirectory);
        await File.WriteAllTextAsync(Path.Combine(_paths.ProfilesDirectory, "a.json"), "nope");
        var store = new ProfileStore(_paths);
        await store.LoadAsync();
        Assert.Equal(4, store.Profiles.Count(p => !p.IsBuiltIn));
    }

    [Fact]
    public async Task FileReusingABuiltInIdGetsItsOwnId()
    {
        Directory.CreateDirectory(_paths.ProfilesDirectory);
        var copy = BuiltInProfiles.KeyboardMouse();
        copy.IsBuiltIn = false;
        await File.WriteAllBytesAsync(Path.Combine(_paths.ProfilesDirectory, "copy.json"), ProfileJson.Serialize(copy));
        var store = new ProfileStore(_paths);
        await store.LoadAsync();
        var user = Assert.Single(store.Profiles, p => !p.IsBuiltIn);
        Assert.NotEqual(BuiltInProfiles.KeyboardMouseId, user.Id);
        Assert.True(File.Exists(Path.Combine(_paths.ProfilesDirectory, user.Id + ".json")));
    }

    [Fact]
    public async Task ImportAssignsNewIdOnClash()
    {
        var store = new ProfileStore(_paths);
        await store.LoadAsync();
        var existing = store.Profiles.First(p => !p.IsBuiltIn);
        var file = Path.Combine(_paths.DataDirectory, "shared.json");
        await File.WriteAllBytesAsync(file, ProfileJson.Serialize(existing));

        var imported = await store.ImportAsync(file);
        Assert.NotEqual(existing.Id, imported.Id);
        Assert.Equal(existing.Name, imported.Name);
        Assert.Contains(store.Profiles, p => p.Id == imported.Id);
        Assert.Contains(store.Profiles, p => p.Id == existing.Id);
        Assert.Equal(5, JsonFiles().Length);

        // No clash: the id is kept.
        var fresh = ProfileTests.Rich();
        var file2 = Path.Combine(_paths.DataDirectory, "fresh.json");
        await File.WriteAllBytesAsync(file2, ProfileJson.Serialize(fresh));
        Assert.Equal(fresh.Id, (await store.ImportAsync(file2)).Id);

        // A file saved with a UTF-8 byte-order mark (Notepad, PowerShell) imports too.
        var bom = ProfileTests.Rich();
        var file4 = Path.Combine(_paths.DataDirectory, "bom.json");
        await File.WriteAllBytesAsync(file4, [0xEF, 0xBB, 0xBF, .. ProfileJson.Serialize(bom)]);
        Assert.Equal(bom.Id, (await store.ImportAsync(file4)).Id);

        // A built-in's id always clashes.
        var file3 = Path.Combine(_paths.DataDirectory, "template.json");
        await File.WriteAllBytesAsync(file3, ProfileJson.Serialize(BuiltInProfiles.Gamepad()));
        var t = await store.ImportAsync(file3);
        Assert.NotEqual(BuiltInProfiles.GamepadId, t.Id);
        Assert.False(t.IsBuiltIn);
    }

    [Fact]
    public async Task ImportSanitizesAndRejectsBadFiles()
    {
        var store = new ProfileStore(_paths);
        await store.LoadAsync();

        var big = Path.Combine(_paths.DataDirectory, "big.json");
        await File.WriteAllTextAsync(big, new string(' ', (int)ProfileStore.MaxFileBytes + 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ImportAsync(big));

        var garbage = Path.Combine(_paths.DataDirectory, "garbage.json");
        await File.WriteAllTextAsync(garbage, "<html>");
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ImportAsync(garbage));

        var newer = ProfileTests.Rich();
        newer.SchemaVersion = 5;
        var newerFile = Path.Combine(_paths.DataDirectory, "newer.json");
        await File.WriteAllBytesAsync(newerFile, ProfileJson.Serialize(newer));
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => store.ImportAsync(newerFile));
        Assert.Contains("newer version", ex.Message);

        var fixable = ProfileTests.Rich();
        fixable.Name = "";
        fixable.Mouse.Sensitivity = 500;
        fixable.Bindings.Add(new Binding { Source = InputSource.Key(0x41), Target = BindingTarget.ForMacro(Guid.NewGuid()) });
        var fixableFile = Path.Combine(_paths.DataDirectory, "My Profile.json");
        await File.WriteAllBytesAsync(fixableFile, ProfileJson.Serialize(fixable));
        var imported = await store.ImportAsync(fixableFile);
        Assert.Equal("My Profile", imported.Name);
        Assert.Equal(20f, imported.Mouse.Sensitivity);
        Assert.Empty(store.Validate(imported));

        await Assert.ThrowsAsync<FileNotFoundException>(() => store.ImportAsync(Path.Combine(_paths.DataDirectory, "missing.json")));
    }

    [Fact]
    public async Task ExportWritesAReimportableFile()
    {
        var store = new ProfileStore(_paths);
        await store.LoadAsync();
        var target = Path.Combine(_paths.DataDirectory, "out", "km.json");
        await store.ExportAsync(BuiltInProfiles.KeyboardMouseId, target);
        Assert.True(File.Exists(target));
        var back = ProfileJson.Deserialize(await File.ReadAllBytesAsync(target));
        Assert.Equal(BuiltInProfiles.KeyboardMouse().Bindings.Count, back.Bindings.Count);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.ExportAsync(Guid.NewGuid(), target));
    }

    [Fact]
    public async Task DuplicateIsNotSavedUntilAsked()
    {
        var store = new ProfileStore(_paths);
        await store.LoadAsync();
        var copy = store.Duplicate(store.GetOrDefault(BuiltInProfiles.MouseAimingId), "Mine");
        Assert.DoesNotContain(store.Profiles, p => p.Id == copy.Id);
        copy.Bindings.Add(new Binding { Source = InputSource.Key(0x5A), Target = BindingTarget.ForButton(SwitchButton.Capture) });
        await store.SaveAsync(copy);
        Assert.Contains(store.Profiles, p => p.Id == copy.Id && p.Name == "Mine");
    }

    [Fact]
    public async Task ConcurrentSavesDontCorruptFiles()
    {
        var store = new ProfileStore(_paths);
        await store.LoadAsync();
        var p = ProfileTests.Rich();
        var tasks = Enumerable.Range(0, 20).Select(i =>
        {
            var c = ProfileCloner.DeepClone(p);
            c.Name = "Name " + i;
            return Task.Run(() => store.SaveAsync(c));
        });
        await Task.WhenAll(tasks);
        var store2 = new ProfileStore(_paths);
        await store2.LoadAsync();
        Assert.StartsWith("Name ", store2.GetOrDefault(p.Id).Name);
        Assert.Empty(Directory.GetFiles(_paths.ProfilesDirectory, "*.tmp"));
    }
}
