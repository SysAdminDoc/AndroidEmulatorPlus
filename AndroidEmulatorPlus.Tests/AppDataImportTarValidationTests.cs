using System.IO;
using System.Formats.Tar;
using System.IO.Compression;
using AndroidEmulatorPlus.Helpers;
using AndroidEmulatorPlus.Services;
using Xunit;

namespace AndroidEmulatorPlus.Tests;

public class AppDataImportTarValidationTests
{
    [Fact]
    public void InspectTar_accepts_entries_under_declared_package()
    {
        var tar = WriteTar(
            new PaxTarEntry(TarEntryType.Directory, "com.example.app"),
            FileEntry("com.example.app/files/prefs.xml", "ok"));
        try
        {
            var result = SafeArchive.InspectTar(tar, "com.example.app");
            Assert.True(result.Ok, result.Detail);
        }
        finally { File.Delete(tar); }
    }

    [Fact]
    public void InspectTar_rejects_path_traversal_entries()
    {
        var tar = WriteTar(FileEntry("com.example.app/../../data/system/users.xml", "nope"));
        try
        {
            var result = SafeArchive.InspectTar(tar, "com.example.app");
            Assert.False(result.Ok);
            Assert.Contains("traversal", result.Detail, StringComparison.OrdinalIgnoreCase);
        }
        finally { File.Delete(tar); }
    }

    [Fact]
    public void InspectTar_rejects_entries_outside_package()
    {
        var tar = WriteTar(FileEntry("com.other.app/files/prefs.xml", "nope"));
        try
        {
            var result = SafeArchive.InspectTar(tar, "com.example.app");
            Assert.False(result.Ok);
            Assert.Contains("outside package", result.Detail, StringComparison.OrdinalIgnoreCase);
        }
        finally { File.Delete(tar); }
    }

    [Fact]
    public void InspectTar_rejects_symlinks()
    {
        var tar = WriteTar(new PaxTarEntry(TarEntryType.SymbolicLink, "com.example.app/files/link")
        {
            LinkName = "/data/system/users.xml",
        });
        try
        {
            var result = SafeArchive.InspectTar(tar, "com.example.app");
            Assert.False(result.Ok);
            Assert.Contains("unsafe entry type", result.Detail, StringComparison.OrdinalIgnoreCase);
        }
        finally { File.Delete(tar); }
    }

    [Fact]
    public void InspectTar_rejects_entries_hidden_behind_an_empty_block()
    {
        // Some readers stop at one empty block. Android's tar goes on until it has seen two.
        var visible = WriteTar(FileEntry("com.example.app/files/prefs.xml", "ok"));
        var hidden = WriteTar(new PaxTarEntry(TarEntryType.SymbolicLink, "com.example.app/files") { LinkName = "/data/system" });
        try
        {
            var padded = File.ReadAllBytes(visible);
            var entries = padded[..(Array.FindLastIndex(padded, b => b != 0) / 512 * 512 + 512)];
            File.WriteAllBytes(visible, [.. entries, .. new byte[8192]]);
            Assert.True(SafeArchive.InspectTar(visible, "com.example.app").Ok);

            File.WriteAllBytes(visible, [.. entries, .. new byte[512], .. File.ReadAllBytes(hidden)]);
            var result = SafeArchive.InspectTar(visible, "com.example.app");
            Assert.False(result.Ok);
            Assert.Contains("after the end", result.Detail);
        }
        finally { File.Delete(visible); File.Delete(hidden); }
    }

    [Fact]
    public async Task ExportAppData_keeps_the_last_good_export_when_the_new_one_could_not_be_imported()
    {
        var bad = WriteTar(new PaxTarEntry(TarEntryType.SymbolicLink, "com.example.app/files/link") { LinkName = "/x" });
        var good = WriteTar(FileEntry("com.example.app/files/a", "1"));
        var zip = Path.Combine(Path.GetTempPath(), $"aep-export-{Guid.NewGuid():N}.zip");
        try
        {
            File.WriteAllText(zip, "last good export");
            Assert.False(await new AppService(new TransferFakeAdb { Pulled = bad }, new LogService()).ExportAppDataAsync("emu", "com.example.app", zip));
            Assert.Equal("last good export", File.ReadAllText(zip));

            Assert.True(await new AppService(new TransferFakeAdb { Pulled = good }, new LogService()).ExportAppDataAsync("emu", "com.example.app", zip));
            Assert.True(SafeArchive.InspectZip(zip, ArchiveLimits.AppData).Ok);
            Assert.False(File.Exists(zip + ".partial"));
        }
        finally { File.Delete(bad); File.Delete(good); File.Delete(zip); }
    }

