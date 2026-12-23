using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using AndroidEmulatorPlus.Helpers;
using AndroidEmulatorPlus.Models;
using AndroidEmulatorPlus.Services;
using AndroidEmulatorPlus.ViewModels;
using Xunit;

namespace AndroidEmulatorPlus.Tests;

/// <summary>
/// Rooting from start to end with a made-up SDK, a stand-in emulator and a script in rootAVD's place. The script runs in
/// the real Git Bash, in the folder and with the environment the app gives it.
/// </summary>
public sealed class RootServiceTests : IDisposable
{
    private const string Serial = "emulator-5556", TabletSerial = "emulator-5554";
    private static readonly byte[] Stock = Lz4("stock ramdisk"), Patched = Lz4("stock ramdisk KEEPVERITY=true");

    private readonly string _dir = Directory.CreateTempSubdirectory("aep-root-").FullName;
    private readonly SdkLocator _sdk;
    private readonly LogService _log = new();
    private readonly ConcurrentQueue<LogEntry> _entries = new();
    private readonly FakeEmulator _emu;
    private readonly FakeAdb _adb;
    private readonly TestRoot _root;

    public RootServiceTests()
    {
        _log.EntryAdded += _entries.Enqueue;
        Directory.CreateDirectory(Path.Combine(Image, "data", "misc", "modem_simulator"));
        File.WriteAllText(Path.Combine(Image, "data", "misc", "modem_simulator", "sim.xml"), "sim");
        File.WriteAllBytes(StockPath, Stock);
        File.WriteAllText(Path.Combine(Image, "source.properties"), "Pkg.Revision=7\nAndroidVersion.ApiLevel=36\nSystemImage.Abi=x86_64\n");
        foreach (var avd in new[] { "Pixel", "Tablet" })
        {
            Directory.CreateDirectory(Avd(avd));
            File.WriteAllText(Path.Combine(Avd(avd), "config.ini"), "image.sysdir.1=system-images\\android-36\\play\\x86_64\\\n");
            File.WriteAllText(Path.Combine(_dir, "avd", avd + ".ini"), "");
        }
        WriteMagisk("x86_64");
        File.WriteAllBytes(Path.Combine(_dir, "patched.img"), Patched);
        Script();

        _sdk = new SdkLocator(Path.Combine(_dir, "sdk"), Path.Combine(_dir, "avd"));
        _emu = new FakeEmulator(_sdk, _log, _dir);
        _adb = new FakeAdb(_emu);
        _root = new TestRoot(_sdk, _adb, _log, _emu, _dir);
    }

