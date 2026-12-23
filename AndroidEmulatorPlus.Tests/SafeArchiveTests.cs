using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Text;
using AndroidEmulatorPlus.Services;
using Xunit;

namespace AndroidEmulatorPlus.Tests;

/// <summary>Hostile archives must leave nothing behind, inside or outside the destination.</summary>
public sealed class SafeArchiveTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"aep-safearchive-{Guid.NewGuid():N}")).FullName;

    private string Out => Path.Combine(_root, "out", "app");

    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData("../evil.txt", "traversal")]
    [InlineData("a/../../evil.txt", "traversal")]
    [InlineData("..\\evil.txt", "traversal")]
    [InlineData("/evil.txt", "absolute")]
    [InlineData("C:/evil.txt", "absolute")]
    [InlineData("C:evil.txt", "absolute")]
    [InlineData("\\\\server\\share\\evil.txt", "absolute")]
    [InlineData("a/base.apk:hidden", "can't store")]
    [InlineData("a/NUL.txt", "can't store")]
    [InlineData("a/evil. ", "can't store")]
    public void Unsafe_names_are_refused_and_nothing_is_written(string name, string reason)
        => AssertRefused(Zip(("fine.txt", "1"), (name, "2")), reason);

    [Fact]
    public void Names_that_land_on_the_same_file_are_refused()
    {
        AssertRefused(Zip(("base.apk", "1"), ("base.apk", "2")), "duplicate");
        AssertRefused(Zip(("base.apk", "1"), ("BASE.APK", "2")), "duplicate");
        AssertRefused(Zip(("base.apk", "1"), ("./base.apk", "2")), "duplicate");
        AssertRefused(Zip(("lib", "1"), ("lib/a.so", "2")), "file used as a folder");
        AssertRefused(Zip(("lib/a.so", "1"), ("lib", "2")), "duplicate");
    }

    [Theory]
    [InlineData(0xA000)] // symbolic link
    [InlineData(0x6000)] // block device
    [InlineData(0x1000)] // pipe
    public void Links_and_special_files_are_refused(int unixType)
        => AssertRefused(Zip(e => e.ExternalAttributes = unixType << 16, ("link", "/etc/passwd")), "link or special file");

    [Fact]
    public void Windows_reparse_points_are_refused()
        => AssertRefused(Zip(e => e.ExternalAttributes = (int)FileAttributes.ReparsePoint, ("link", "x")), "link or special file");

    [Fact]
    public void Limits_are_enforced()
    {
        var zip = Zip(("a.txt", "0123456789"), ("b.txt", "0123456789"));
        AssertRefused(zip, "too many entries", new ArchiveLimits(MaxEntries: 1));
        AssertRefused(zip, "too large", new ArchiveLimits(MaxEntryBytes: 9));
        AssertRefused(zip, "exceeds limit", new ArchiveLimits(MaxTotalBytes: 19));
        AssertRefused(Zip(("a.txt", new string('A', 2 * 1024 * 1024))), "ratio", new ArchiveLimits(MaxCompressionRatio: 2));
    }

    [Fact]
    public void Too_little_free_space_is_refused_before_anything_is_written()
    {
        var zip = Zip(("a.txt", "0123456789"));
        AssertRefused(zip, "not enough free space", new ArchiveLimits(FreeSpaceReserveBytes: 5), _ => 14);
        SafeArchive.ExtractZip(zip, Out, new ArchiveLimits(FreeSpaceReserveBytes: 5), _ => 15);
        Assert.Equal("0123456789", File.ReadAllText(Path.Combine(Out, "a.txt")));
    }

    [Fact]
    public void An_entry_bigger_than_it_declares_is_stopped_and_cleaned_up()
    {
        // Rewrite both size fields of the only entry, so the check sees 3 bytes and the data has 10.
        var zip = Zip(CompressionLevel.NoCompression, ("a.txt", "0123456789"));
        var bytes = File.ReadAllBytes(zip);
        for (var i = 0; i < bytes.Length - 4; i++)
        {
            if (bytes[i] != 'P' || bytes[i + 1] != 'K') continue;
            if (bytes[i + 2] == 1 && bytes[i + 3] == 2) BitConverter.GetBytes(3).CopyTo(bytes, i + 24);
            if (bytes[i + 2] == 3 && bytes[i + 3] == 4) BitConverter.GetBytes(3).CopyTo(bytes, i + 22);
        }
        File.WriteAllBytes(zip, bytes);
        AssertRefused(zip, "");
    }

    [Fact]
    public void A_canceled_extraction_leaves_nothing()
    {
        var zip = Zip(("a.txt", "1"));
        Assert.Throws<OperationCanceledException>(() => SafeArchive.ExtractZip(zip, Out, ct: new CancellationToken(true)));
        AssertNothingWritten();
    }

    [Fact]
    public void An_existing_destination_is_left_alone()
    {
        Directory.CreateDirectory(Out);
        File.WriteAllText(Path.Combine(Out, "mine.txt"), "keep");
        Assert.Throws<ArchiveRejectedException>(() => SafeArchive.ExtractZip(Zip(("a.txt", "1")), Out));
        Assert.Equal(["mine.txt"], Directory.GetFileSystemEntries(Out).Select(Path.GetFileName));
    }

    [Fact]
    public void A_good_archive_is_unpacked_in_full()
    {
        var zip = Zip(("base.apk", "apk"), ("empty/", ""), ("Android/obb/com.x/main.1.com.x.obb", "obb"));
        var inspection = SafeArchive.ExtractZip(zip, Out);
        Assert.Equal((3, 6L), (inspection.EntryCount, inspection.TotalBytes));
        Assert.Equal("obb", File.ReadAllText(Path.Combine(Out, "Android", "obb", "com.x", "main.1.com.x.obb")));
        Assert.True(Directory.Exists(Path.Combine(Out, "empty")));
        Assert.Equal([Out], Directory.GetFileSystemEntries(Path.GetDirectoryName(Out)!));
    }

    [Fact]
    public void Archives_unpacked_on_the_device_may_use_names_Windows_cannot()
    {
        var zip = Zip(("a", "1"), ("A", "2"), ("aux", "3"));
        Assert.True(SafeArchive.InspectZip(zip, unpackedOnDevice: true).Ok);
        Assert.False(SafeArchive.InspectZip(zip).Ok);
        Assert.False(SafeArchive.InspectZip(Zip(("../a", "1")), unpackedOnDevice: true).Ok);
    }

    [Theory]
    [InlineData(TarEntryType.HardLink)]
    [InlineData(TarEntryType.SymbolicLink)]
    [InlineData(TarEntryType.Fifo)]
    public void Tar_links_and_special_files_are_refused(TarEntryType type)
    {
        var entry = new PaxTarEntry(type, "com.x/link");
        if (type != TarEntryType.Fifo) entry.LinkName = "/data/system/users.xml";
        Assert.Contains("unsafe entry type", SafeArchive.InspectTar(Tar(entry), "com.x").Detail);
    }

    [Fact]
    public void Tar_duplicates_and_unfinished_restores_are_refused()
    {
        Assert.Contains("duplicate", SafeArchive.InspectTar(Tar(TarFile("com.x/a"), TarFile("com.x/a")), "com.x").Detail);
        Assert.Contains("unfinished restore", SafeArchive.InspectTar(Tar(TarFile("com.x/.aep-full/a")), "com.x").Detail);
        Assert.Contains("outside package", SafeArchive.InspectTar(Tar(TarFile("com.xy/a")), "com.x").Detail);
    }

    [Fact]
    public void Tar_names_that_differ_only_by_case_are_two_files()
    {
        var ok = SafeArchive.InspectTar(Tar(TarFile("com.x/a"), TarFile("com.x/A"), TarFile("com.x/con")), "com.x");
        Assert.True(ok.Ok, ok.Detail);
        Assert.Equal((3, 3L), (ok.EntryCount, ok.TotalBytes));
    }

    public static TheoryData<string, byte[], string> TarsAndroidReadsDifferently()
    {
        const string gnu = "ustar  \0";
        byte[] victim = Header("com.x/files", '2', link: "/data/data/com.victim");
        return new()
        {
            { "a file entry that names a link target", Header("com.x/a", link: "/data/data/com.victim/x.db"), "link target" },
            { "the same with entries hidden in its data", Header("com.x/a", data: victim, link: "com.x/b"), "link target" },
            { "a long link target", [.. Pax("linkpath", "/data/data/com.victim/x.db"), .. Header("com.x/a")], "link target" },
            { "a path field with a space before it", [.. Pax(" path", "com.victim/a"), .. Header("com.x/a")], "' path' field" },
            { "a path field with a vendor's prefix", [.. Pax("RHT.path", "com.victim/a"), .. Header("com.x/a")], "'RHT.path' field" },
            { "a size field", [.. Pax("size", "0"), .. Header("com.x/a", data: victim)], "'size' field" },
            { "a sparse size field", [.. Pax("GNU.sparse.realsize", "99999999999"), .. Header("com.x/a")], "'GNU.sparse.realsize' field" },
            { "a second record inside the first", [.. Pax("comment", "x\n18 path=com.x/ok"), .. Header("com.victim/a")], "outside package" },
            { "a record that is longer than its data", [.. Header("x", 'x', data: "99 path=com.x/a\n"u8.ToArray()), .. Header("com.x/a")], "extra header" },
            { "two names for one entry", [.. Header("L", 'L', data: "com.x/b\0"u8.ToArray()), .. Pax("path", "com.x/c"), .. Header("com.x/a")], "two names" },
            { "a link with a folder's name", Header("com.x/l/", '2', link: "/data"), "unsafe entry type" },
            { "a file with a folder's name", Header("com.x/l/"), "folder's name" },
            { "a folder with contents of its own", Header("com.x/l", '5', data: victim), "contents of its own" },
            { "an access time where the path's start belongs", Header("com.x/a", prefix: "15312646600", magic: gnu), "outside package" },
            { "an entry without a name", [.. Pax("path", "com.x/a"), .. Header("")], "without a name" },
            { "a header with a wrong checksum", [.. Header("com.x/a")[..^1], 1], "damaged" },
            { "a header in another format", Header("com.x/a", magic: ""), "unsupported header" },
        };
    }

    [Theory]
    [MemberData(nameof(TarsAndroidReadsDifferently))]
    public void Tar_entries_Android_would_read_differently_are_refused(string what, byte[] entries, string reason)
    {
        var result = SafeArchive.InspectTar(RawTar(entries), "com.x");
        Assert.False(result.Ok, what);
        Assert.Contains(reason, result.Detail);
    }

    [Fact]
    public void A_size_that_starts_with_a_NUL_is_refused()
    {
        // Android's tar reads this size as 0, so it would take the file's data for the next entry.
        var entry = Header("com.x/a", data: Header("com.x/files", '2', link: "/data/data/com.victim"));
        "\00000001000\0"u8.CopyTo(entry.AsSpan(124));
        "        "u8.CopyTo(entry.AsSpan(148));
        Encoding.ASCII.GetBytes(Convert.ToString(entry.Take(512).Sum(b => b), 8).PadLeft(6, '0') + "\0 ").CopyTo(entry, 148);

        Assert.False(SafeArchive.InspectTar(RawTar(entry), "com.x").Ok);
    }

    [Fact]
    public void Free_space_is_known_for_a_folder_that_is_not_there_yet()
    {
        var there = SafeArchive.GetFreeSpace(_root);
        Assert.NotNull(there);
        Assert.NotNull(SafeArchive.GetFreeSpace(Path.Combine(_root, "not", "yet")));
    }

    [Fact]
    public void Tar_from_Androids_own_tar_is_accepted()
    {
        var longPath = "com.x/files/" + new string('d', 120) + "/ü\nsecond line";
        const string gnu = "ustar  \0";
        var result = SafeArchive.InspectTar(RawTar([
            .. Header("com.x/", '5', magic: gnu),
            .. Header("././@LongLink", 'L', data: Encoding.UTF8.GetBytes(longPath + "\0"), magic: gnu),
            .. Header(longPath[..99], data: [1, 2, 3], magic: gnu),
            .. Header("com.x/b", '\0', data: new byte[513], magic: gnu),
            .. Pax("path", longPath + "2"), .. Header("com.x/cut", data: [1]),
            .. Header("name", prefix: "com.x/deep"),
        ]), "com.x");
        Assert.True(result.Ok, result.Detail);
        Assert.Equal((5, 517L), (result.EntryCount, result.TotalBytes));
    }

    [Fact]
    public void A_tar_that_is_cut_off_is_refused()
    {
        var whole = File.ReadAllBytes(RawTar(Header("com.x/a", data: new byte[2000])));
        foreach (var length in new[] { 100, 512, 1500, 512 + 2048 })
        {
            var path = Path.Combine(_root, "cut.tar");
            File.WriteAllBytes(path, whole[..length]);
            Assert.Contains("cut off", SafeArchive.InspectTar(path, "com.x").Detail);
        }
    }

    [Fact]
    public void ReplaceFolder_swaps_and_puts_the_old_one_back_on_failure()
    {
        var live = Folder("tools/latest", "old");
        var parked = Path.Combine(_root, "parked");

        Assert.ThrowsAny<IOException>(() => SafeArchive.ReplaceFolder(Path.Combine(_root, "missing"), live, parked));
        Assert.Equal("old", File.ReadAllText(Path.Combine(live, "version")));

        SafeArchive.ReplaceFolder(Folder("fresh", "new"), live, parked);
        Assert.Equal("new", File.ReadAllText(Path.Combine(live, "version")));
        Assert.False(Directory.Exists(parked));
    }

    private string Folder(string name, string version)
    {
        var path = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        File.WriteAllText(Path.Combine(path, "version"), version);
        return path;
    }

    private void AssertRefused(string zip, string reason, ArchiveLimits? limits = null, Func<string, long?>? freeSpace = null)
    {
        var ex = Assert.Throws<ArchiveRejectedException>(() => SafeArchive.ExtractZip(zip, Out, limits, freeSpace));
        Assert.Contains(reason, ex.Message, StringComparison.OrdinalIgnoreCase);
        AssertNothingWritten();
    }

    private void AssertNothingWritten()
    {
        var parent = Path.GetDirectoryName(Out)!;
        Assert.Empty(Directory.Exists(parent) ? Directory.GetFileSystemEntries(parent) : []);
        Assert.Empty(Directory.GetFiles(_root, "evil*", SearchOption.AllDirectories));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_root)!, "evil.txt")));
    }

    private string Zip(params (string Name, string Content)[] entries) => Zip(CompressionLevel.Optimal, null, entries);
    private string Zip(CompressionLevel level, params (string Name, string Content)[] entries) => Zip(level, null, entries);
    private string Zip(Action<ZipArchiveEntry> adjust, params (string Name, string Content)[] entries) => Zip(CompressionLevel.Optimal, adjust, entries);

    private string Zip(CompressionLevel level, Action<ZipArchiveEntry>? adjust, (string Name, string Content)[] entries)
    {
        var path = Path.Combine(_root, $"{Guid.NewGuid():N}.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = zip.CreateEntry(name, level);
            adjust?.Invoke(entry);
            using var stream = entry.Open();
            stream.Write(Encoding.UTF8.GetBytes(content));
        }
        return path;
    }

    private string RawTar(byte[] entries)
    {
        var path = Path.Combine(_root, $"{Guid.NewGuid():N}.tar");
        File.WriteAllBytes(path, [.. entries, .. new byte[1024]]);
        return path;
    }

    /// <summary>One TAR header with its data, field by field, so it can say what .NET's writer never would.</summary>
    private static byte[] Header(string name, char type = '0', byte[]? data = null, string link = "", string prefix = "", string magic = "ustar\0" + "00")
    {
        data ??= [];
        var header = new byte[512];
        void Put(string text, int at) => Encoding.UTF8.GetBytes(text).CopyTo(header, at);
        Put(name, 0);
        Put("0000644\0" + "0000000\0" + "0000000\0", 100);
        Put(Convert.ToString(data.Length, 8).PadLeft(11, '0') + "\0" + "00000000000\0" + "        ", 124);
        header[156] = (byte)type;
        Put(link, 157);
        Put(magic, 257);
        Put(prefix, 345);
        Put(Convert.ToString(header.Sum(b => b), 8).PadLeft(6, '0') + "\0 ", 148);
        return [.. header, .. data, .. new byte[(512 - data.Length % 512) % 512]];
    }

    private static byte[] Pax(string field, string value)
    {
        var record = $" {field}={value}\n";
        var length = Encoding.UTF8.GetByteCount(record);
        length += (length + 2).ToString().Length;
        return Header("PaxHeaders/x", 'x', data: Encoding.UTF8.GetBytes(length + record));
    }

    private static PaxTarEntry TarFile(string name)
        => new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream([1]) };

    private string Tar(params TarEntry[] entries)
    {
        var path = Path.Combine(_root, $"{Guid.NewGuid():N}.tar");
        using var writer = new TarWriter(File.Create(path), TarEntryFormat.Pax);
        foreach (var entry in entries) writer.WriteEntry(entry);
        return path;
    }
}