    [Fact]
    public async Task Exports_of_mostly_empty_files_can_be_imported_again()
    {
        // An empty database compresses more than 1,000 times, which is suspicious only in other archives.
        var tar = WriteTar(new PaxTarEntry(TarEntryType.RegularFile, "com.example.app/databases/empty.db") { DataStream = new MemoryStream(new byte[48 * 1024 * 1024]) });
        var zip = Path.Combine(Path.GetTempPath(), $"aep-export-{Guid.NewGuid():N}.zip");
        try
        {
            var service = new AppService(new TransferFakeAdb { Pulled = tar }, new LogService());
            Assert.True(await service.ExportAppDataAsync("emu", "com.example.app", zip));
            Assert.Contains("compression ratio", SafeArchive.InspectZip(zip).Detail);
            Assert.True(await service.ImportAppDataAsync("emu", zip));
        }
        finally { File.Delete(tar); File.Delete(zip); }
    }

    [Fact]
    public async Task Bundle_OBBs_are_packed_so_Android_finds_their_names()
    {
        var work = Directory.CreateTempSubdirectory("aep-obb-").FullName;
        try
        {
            var obb = Path.Combine(work, "main.1.com.example.app.obb");
            File.WriteAllText(obb, "game data");
            var adb = new TransferFakeAdb { PushedCopy = Path.Combine(work, "pushed.tar") };

            Assert.Null(await new AppService(adb, new LogService())
                .InstallObbsAsync("emu", "com.example.app", new AppService.BundleExtractResult([], [obb], "com.example.app", work)));

            // Android's tar puts whatever is at 345 in front of the name, whatever the format says it is.
            var tar = File.ReadAllBytes(adb.PushedCopy);
            var header = Enumerable.Range(0, tar.Length / 512).Select(i => tar.AsSpan(i * 512, 512).ToArray())
                .First(h => System.Text.Encoding.ASCII.GetString(h).StartsWith("com.example.app/main.1.com.example.app.obb\0"));
            Assert.Equal(new byte[155], header[345..500]);
        }
        finally { Directory.Delete(work, true); }
    }

    [Theory]
    [InlineData("main.1.com.example.app.obb", true)]
    [InlineData("data.obb", false)]
    public async Task A_bundle_whose_OBBs_have_no_owner_is_not_a_success(string obb, bool installed)
    {
        var work = Directory.CreateTempSubdirectory("aep-bundle-").FullName;
        try
        {
            var bundle = Path.Combine(work, "game.xapk");
            using (var zip = ZipFile.Open(bundle, ZipArchiveMode.Create))
                foreach (var name in new[] { "base.apk", obb })
                    using (var entry = zip.CreateEntry(name).Open()) entry.WriteByte(1);
            var log = new LogService();
            var adb = new TransferFakeAdb();
            var installer = new BundleInstallerService(new AppService(adb, log), adb, new ApkSignerService(new SdkLocator(work, work), log), log);

            Assert.Equal(installed, await installer.InstallFileAsync("emu", bundle, verifySignatures: false));
        }
        finally { Directory.Delete(work, true); }
    }

    [Fact]
    public async Task Bundle_OBBs_go_through_the_same_restore_as_everything_else()
    {
        var work = Directory.CreateTempSubdirectory("aep-obb-").FullName;
        try
        {
            var obb = Path.Combine(work, "main.1.com.example.app.obb");
            File.WriteAllText(obb, "game data");
            var bundle = new AppService.BundleExtractResult([], [obb], "com.example.app", work);

            var adb = new TransferFakeAdb();
            Assert.Null(await new AppService(adb, new LogService()).InstallObbsAsync("emu", "com.example.app", bundle));
            Assert.Contains(adb.Commands, c => c.Contains(".aep-full") && c.Contains("/sdcard/Android/obb/com.example.app"));

            adb = new TransferFakeAdb { PushResult = new ProcessResult(1, "", "no space left") };
            Assert.Contains("no space left", await new AppService(adb, new LogService()).InstallObbsAsync("emu", "com.example.app", bundle));
            Assert.Equal(["rm -f '/sdcard/aep-obb-com.example.app.tar'"], adb.Commands);

            File.Delete(Path.Combine(work, "aep-obb.tar"));
            Directory.CreateDirectory(Path.Combine(work, "aep-obb.tar")); // now it can't be written
            Assert.Contains("couldn't be packed", await new AppService(new TransferFakeAdb(), new LogService()).InstallObbsAsync("emu", "com.example.app", bundle));
        }
        finally { Directory.Delete(work, true); }
    }