    public void Dispose()
    {
        _emu.TurnOff();
        foreach (var avd in _emu.RunningAvdNames) _emu.TryKill(avd);
        for (var i = 0; ; i++)
        {
            try { Directory.Delete(_dir, true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && i < 50) { Thread.Sleep(100); }
        }
    }

    private string Image => Path.Combine(_dir, "sdk", "system-images", "android-36", "play", "x86_64");
    private string StockPath => Path.Combine(Image, "ramdisk.img");
    private string Avd(string name) => Path.Combine(_dir, "avd", name + ".avd");
    private string Own => AvdRoot.RamdiskOf(Avd("Pixel"));
    private string Snapshot => Path.Combine(Avd("Pixel"), "snapshots", "default_boot", "snapshot.pb");

    /// <summary>What the script does after it has noted how it was called. By default everything goes well.</summary>
    private void Script(string steps = "cp \"$F/patched.img\" \"$ANDROID_HOME/$1\"; cp Magisk.zip Apps/Magisk.apk; rm \"$F/on-Pixel\"")
        => File.WriteAllText(Path.Combine(_dir, "rootAVD.sh"),
            $"F='{_dir.Replace('\\', '/')}'\necho \"$ANDROID_SERIAL $1\" > \"$F/seen\"; ls -A > \"$F/files\"\necho working\n{steps}\n");

    private void WriteMagisk(string abi)
    {
        using var apk = new ZipArchive(File.Create(Path.Combine(_dir, "magisk.apk")), ZipArchiveMode.Create);
        apk.CreateEntry($"lib/{abi}/libmagisk.so");
    }

    /// <summary>A snapshot.pb with the fields a real one has, down to the double backslash in the image's folder.</summary>
    private void WriteSnapshot(string ramdisk, string avd = "Pixel")
    {
        static byte[] Number(long value)
        {
            var bytes = new List<byte>();
            for (; value > 127; value >>= 7) bytes.Add((byte)(value & 127 | 128));
            return [.. bytes, (byte)value];
        }
        static byte[] Block(byte field, byte[] content) => [(byte)(field << 3 | 2), .. Number(content.Length), .. content];
        static byte[] Entry(byte type, string path, long size, DateTime time) => Block(3,
            [8, type, .. Block(2, Encoding.UTF8.GetBytes(path)), 24, 1, 32, .. Number(size), 40, .. Number(new DateTimeOffset(time).ToUnixTimeSeconds())]);

        var file = new FileInfo(ramdisk);
        var folder = Path.Combine(Avd(avd), "snapshots", "default_boot");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "snapshot.pb"),
        [
            8, 1, .. Entry(2, Image + @"\\kernel-ranchu", 23605376, DateTime.UtcNow),
            .. Entry(7, file.DirectoryName + @"\\" + file.Name, file.Length, file.LastWriteTimeUtc), .. Block(4, [8, 1]),
        ]);
    }

    private Task<bool> RootAsync() => _root.RootAsync("Pixel", null, null, null, null, CancellationToken.None);

    private Task<bool> AskForRootAsync(string serial = Serial) => _root.CheckRootAsync(serial, 1, CancellationToken.None);

    private bool ColdBoots(string avd) => AvdRoot.ForLaunch(_sdk.SdkRoot, Avd(avd)).ColdBoot;

    /// <summary>A file with the outer shape of an LZ4 ramdisk: a magic number, then a size and that many bytes.</summary>
    private static byte[] Lz4(string text) => [0x02, 0x21, 0x4C, 0x18, .. BitConverter.GetBytes(text.Length), .. Encoding.ASCII.GetBytes(text)];

    private static byte[] Gzip(string text)
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionMode.Compress)) gzip.Write(Encoding.ASCII.GetBytes(text));
        return packed.ToArray();
    }

    [ShellFact]
    public async Task One_AVD_is_rooted_and_the_system_image_and_its_other_AVDs_stay_as_they_are()
    {
        var before = Directory.GetFiles(Image, "*", SearchOption.AllDirectories);
        WriteSnapshot(StockPath);

        Assert.True(await RootAsync());

        Assert.Equal(Stock, File.ReadAllBytes(StockPath));
        Assert.Equal(before, Directory.GetFiles(Image, "*", SearchOption.AllDirectories));
        Assert.Equal(Patched, File.ReadAllBytes(Own));
        Assert.Equal("sim", File.ReadAllText(Path.Combine(AvdRoot.FolderOf(Avd("Pixel")), "data", "misc", "modem_simulator", "sim.xml")));
        Assert.Equal($"{Serial} system-images/ramdisk.img", File.ReadAllText(Path.Combine(_dir, "seen")).Trim());
        Assert.Equal(["Apps", "Magisk.zip", "rootAVD.sh", "system-images"], File.ReadAllLines(Path.Combine(_dir, "files")).Order(StringComparer.Ordinal));
        Assert.Empty(Directory.GetDirectories(_root.CacheRoot));

        // It wasn't running, so it was started, patched, and started again from scratch with its own ramdisk.
        Assert.Equal(["-avd Pixel", $"-avd Pixel -no-snapshot-load -ramdisk {Own}"], _emu.Launches);
        var receipt = AvdRoot.Load(Avd("Pixel"))!;
        Assert.Equal((Image, "7", "36", "x86_64"), (receipt.Image, receipt.ImageRevision, receipt.ApiLevel, receipt.Abi));
        Assert.Equal((AvdRoot.Sha256(Stock), AvdRoot.Sha256(Patched)), (receipt.StockSha256, receipt.PatchedSha256));
        Assert.Equal((RootService.TestedMagisk, RootService.RootAvdPinnedRef), (receipt.MagiskVersion, receipt.RootAvdCommit));
        Assert.Equal(HashVerificationService.ComputeSha256(Path.Combine(_dir, "rootAVD.sh")), receipt.RootAvdSha256);
        Assert.True(Assert.Single(receipt.Checks).Rooted);

        await _emu.StopAsync();
        _emu.Launch("Tablet");
        Assert.Equal("-avd Tablet", _emu.Launches.Last());
        Assert.False(await AskForRootAsync(TabletSerial));
        Assert.Null(AvdRoot.Load(Avd("Tablet")));
    }

    [ShellTheory]
    [InlineData("exit 3", "exit code 3")]
    [InlineData("exit 0", "Magisk isn't in the ramdisk")]
    [InlineData("cp Magisk.zip Apps/Magisk.apk; head -c 36 \"$F/patched.img\" > \"$ANDROID_HOME/$1\"", "damaged")]
    [InlineData("cp Magisk.zip Apps/Magisk.apk; gzip -c \"$F/patched.img\" > \"$ANDROID_HOME/$1\"", "damaged")]
    [InlineData("cp \"$F/patched.img\" \"$ANDROID_HOME/$1\"; echo other > Apps/Magisk.apk", "didn't use the Magisk")]
    [InlineData("cp \"$F/patched.img\" \"$ANDROID_HOME/$1\"", "didn't use the Magisk")]
    public async Task A_patch_that_went_wrong_changes_nothing(string steps, string reason)
    {
        Script(steps);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(RootAsync);

        Assert.Contains(reason, error.Message);
        Assert.Contains("working", error.Message);
        Assert.Equal(steps.Contains("echo other"), error.Message.Contains("remove that app"));
        Assert.False(Directory.Exists(AvdRoot.FolderOf(Avd("Pixel"))));
        Assert.Equal(Stock, File.ReadAllBytes(StockPath));
        Assert.Empty(Directory.GetDirectories(_root.CacheRoot));
        Assert.Single(_emu.Launches);
    }

    [Fact]
    public async Task Rooting_is_refused_when_the_AVD_or_its_image_is_not_what_it_seems()
    {
        async Task Refused(string reason)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _root.PlanAsync("Pixel", CancellationToken.None));
            Assert.Contains(reason, error.Message);
        }

        await Refused("isn't running");
        // Another AVD that's running is never taken for this one.
        _emu.Launch("Tablet");
        await Refused("isn't running");
        await _emu.StopAsync();
        _emu.Launch("Pixel");
        var plan = await _root.PlanAsync("Pixel", CancellationToken.None);
        Assert.Equal((Serial, StockPath), (plan.Serial, plan.Ramdisk));

        _adb.Build = "35\nx86_64";
        await Refused("runs API 35");
        _adb.Build = "36\narm64-v8a";
        await Refused("on arm64-v8a");
        _adb.Build = "";
        await Refused("didn't say");
        _adb.Build = "36\nx86_64";
        File.WriteAllBytes(StockPath, Patched);
        await Refused("already has Magisk");
        File.Delete(StockPath);
        await Refused("isn't installed");
    }

    [ShellFact]
    public async Task The_other_emulators_are_left_alone_while_one_AVD_is_rooted()
    {
        _emu.Launch("Tablet");

        Assert.True(await RootAsync());

        Assert.StartsWith(Serial, File.ReadAllText(Path.Combine(_dir, "seen")));
        Assert.Equal([Serial], _adb.Asked.Distinct());
        Assert.Empty(_adb.Killed);
        Assert.Contains("Tablet", _emu.RunningAvdNames);
        Assert.Single(_emu.Launches, l => l.Contains("Tablet"));
    }

    [ShellFact]
    public async Task An_emulator_that_does_not_shut_down_after_the_patch_is_asked_again()
    {
        Script("cp \"$F/patched.img\" \"$ANDROID_HOME/$1\"; cp Magisk.zip Apps/Magisk.apk");
        _emu.Launch("Tablet");

        Assert.True(await RootAsync());

        Assert.Equal([Serial], _adb.Killed);
        Assert.Contains("Tablet", _emu.RunningAvdNames);
    }

    [ShellFact]
    public async Task An_emulator_that_took_over_the_serial_is_not_stopped_or_asked()
    {
        Script("cp \"$F/patched.img\" \"$ANDROID_HOME/$1\"; cp Magisk.zip Apps/Magisk.apk; rm \"$F/on-Pixel\"; touch \"$F/on-Tablet\" \"$F/swapped\"");

        Assert.True(await RootAsync());

        Assert.Empty(_adb.Killed);
        Assert.Equal(["emulator-5558"], _adb.Asked.Distinct());
        Assert.True(File.Exists(Path.Combine(_dir, "on-Tablet")));
    }

    [ShellFact]
    public async Task Canceling_the_wait_after_the_patch_still_ends_with_the_right_start()
    {
        Script("cp \"$F/patched.img\" \"$ANDROID_HOME/$1\"; cp Magisk.zip Apps/Magisk.apk");
        using var cancel = new CancellationTokenSource();
        var status = new Now(s => { if (s.Contains("shut down")) cancel.Cancel(); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _root.RootAsync("Pixel", null, status, null, null, cancel.Token));

        // It was still the stock system that saved this one, after the receipt was written.
        WriteSnapshot(StockPath);
        await _emu.StopAsync();
        _emu.Launch("Pixel");
        Assert.Equal($"-avd Pixel -no-snapshot-load -ramdisk {Own}", _emu.Launches.Last());
    }

    [ShellFact]
    public async Task Magisk_that_does_not_run_on_the_AVD_is_refused_before_the_script_runs()
    {
        WriteMagisk("arm64-v8a");
        Assert.Contains("doesn't run on x86_64", (await Assert.ThrowsAsync<InvalidOperationException>(RootAsync)).Message);
        Assert.False(File.Exists(Path.Combine(_dir, "seen")));
    }

    [ShellFact]
    public async Task Root_only_counts_once_su_answers_and_each_boot_keeps_its_own_answer()
    {
        _adb.Granted = false;
        Assert.False(await RootAsync());
        var refused = Assert.Single(AvdRoot.Load(Avd("Pixel"))!.Checks);
        Assert.Equal((false, "Permission denied"), (refused.Rooted, refused.Answer));

        _adb.Granted = true;
        Assert.True(await AskForRootAsync());
        var granted = Assert.Single(AvdRoot.Load(Avd("Pixel"))!.Checks);
        Assert.Equal((refused.BootId, true), (granted.BootId, granted.Rooted));

        await _emu.StopAsync();
        _emu.Launch("Pixel");
        _adb.Granted = false;
        Assert.False(await AskForRootAsync());
        Assert.Equal([true, false], AvdRoot.Load(Avd("Pixel"))!.Checks.Select(c => c.Rooted));
    }

    [ShellFact]
    public async Task An_updated_system_image_starts_without_the_old_ramdisk()
    {
        await RootAsync();
        await _emu.StopAsync();
        File.WriteAllBytes(StockPath, Lz4("stock ramdisk of the update"));

        _emu.Launch("Pixel");

        Assert.Equal("-avd Pixel", _emu.Launches.Last());
        WriteSnapshot(Own);
        Assert.True(ColdBoots("Pixel"));
        Assert.Contains(_entries, e => e.Level == LogLevel.Warning && e.Text.Contains("starts without root"));
    }

    [ShellFact]
    public async Task A_missing_or_damaged_ramdisk_is_reported_and_not_used()
    {
        int Warnings() => _entries.Count(e => e.Level == LogLevel.Warning && e.Text.Contains("starts without root"));
        await RootAsync();
        await _emu.StopAsync();
        File.WriteAllBytes(Own, Lz4("something else"));
        _emu.Launch("Pixel");
        Assert.Equal(("-avd Pixel", 1), (_emu.Launches.Last(), Warnings()));
        await _emu.StopAsync();

        File.Delete(Own);
        _emu.Launch("Pixel");
        Assert.Equal(("-avd Pixel", 2), (_emu.Launches.Last(), Warnings()));
        await _emu.StopAsync();

        Assert.True(await _root.UnrootAsync("Pixel", CancellationToken.None));
        _emu.Launch("Pixel");
        Assert.Equal(2, Warnings());
    }

    [ShellFact]
    public async Task Unrooting_deletes_the_copy_and_the_next_start_ignores_the_rooted_snapshot()
    {
        Task<bool> Unroot() => _root.UnrootAsync("Pixel", CancellationToken.None);
        await RootAsync();
        Assert.Contains("Stop 'Pixel' first", (await Assert.ThrowsAsync<InvalidOperationException>(Unroot)).Message);
        Assert.True(File.Exists(Own));
        await _emu.StopAsync();
        WriteSnapshot(Own);

        Assert.True(await Unroot());

        Assert.False(File.Exists(Own));
        Assert.Equal(Stock, File.ReadAllBytes(StockPath));
        _emu.Launch("Pixel");
        Assert.Equal("-avd Pixel -no-snapshot-load", _emu.Launches.Last());
        await _emu.StopAsync();
        WriteSnapshot(StockPath);
        _emu.Launch("Pixel");
        Assert.Equal("-avd Pixel", _emu.Launches.Last());
        await _emu.StopAsync();
        Assert.False(await Unroot());
    }

    [Fact]
    public void A_quick_boot_snapshot_only_loads_with_the_ramdisk_it_was_saved_with()
    {
        foreach (var avd in new[] { "Pixel", "Tablet" }) Assert.False(ColdBoots(avd));
        Directory.CreateDirectory(AvdRoot.FolderOf(Avd("Pixel")));
        File.WriteAllBytes(Own, Patched);
        AvdRoot.Update(Avd("Pixel"), _ => new RootReceipt { StockSha256 = AvdRoot.Sha256(Stock), PatchedSha256 = AvdRoot.Sha256(Patched) });

        WriteSnapshot(Own);
        Assert.Equal(new AvdRoot.LaunchNeeds(Own, ColdBoot: false, Outdated: false), AvdRoot.ForLaunch(_sdk.SdkRoot, Avd("Pixel")));
        // Rooted again, with a ramdisk that happens to be just as long.
        File.SetLastWriteTimeUtc(Own, DateTime.UtcNow.AddMinutes(1));
        Assert.True(ColdBoots("Pixel"));
        WriteSnapshot(StockPath);
        Assert.True(ColdBoots("Pixel"));
        foreach (var damaged in new byte[][] { [], "state"u8.ToArray(), File.ReadAllBytes(Snapshot)[..^20] })
        {
            File.WriteAllBytes(Snapshot, damaged);
            Assert.True(ColdBoots("Pixel"));
        }

        // An AVD that was never rooted cold boots only when its system image has changed under the snapshot.
        WriteSnapshot(StockPath, "Tablet");
        Assert.False(ColdBoots("Tablet"));
        File.WriteAllBytes(StockPath, Patched);
        Assert.True(ColdBoots("Tablet"));
        File.WriteAllText(Path.Combine(Avd("Tablet"), "snapshots", "default_boot", "snapshot.pb"), "state");
        Assert.False(ColdBoots("Tablet"));
    }

    [Fact]
    public void A_system_image_patched_by_an_older_version_gets_its_stock_copy_back()
    {
        Assert.Null(_root.PatchedSystemImage("Pixel"));

        File.WriteAllBytes(StockPath, Patched);
        Assert.Equal((StockPath, (string?)null), _root.PatchedSystemImage("Pixel"));
        // An older version could save an image that was patched already as the "original".
        File.WriteAllBytes(StockPath + ".original", Patched);
        File.WriteAllBytes(StockPath + ".backup", Stock);
        var found = _root.PatchedSystemImage("Pixel")!.Value;
        Assert.Equal(StockPath + ".backup", found.Backup);

        _root.RestoreSystemImage(found.Ramdisk, found.Backup!);
        Assert.Equal(Stock, File.ReadAllBytes(StockPath));
        Assert.Null(_root.PatchedSystemImage("Pixel"));
    }

    [Fact]
    public async Task Cached_downloads_are_checked_every_time_and_wrong_ones_never_stay()
    {
        var file = Path.Combine(_root.CacheRoot, "tool");
        var good = AvdRoot.Sha256("good"u8.ToArray());

        _root.Download = "good";
        await _root.Fetch(file, good);
        await _root.Fetch(file, good);
        Assert.Equal(1, _root.Downloads);

        File.WriteAllText(file, "tampered");
        await _root.Fetch(file, good);
        Assert.Equal((2, "good"), (_root.Downloads, File.ReadAllText(file)));

        File.WriteAllText(file, "tampered");
        _root.Download = "bad";
        Assert.Contains("isn't the expected file", (await Assert.ThrowsAsync<InvalidOperationException>(() => _root.Fetch(file, good))).Message);
        Assert.False(File.Exists(file));
        // The script and the tested Magisk go through the same check.
        Assert.Contains(RootService.RootAvdSha256, (await Assert.ThrowsAsync<InvalidOperationException>(_root.RealScript)).Message);
        Assert.Contains("isn't the expected file", (await Assert.ThrowsAsync<InvalidOperationException>(() => _root.RealMagisk(null))).Message);
        Assert.Empty(Directory.GetFiles(_root.CacheRoot));
    }

    [Fact]
    public async Task A_newer_Magisk_needs_a_hash_from_GitHub()
    {
        _root.Download = "newer";
        const string url = "https://github.com/topjohnwu/Magisk/releases/download/v99.1/Magisk-v99.1.apk";
        Assert.Contains("lists no SHA-256", (await Assert.ThrowsAsync<InvalidOperationException>(
            () => _root.RealMagisk(new DownloadService.MagiskAsset("v99.1", url, null)))).Message);
        Assert.Equal(0, _root.Downloads);

        var magisk = await _root.RealMagisk(new DownloadService.MagiskAsset("v99.1", url, AvdRoot.Sha256("newer"u8.ToArray())));
        Assert.Equal(("v99.1", "newer"), (magisk.Version, File.ReadAllText(magisk.Path)));
    }

    [Fact]
    public void The_next_step_says_where_to_allow_Shell_once_Magisk_stopped_asking()
    {
        Assert.Contains("Grant when Magisk asks", RootService.NextStep("v30.7"));
        Assert.Contains("Grant when Magisk asks", RootService.NextStep("v31.0"));
        Assert.Contains("Superuser tab", RootService.NextStep("v31.1"));
        Assert.Contains("Superuser tab", RootService.NextStep("v32.0"));
    }

    [ShellFact]
    public async Task Headless_root_succeeds_only_when_su_answers_and_installs_on_that_AVD()
    {
        var apk = Path.Combine(_dir, "app.apk");
        File.WriteAllText(apk, "apk");

        Assert.Equal(0, await HeadlessRunner.RunAvdAsync(_root, _adb, _log, "Pixel", rootIt: true, [apk]));
        Assert.Equal([$"{Serial} {apk}"], _adb.Installed);

        _adb.Granted = false;
        Assert.Equal(1, await HeadlessRunner.RunAvdAsync(_root, _adb, _log, "Pixel", rootIt: true, []));
        Assert.Equal(0, await HeadlessRunner.RunAvdAsync(_root, _adb, _log, "Pixel", rootIt: false, []));

        // Without internet the downloads fail with an error of their own kind.
        _root.Offline = true;
        Assert.Equal(1, await HeadlessRunner.RunAvdAsync(_root, _adb, _log, "Pixel", rootIt: true, []));
    }

    [ShellFact]
    public async Task Verify_asks_the_AVD_chosen_on_the_page_and_a_refresh_keeps_that_choice()
    {
        _emu.Launch("Pixel");
        _emu.Launch("Tablet");
        var page = NewPage();
        await page.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("Pixel", page.SelectedAvd?.Name);
        page.SelectedAvd = page.Avds.Single(a => a.Name == "Tablet");

        await page.VerifyCommand.ExecuteAsync(null);

        Assert.Equal([TabletSerial], _adb.Asked.Distinct());
        Assert.Equal("Tablet", page.SelectedAvd?.Name);
        Assert.Contains(_entries, e => e.Level == LogLevel.Warning && e.Text.Contains("root in 'Tablet' yet"));

        // Magisk can answer as root and still not save the rule.
        page.SelectedAvd = page.Avds.Single(a => a.Name == "Pixel");
        await page.VerifyCommand.ExecuteAsync(null);
        Assert.Contains(_entries, e => e.Level == LogLevel.Warning && e.Text.Contains("root in 'Pixel' yet"));
        await _emu.StopAsync();
        Assert.True(await RootAsync());
        await page.VerifyCommand.ExecuteAsync(null);
        Assert.Contains(_entries, e => e.Level == LogLevel.Success && e.Text == "'Pixel' is rooted.");
        _adb.SavesPolicy = true;
        await page.VerifyCommand.ExecuteAsync(null);
        Assert.Contains(_entries, e => e.Level == LogLevel.Success && e.Text.Contains("always allows the shell"));

        File.Delete(Path.Combine(_dir, "avd", "Pixel.ini"));
        await page.RefreshCommand.ExecuteAsync(null);
        Assert.Null(page.SelectedAvd);
    }

    private RootViewModel NewPage()
    {
        var hash = new HashVerificationService(_log);
        var download = new DownloadService(_log, new SettingsService(_log));
        return new RootViewModel(_root, _adb, new AvdService(_sdk, _log), _log, new DeviceMonitor(_adb, _log, _sdk), new ActiveDeviceContext(), _sdk,
            new MagiskService(_adb, download, _log, hash), new CaCertService(_adb, _log), new FridaService(_adb, download, _log, hash), new NoToast(), new AppLifetime(_log));
    }

    [Fact]
    public async Task A_headless_launch_says_whether_the_AVD_started()
    {
        Assert.Equal(0, await HeadlessRunner.RunLaunchAsync(_emu, "Pixel", TimeSpan.FromMilliseconds(500)));
        Assert.Equal(["Pixel"], _emu.RunningAvdNames);
        Assert.Equal(1, await HeadlessRunner.RunLaunchAsync(_emu, "no/such name", TimeSpan.FromSeconds(30)));
        _emu.Broken = true;
        Assert.Equal(1, await HeadlessRunner.RunLaunchAsync(_emu, "Tablet", TimeSpan.FromSeconds(30)));
        Assert.Contains(_entries, e => e.Level == LogLevel.Error && e.Text.Contains("'Tablet' failed to start"));
    }

    [ShellFact]
    public async Task An_emulator_that_stops_before_Android_is_up_ends_the_run_at_once()
    {
        _emu.Broken = true;
        var watch = Stopwatch.StartNew();
        Assert.Equal(1, await HeadlessRunner.RunAvdAsync(_root, _adb, _log, "Pixel", rootIt: true, []));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), watch.Elapsed.ToString());
    }

    [Fact]
    public void Patched_and_damaged_ramdisks_are_recognized_in_both_formats()
    {
        foreach (var pack in new Func<string, byte[]>[] { Lz4, Gzip })
        {
            Assert.False(AvdRoot.IsPatched(pack("stock ramdisk")));
            Assert.True(AvdRoot.IsPatched(pack("stock ramdisk KEEPVERITY=true")));
            Assert.True(AvdRoot.IsWhole(pack("stock ramdisk")));
            Assert.False(AvdRoot.IsWhole(pack("stock ramdisk")[..^3]));
        }
        Assert.True(AvdRoot.IsWhole([.. Lz4("one"), .. Lz4("two")]));
        // Android 11's ramdisks are two gzip files in one.
        byte[] joined = [.. Gzip("stock ramdisk"), .. Gzip("KEEPVERITY=true")];
        Assert.True(AvdRoot.IsWhole(joined));
        Assert.True(AvdRoot.IsPatched(joined));
        Assert.False(AvdRoot.IsWhole(joined[..^3]));
        Assert.False(AvdRoot.IsWhole([.. Gzip("stock ramdisk")[..^3], .. Gzip("KEEPVERITY=true")]));
        Assert.False(AvdRoot.IsWhole("not a ramdisk"u8.ToArray()));
        Assert.False(AvdRoot.IsWhole([]));
    }

    [Fact]
    public async Task The_desktop_shortcut_starts_the_AVD_through_the_app()
    {
        // A copy of cmd.exe stands in for the app. It runs what it reads, which here is a command that writes down how it was called.
        var app = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, "Zoë 100% (x86)")).FullName, "App.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), app);
        var shortcut = Path.Combine(_dir, "Emulator - Pixel.cmd");
        File.WriteAllText(shortcut, AvdService.ShortcutScript(app, "Pixel"));

        using var cmd = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c \"\"{shortcut}\"\"")
        {
            WorkingDirectory = _dir, RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
        })!;
        await cmd.StandardInput.WriteAsync("echo %CMDCMDLINE%>called.txt\r\nexit 5\r\n");
        cmd.StandardInput.Close();
        var said = await cmd.StandardOutput.ReadToEndAsync();
        await cmd.WaitForExitAsync();

        // cmd puts two spaces between a program it starts and the options.
        Assert.Equal($"\"{app}\"  --headless --launch \"Pixel\"", File.ReadAllText(Path.Combine(_dir, "called.txt")).Trim());
        // The window stays open when it didn't work.
        Assert.EndsWith(". . .", said.TrimEnd());
    }

    /// <summary>Reports right away, where Progress reports some time later.</summary>
    private sealed class Now(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    private sealed class NoToast : ToastService
    {
        public override void Show(string title, string body) { }
    }

    /// <summary>Runs for as long as its AVD's file exists. The script deletes the file, the way rootAVD shuts Android down.</summary>
    private sealed class FakeEmulator(SdkLocator sdk, LogService log, string dir) : EmulatorService(sdk, log)
    {
        public List<string> Launches { get; } = [];
        public bool Broken { get; set; }

        public bool IsSwapped => File.Exists(Path.Combine(dir, "swapped"));
        public bool IsOn(string avd) => File.Exists(Path.Combine(dir, "on-" + avd));
        public void TurnOff(string avd = "*") { foreach (var file in Directory.GetFiles(dir, "on-" + avd)) File.Delete(file); }

        protected override Process Start(IReadOnlyList<string> args)
        {
            Launches.Add(string.Join(" ", args));
            if (Broken) return ProcessRunner.StartDetached("cmd.exe", ["/c", "exit 1"]);
            File.WriteAllText(Path.Combine(dir, "on-" + args[1]), "");
            return ProcessRunner.StartDetached("cmd.exe", ["/c", $"for /l %i in (1,1,600) do @if exist on-{args[1]} (ping -n 2 127.0.0.1 >nul) else exit"], dir);
        }

        public async Task StopAsync()
        {
            TurnOff();
            for (var i = 0; i < 300 && RunningAvdNames.Count > 0; i++) await Task.Delay(50);
            Assert.Empty(RunningAvdNames);
        }
    }

    private sealed class FakeAdb(FakeEmulator emulator) : AdbService(new SdkLocator(), new LogService())
    {
        public bool Granted { get; set; } = true;
        public string Build { get; set; } = "36\nx86_64";
        public bool SavesPolicy { get; set; }
        public List<string> Installed { get; } = [];
        /// <summary>The serials that were asked for root, and those that were told to stop.</summary>
        public ConcurrentQueue<string> Asked { get; } = new();
        public List<string> Killed { get; } = [];

        /// <summary>The tablet is listed first. Once the serials are swapped, it has the one the phone had.</summary>
        private IEnumerable<(string Avd, string Serial)> Running()
        {
            var swapped = emulator.IsSwapped;
            return new[] { ("Tablet", swapped ? Serial : TabletSerial), ("Pixel", swapped ? "emulator-5558" : Serial) }.Where(e => emulator.IsOn(e.Item1));
        }

        private string AvdOn(string serial) => Running().Single(e => e.Serial == serial).Avd;

        public override Task<List<Device>> ListDevicesAsync(CancellationToken ct = default)
            => Task.FromResult(Running().Select(e => new Device(e.Serial, "device", "", "", true)).ToList());

        public override Task<ProcessResult> EmuKillAsync(string serial, CancellationToken ct = default)
        {
            Killed.Add(serial);
            emulator.TurnOff(AvdOn(serial));
            return Task.FromResult(new ProcessResult(0, "OK: killing emulator, bye bye", ""));
        }

        public override Task<ProcessResult> ShellAsync(string serial, string command, CancellationToken ct = default)
        {
            // An emulator that has just gone away answers nothing.
            if (!Running().Any(e => e.Serial == serial)) return Task.FromResult(new ProcessResult(1, "", $"adb: device '{serial}' not found"));
            return Task.FromResult(new ProcessResult(0, command switch
            {
                "getprop ro.kernel.qemu.avd_name" => AvdOn(serial),
                "getprop sys.boot_completed" => "1",
                "cat /proc/sys/kernel/random/boot_id" => $"boot-{emulator.Launches.Count}",
                _ when command.StartsWith("getprop ro.build.version.sdk;") => Build,
                _ => throw new InvalidOperationException(command),
            } + "\n", ""));
        }

        // The emulator's console says nothing here. The real one would be asked otherwise.
        public override Task<ProcessResult> EmuAsync(string serial, IReadOnlyList<string> command, CancellationToken ct = default)
            => Task.FromResult(new ProcessResult(1, "", "no console"));

        public override Task<ProcessResult> RootShellAsync(string serial, string command, CancellationToken ct = default)
        {
            Asked.Enqueue(serial);
            if (command.StartsWith("magisk --sqlite")) return Task.FromResult(new ProcessResult(SavesPolicy ? 0 : 1, "", ""));
            Assert.Equal("id", command);
            return Task.FromResult(Granted && emulator.Launches.Last(l => l.StartsWith("-avd " + AvdOn(serial))).Contains("-ramdisk")
                ? new ProcessResult(0, "uid=0(root)\n", "")
                : new ProcessResult(1, "", "Permission denied\n"));
        }

        public override Task<ProcessResult> InstallAsync(string serial, IEnumerable<string> apkPaths, CancellationToken ct = default)
        {
            Installed.AddRange(apkPaths.Select(p => $"{serial} {p}"));
            return Task.FromResult(new ProcessResult(0, "Success", ""));
        }
    }

    private sealed class TestRoot : RootService
    {
        private readonly string _dir;

        public TestRoot(SdkLocator sdk, AdbService adb, LogService log, EmulatorService emu, string dir)
            : base(sdk, adb, new DownloadService(log, new SettingsService(log)), log, emu, new HashVerificationService(log))
        {
            _dir = dir;
            CacheRoot = Directory.CreateDirectory(Path.Combine(dir, "cache")).FullName;
            Poll = TimeSpan.FromMilliseconds(50);
            ShutdownLimit = TimeSpan.FromSeconds(3);
        }

        public bool Offline { get; set; }

        public string Download { get; set; } = "";
        public int Downloads { get; private set; }

        public Task Fetch(string path, string sha256) => FetchAsync("https://example.invalid/", path, sha256, null, CancellationToken.None);
        public Task<string> RealScript() => base.RootAvdScriptAsync(CancellationToken.None);
        public Task<MagiskApk> RealMagisk(DownloadService.MagiskAsset? newer) => base.MagiskAsync(newer, null, CancellationToken.None);

        protected override Task<string> RootAvdScriptAsync(CancellationToken ct)
            => Offline ? throw new HttpRequestException("No such host is known.") : Task.FromResult(Path.Combine(_dir, "rootAVD.sh"));

        protected override Task<MagiskApk> MagiskAsync(DownloadService.MagiskAsset? newer, IProgress<(long received, long? total)>? download, CancellationToken ct)
        {
            var path = Path.Combine(_dir, "magisk.apk");
            return Task.FromResult(new MagiskApk(path, TestedMagisk, HashVerificationService.ComputeSha256(path)));
        }

        protected override Task DownloadAsync(string url, string path, IProgress<(long received, long? total)>? progress, CancellationToken ct)
        {
            Downloads++;
            File.WriteAllText(path, Download);
            return Task.CompletedTask;
        }
    }
}
