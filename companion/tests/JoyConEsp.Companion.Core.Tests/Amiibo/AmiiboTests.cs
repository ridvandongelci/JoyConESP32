using System.Text;
using JoyConEsp.Companion.Amiibo;
using JoyConEsp.Companion.Core.Amiibo;

namespace JoyConEsp.Companion.Core.Tests.Amiibo;

public class AmiiboParserTests
{
    [Fact]
    public void Raw_dump_is_valid()
    {
        AmiiboInfo info = AmiiboParser.Inspect(TestUtil.RawAmiibo(seed: 0x42));
        Assert.True(info.IsValid);
        Assert.True(info.IsRawDump);
        Assert.False(info.LooksDecrypted);
        Assert.Null(info.Problem);
        Assert.Equal(540, info.Size);
        Assert.Equal("044233A1B2C342", info.UidHex);
        Assert.Equal("0100000000000002", info.AmiiboIdHex);
    }

    [Theory]
    [InlineData(532)]
    [InlineData(572)]
    public void Size_limits_are_inclusive(int size)
    {
        Assert.True(AmiiboParser.Inspect(TestUtil.RawAmiibo(size: size)).IsValid);
    }

    [Fact]
    public void Decrypted_dump_is_detected()
    {
        AmiiboInfo info = AmiiboParser.Inspect(TestUtil.DecryptedAmiibo());
        Assert.False(info.IsValid);
        Assert.True(info.LooksDecrypted);
        Assert.Equal("This is a decrypted dump (amiitool). Use the original encrypted .bin.", info.Problem);
        Assert.Equal("04112233445566", info.UidHex);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(531)]
    [InlineData(573)]
    [InlineData(1024)]
    public void Wrong_size_is_reported(int size)
    {
        AmiiboInfo info = AmiiboParser.Inspect(TestUtil.RawAmiibo(size: size));
        Assert.False(info.IsValid);
        Assert.StartsWith("Wrong size: an amiibo dump is 540 bytes", info.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_header_is_reported()
    {
        AmiiboInfo info = AmiiboParser.Inspect(new byte[540]);
        Assert.False(info.IsValid);
        Assert.Contains("NTAG215", info.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Tiny_input_does_not_throw()
    {
        AmiiboInfo info = AmiiboParser.Inspect([1, 2, 3]);
        Assert.False(info.IsValid);
        Assert.Equal("", info.UidHex);
    }
}

public sealed class AmiiboLibraryTests : IDisposable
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

    private string WriteFile(string name, byte[] data)
    {
        string path = Path.Combine(_dir, "src", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        return path;
    }

    private string LibDir => Path.Combine(_dir, "lib");

    [Fact]
    public async Task Import_creates_entry_and_file()
    {
        var lib = new AmiiboLibrary(LibDir);
        await lib.LoadAsync();
        int changed = 0;
        lib.Changed += (_, _) => changed++;

        AmiiboImportResult r = await lib.ImportAsync(WriteFile("Zelda_-_Link  (Archer).bin", TestUtil.RawAmiibo(1)));
        Assert.True(r.Success, r.Error);
        Assert.NotNull(r.Entry);
        Assert.Equal("Zelda - Link (Archer)", r.Entry!.Name);
        Assert.Equal("040133A1B2C301", r.Entry.UidHex);
        Assert.Single(lib.Entries);
        Assert.Equal(1, changed);
        Assert.True(File.Exists(Path.Combine(LibDir, r.Entry.FileName)));
        Assert.Equal(TestUtil.RawAmiibo(1), await lib.ReadDataAsync(r.Entry.Id));
        Assert.NotNull(lib.FindByUid(r.Entry.UidHex.ToLowerInvariant()));

        // A new instance sees the same data.
        var again = new AmiiboLibrary(LibDir);
        await again.LoadAsync();
        Assert.Equal(r.Entry.Id, Assert.Single(again.Entries).Id);
    }

    [Fact]
    public async Task Duplicate_uid_is_reported()
    {
        var lib = new AmiiboLibrary(LibDir);
        AmiiboImportResult first = await lib.ImportAsync(WriteFile("a.bin", TestUtil.RawAmiibo(5)));
        AmiiboImportResult second = await lib.ImportAsync(WriteFile("b.bin", TestUtil.RawAmiibo(5)));
        Assert.True(first.Success);
        Assert.False(second.Success);
        Assert.True(second.WasDuplicate);
        Assert.Equal(first.Entry!.Id, second.Entry!.Id);
        Assert.Contains("Already in your library", second.Error, StringComparison.Ordinal);
        Assert.Single(lib.Entries);
    }

    [Fact]
    public async Task Invalid_files_are_rejected_with_a_reason()
    {
        var lib = new AmiiboLibrary(LibDir);
        AmiiboImportResult dec = await lib.ImportAsync(WriteFile("dec.bin", TestUtil.DecryptedAmiibo()));
        Assert.False(dec.Success);
        Assert.Contains("decrypted", dec.Error, StringComparison.Ordinal);
        AmiiboImportResult big = await lib.ImportAsync(WriteFile("big.bin", new byte[10_000]));
        Assert.StartsWith("Wrong size", big.Error, StringComparison.Ordinal);
        AmiiboImportResult missing = await lib.ImportAsync(Path.Combine(_dir, "nope.bin"));
        Assert.False(missing.Success);
        Assert.Empty(lib.Entries);
    }

    [Fact]
    public async Task Update_keeps_the_last_five_backups()
    {
        var lib = new AmiiboLibrary(LibDir);
        AmiiboEntry entry = (await lib.ImportAsync(WriteFile("x.bin", TestUtil.RawAmiibo(7)))).Entry!;
        byte[] last = [];
        for (int i = 0; i < 7; i++)
        {
            byte[] data = TestUtil.RawAmiibo(7);
            data[200] = (byte)(i + 1);
            await lib.UpdateDataAsync(entry.Id, data);
            last = data;
        }

        Assert.Equal(last, await lib.ReadDataAsync(entry.Id));
        IReadOnlyList<string> backups = lib.GetBackups(entry.Id);
        Assert.Equal(5, backups.Count);

        // The newest backup is the image before the last update.
        byte[] newest = File.ReadAllBytes(backups[0]);
        Assert.Equal(6, newest[200]);
        Assert.NotNull(lib.Entries.Single().LastWrittenUtc);

        // Writing identical data makes no new backup.
        await lib.UpdateDataAsync(entry.Id, last);
        Assert.Equal(backups, lib.GetBackups(entry.Id));
    }

    [Fact]
    public async Task Update_rejects_wrong_size()
    {
        var lib = new AmiiboLibrary(LibDir);
        AmiiboEntry entry = (await lib.ImportAsync(WriteFile("x.bin", TestUtil.RawAmiibo(7)))).Entry!;
        await Assert.ThrowsAsync<ArgumentException>(() => lib.UpdateDataAsync(entry.Id, new byte[10]));
    }

    [Fact]
    public async Task Corrupt_index_is_rebuilt_from_files()
    {
        var lib = new AmiiboLibrary(LibDir);
        AmiiboEntry a = (await lib.ImportAsync(WriteFile("a.bin", TestUtil.RawAmiibo(1)))).Entry!;
        AmiiboEntry b = (await lib.ImportAsync(WriteFile("b.bin", TestUtil.RawAmiibo(2)))).Entry!;
        File.WriteAllText(Path.Combine(LibDir, "library.json"), "{ this is not json", Encoding.UTF8);

        var recovered = new AmiiboLibrary(LibDir);
        await recovered.LoadAsync();
        Assert.Equal(new[] { a.Id, b.Id }.Order(), recovered.Entries.Select(e => e.Id).Order());
        Assert.Contains(Directory.GetFiles(LibDir), f => Path.GetFileName(f).StartsWith("library.corrupt-", StringComparison.Ordinal));
        Assert.All(recovered.Entries, e => Assert.Equal(14, e.UidHex.Length));
    }

    [Fact]
    public async Task Missing_index_and_orphan_files_are_picked_up()
    {
        Directory.CreateDirectory(LibDir);
        File.WriteAllBytes(Path.Combine(LibDir, "Mario.bin"), TestUtil.RawAmiibo(3));
        File.WriteAllBytes(Path.Combine(LibDir, "junk.bin"), [1, 2, 3]);
        var lib = new AmiiboLibrary(LibDir);
        await lib.LoadAsync();
        AmiiboEntry e = Assert.Single(lib.Entries);
        Assert.Equal("Mario", e.Name);
        Assert.True(File.Exists(Path.Combine(LibDir, "library.json")));
    }

    [Fact]
    public async Task Entry_with_missing_file_is_dropped()
    {
        var lib = new AmiiboLibrary(LibDir);
        AmiiboEntry a = (await lib.ImportAsync(WriteFile("a.bin", TestUtil.RawAmiibo(1)))).Entry!;
        File.Delete(Path.Combine(LibDir, a.FileName));
        var reloaded = new AmiiboLibrary(LibDir);
        await reloaded.LoadAsync();
        Assert.Empty(reloaded.Entries);
    }

    [Fact]
    public async Task Rename_favorite_used_export_delete()
    {
        var lib = new AmiiboLibrary(LibDir);
        AmiiboEntry e = (await lib.ImportAsync(WriteFile("a.bin", TestUtil.RawAmiibo(1)))).Entry!;
        await lib.RenameAsync(e.Id, "  Link   (Rider) ");
        await lib.SetFavoriteAsync(e.Id, true);
        await lib.MarkUsedAsync(e.Id);
        await lib.SetNotesAsync(e.Id, "Twilight Princess");
        AmiiboEntry now = lib.Entries.Single();
        Assert.Equal("Link (Rider)", now.Name);
        Assert.True(now.IsFavorite);
        Assert.NotNull(now.LastUsedUtc);
        Assert.Equal("Twilight Princess", now.Notes);
        await Assert.ThrowsAsync<ArgumentException>(() => lib.RenameAsync(e.Id, "   "));

        // Snapshots are copies: changing one doesn't change the library.
        now.Name = "changed";
        await lib.SetFavoriteAsync(e.Id, false);
        Assert.Equal("Link (Rider)", lib.Entries.Single().Name);

        string export = Path.Combine(_dir, "out", "link.bin");
        await lib.ExportAsync(e.Id, export);
        Assert.Equal(TestUtil.RawAmiibo(1), File.ReadAllBytes(export));

        await lib.DeleteAsync(e.Id);
        Assert.Empty(lib.Entries);
        Assert.False(File.Exists(Path.Combine(LibDir, e.FileName)));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => lib.ReadDataAsync(e.Id));
    }

    [Fact]
    public async Task Concurrent_imports_are_safe()
    {
        var lib = new AmiiboLibrary(LibDir);
        string[] files = Enumerable.Range(1, 20).Select(i => WriteFile($"f{i}.bin", TestUtil.RawAmiibo((byte)i))).ToArray();
        AmiiboImportResult[] results = await Task.WhenAll(files.Select(f => lib.ImportAsync(f)));
        Assert.All(results, r => Assert.True(r.Success, r.Error));
        Assert.Equal(20, lib.Entries.Count);
    }
}