    private sealed class TransferFakeAdb : AdbService
    {
        public TransferFakeAdb() : base(new SdkLocator(), new LogService()) { }

        public string? Pulled { get; init; }
        public ProcessResult PushResult { get; init; } = new(0, "", "");
        public string? PushedCopy { get; init; }
        public List<string> Commands { get; } = [];

        public override Task<ProcessResult> PushAsync(string serial, string local, string remote, CancellationToken ct = default)
        {
            if (PushedCopy is not null) File.Copy(local, PushedCopy);
            return Task.FromResult(PushResult);
        }

        public override Task<ProcessResult> InstallAsync(string serial, IEnumerable<string> apkPaths, CancellationToken ct = default)
            => Task.FromResult(new ProcessResult(0, "Success", ""));

        public override Task<ProcessResult> PullAsync(string serial, string remote, string local, CancellationToken ct = default)
        {
            File.Copy(Pulled!, local);
            return Task.FromResult(new ProcessResult(0, "", ""));
        }

        public override Task<ProcessResult> ShellAsync(string serial, string command, CancellationToken ct = default)
        {
            Commands.Add(command);
            return Task.FromResult(new ProcessResult(0, command.StartsWith("stat -c %u") ? "10001\n" : "OK\n", ""));
        }

        public override Task<ProcessResult> RootShellAsync(string serial, string command, CancellationToken ct = default)
            => ShellAsync(serial, command, ct);
    }

    [Fact]
    public async Task ImportAppData_CleansRemoteTar_WhenUidLookupFails()
    {
        var adb = new ImportCleanupFakeAdb();
        var service = new AppService(adb, new LogService());
        var zip = WriteImportZip("com.example.app");
        try
        {
            var ok = await service.ImportAppDataAsync("emu", zip);

            Assert.False(ok);
            Assert.Contains("/sdcard/aep-import-com.example.app.tar", adb.Cleanup);
        }
        finally
        {
            try { File.Delete(zip); } catch { }
        }
    }

    private static PaxTarEntry FileEntry(string name, string content)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        return new PaxTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(bytes),
        };
    }

    private static string WriteTar(params TarEntry[] entries)
    {
        var path = Path.Combine(Path.GetTempPath(), $"aep-tar-{Guid.NewGuid():N}.tar");
        using var fs = File.Create(path);
        using var writer = new TarWriter(fs, TarEntryFormat.Pax, leaveOpen: false);
        foreach (var entry in entries)
            writer.WriteEntry(entry);
        return path;
    }

    private static string WriteImportZip(string pkg)
    {
        var root = Path.Combine(Path.GetTempPath(), $"aep-importzip-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var zip = Path.Combine(Path.GetTempPath(), $"aep-importzip-{Guid.NewGuid():N}.zip");
        try
        {
            File.WriteAllText(Path.Combine(root, "metadata.json"),
                $$"""{ "package": "{{pkg}}", "uid": 10001, "exported": "2026-01-01T00:00:00Z", "version": 1 }""");
            var tar = Path.Combine(root, $"{pkg}.tar");
            using (var fs = File.Create(tar))
            using (var writer = new TarWriter(fs, TarEntryFormat.Pax, leaveOpen: false))
            {
                writer.WriteEntry(FileEntry($"{pkg}/files/prefs.xml", "ok"));
            }
            ZipFile.CreateFromDirectory(root, zip);
            return zip;
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private sealed class ImportCleanupFakeAdb : AdbService
    {
        public ImportCleanupFakeAdb() : base(new SdkLocator(), new LogService()) { }

        public List<string> Cleanup { get; } = new();

        public override Task<ProcessResult> PushAsync(string serial, string local, string remote, CancellationToken ct = default)
            => Task.FromResult(new ProcessResult(0, "ok", ""));

        public override Task<ProcessResult> ShellAsync(string serial, string command, CancellationToken ct = default)
            => Task.FromResult(new ProcessResult(0, "ok", ""));

        public override Task<ProcessResult> RootShellAsync(string serial, string command, CancellationToken ct = default)
        {
            if (command.Contains("rm -f ", StringComparison.Ordinal))
            {
                Cleanup.Add(command[(command.IndexOf("rm -f ", StringComparison.Ordinal) + "rm -f ".Length)..].Trim().Trim('\''));
                return Task.FromResult(new ProcessResult(0, "ok", ""));
            }
            if (command.Contains("stat -c %u", StringComparison.Ordinal))
                return Task.FromResult(new ProcessResult(1, "", "missing"));
            return Task.FromResult(new ProcessResult(0, "ok", ""));
        }
    }
}
