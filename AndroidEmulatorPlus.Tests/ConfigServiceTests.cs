using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using AndroidEmulatorPlus.Helpers;
using AndroidEmulatorPlus.Models;
using AndroidEmulatorPlus.Services;
using Xunit;

namespace AndroidEmulatorPlus.Tests;

public sealed class ConfigServiceTests : IDisposable
{
    private const long GB = 1024L * 1024 * 1024;
    private static readonly string[] Wiped =
    {
        "userdata-qemu.img", "userdata-qemu.img.qcow2", "userdata.img.qcow2", "cache.img.qcow2", "encryptionkey.img.qcow2",
        @"snapshots\default_boot\ram.bin", @"snapshots\before update\ram.bin",
    };
    private static readonly string[] Kept = { "cache.img", "userdata.img", "encryptionkey.img", "sdcard.img", "sdcard.img.qcow2", "system.img.qcow2" };

    private readonly string _dir = Directory.CreateTempSubdirectory("aep-disk-").FullName;
    private readonly LogService _log = new();
    private readonly ConcurrentQueue<(LogLevel Level, string Text)> _said = new();
    private readonly FakeQemu _qemu;
    private readonly RoomyConfig _config;
    private readonly Avd _avd;

    public ConfigServiceTests()
    {
        _log.EntryAdded += e => _said.Enqueue((e.Level, e.Text));
        _qemu = new FakeQemu(_log);
        _config = new RoomyConfig(_log, _qemu);
        _avd = new Avd { Name = "Pixel", IniPath = "", ConfigPath = PathOf("config.ini"), Config = new() };
        File.WriteAllText(_avd.ConfigPath, "AvdId=Pixel\ndisk.dataPartition.size=8G\n");
    }

    public void Dispose()
    {
        foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_dir, true);
    }

    [Theory]
    [InlineData("8G", true)]
    [InlineData("1024G", true)]
    [InlineData("8g", true)]
    [InlineData("0G", false)]
    [InlineData("G", false)]
    [InlineData("-1G", false)]
    [InlineData("10000G", false)]
    [InlineData("16M", false)]
    [InlineData("", false)]
    public async Task A_size_is_a_whole_number_of_gigabytes(string size, bool accepted)
    {
        Assert.Equal(accepted, await _config.ResizeDiskAsync(_avd, size, wipeData: false, default));
        Assert.Equal(accepted ? size : "8G", SavedSize());
    }

    [Fact]
    public async Task A_wipe_deletes_the_base_image_with_the_overlays_and_snapshots()
    {
        Use(Wiped.Concat(Kept));
        Directory.CreateDirectory(PathOf(".aep-wiped-earlier"));

        Assert.True(await _config.ResizeDiskAsync(_avd, "32G", wipeData: true, default));

        Assert.Equal("32G", SavedSize());
        Assert.Contains("disk.dataPartition.size=8G", File.ReadAllText(_avd.ConfigPath + ".bak"));
        Assert.Equal(Kept.Append("config.ini").Append("config.ini.bak").Order(), Files());
        Assert.False(Directory.Exists(PathOf("snapshots")));
        Assert.Empty(Directory.GetDirectories(_dir));
        Assert.Empty(_qemu.Resized);
        Assert.Contains(_said, s => s.Level == LogLevel.Success);
    }

    [Theory]
    [InlineData("userdata-qemu.img.qcow2")]                 // seen before anything moves
    [InlineData(@"snapshots\default_boot\ram.bin")]         // stops the last move
    [InlineData("config.ini")]                              // stops the save after every move
    public async Task A_wipe_that_cannot_finish_puts_everything_back(string open)
    {
        Use(Wiped.Concat(Kept));
        var before = Files();

        using (new FileStream(PathOf(open), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.False(await _config.ResizeDiskAsync(_avd, "32G", wipeData: true, default));

        Assert.Equal(before, Files());
        Assert.All(Wiped.Concat(Kept), f => Assert.Equal(f, File.ReadAllText(PathOf(f))));
        Assert.Equal("8G", SavedSize());
        Assert.Contains(_said, s => s.Level == LogLevel.Error && s.Text.Contains("othing was changed"));
        Assert.DoesNotContain(_said, s => s.Level == LogLevel.Success);
    }

    [Fact]
    public async Task Old_data_that_cannot_be_deleted_is_reported()
    {
        Use(Wiped);
        File.SetAttributes(PathOf(@"snapshots\default_boot\ram.bin"), FileAttributes.ReadOnly);

        Assert.False(await _config.ResizeDiskAsync(_avd, "32G", wipeData: true, default));

        Assert.Equal("32G", SavedSize());
        Assert.False(File.Exists(PathOf("userdata-qemu.img")));
        var left = Assert.Single(Directory.GetDirectories(_dir));
        Assert.Contains(_said, s => s.Level == LogLevel.Warning && s.Text.Contains(left));
        Assert.DoesNotContain(_said, s => s.Level == LogLevel.Success);
    }

    [Theory]
    [InlineData(38, false)]
    [InlineData(39, true)]
    public async Task A_wipe_needs_the_room_the_emulator_asks_for(int freeGb, bool enough)
    {
        Use(Wiped);
        _config.Free = freeGb * GB;

        Assert.Equal(enough, await _config.ResizeDiskAsync(_avd, "32G", wipeData: true, default));

        Assert.Equal(enough ? "32G" : "8G", SavedSize());
        Assert.Equal(!enough, File.Exists(PathOf("userdata-qemu.img.qcow2")));
    }

    [Fact]
    public async Task Growing_a_used_disk_never_raises_the_size_in_config_ini()
    {
        // With a bigger size there, the emulator deletes the overlay and all the user's data at the next start.
        UseExt4Base(8 * 1024 * 1024);
        Use(new[] { "userdata-qemu.img.qcow2" });
        File.WriteAllText(_avd.ConfigPath, "AvdId=Pixel\ndisk.dataPartition.size=8M\n");
        _qemu.Size = 8 * GB;

        Assert.True(await _config.ResizeDiskAsync(_avd, "32G", wipeData: false, default));

        Assert.Equal((PathOf("userdata-qemu.img.qcow2"), "32G"), Assert.Single(_qemu.Resized));
        Assert.Equal("8M", SavedSize());
        Assert.Contains(_said, s => s.Level == LogLevel.Warning && s.Text.Contains("keeps its old partition size"));
        Assert.DoesNotContain(_said, s => s.Level == LogLevel.Success);
    }

    [Theory]
    [InlineData(64, 0, "", 0, "Making it smaller")]                                                  // shrinking
    [InlineData(null, 0, "", 0, null)]                                                               // qemu-img can't read the image
    [InlineData(8, 1, "qemu-img: Can't resize an image which has snapshots", 1, "saved snapshots")]  // quick boot
    [InlineData(8, 1, "qemu-img: No space left", 1, "No space left")]
    [InlineData(8, 0, "Image resized.", 1, "isn't 32G")]                                             // says yes, does nothing
    public async Task A_grow_that_did_not_happen_is_an_error(int? currentGb, int exitCode, string output, int resizes, string? said)
    {
        Use(new[] { "userdata-qemu.img", "userdata-qemu.img.qcow2" });
        _qemu.Size = currentGb * GB;
        _qemu.Answer = new ProcessResult(exitCode, "", output);

        Assert.False(await _config.ResizeDiskAsync(_avd, "32G", wipeData: false, default));

        Assert.Equal(resizes, _qemu.Resized.Count);
        Assert.Equal("8G", SavedSize());
        if (said is not null) Assert.Contains(_said, s => s.Level == LogLevel.Error && s.Text.Contains(said));
    }

    [Fact]
    public async Task A_running_avd_keeps_its_disk()
    {
        Use(new[] { "userdata-qemu.img", "userdata-qemu.img.qcow2" });
        using (new FileStream(PathOf("userdata-qemu.img.qcow2"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            Assert.False(await _config.ResizeDiskAsync(_avd, "32G", wipeData: false, default));
        Assert.Empty(_qemu.Resized);
        Assert.Contains(_said, s => s.Level == LogLevel.Error && s.Text.Contains("is running"));
    }

    [Fact]
    public async Task An_ext4_disk_without_an_overlay_is_left_to_the_emulator()
    {
        UseExt4Base(4096);

        Assert.True(await _config.ResizeDiskAsync(_avd, "32G", wipeData: false, default));

        Assert.Equal("32G", SavedSize());
        Assert.Empty(_qemu.Resized);
    }

    [Fact]
    public async Task Growing_needs_the_room_for_the_difference()
    {
        UseExt4Base(8 * 1024 * 1024);
        _config.Free = 32 * GB - 8 * 1024 * 1024 - 1;
        Assert.False(await _config.ResizeDiskAsync(_avd, "32G", wipeData: false, default));
        Assert.Equal("8G", SavedSize());
        Assert.Contains(_said, s => s.Level == LogLevel.Error && s.Text.Contains("free"));

        _config.Free++;
        Assert.True(await _config.ResizeDiskAsync(_avd, "32G", wipeData: false, default));
        Assert.Equal("32G", SavedSize());
    }

    [Theory]
    [InlineData("userdata-qemu.img.qcow2")]
    [InlineData(@".aep-wiped-1234\userdata-qemu.img")]
    public async Task An_avd_with_data_but_no_base_image_is_not_taken_for_an_empty_one(string left)
    {
        Use(new[] { left });

        Assert.False(await _config.ResizeDiskAsync(_avd, "32G", wipeData: false, default));

        Assert.Equal("8G", SavedSize());
        Assert.True(File.Exists(PathOf(left)));
        Assert.Contains(_said, s => s.Level == LogLevel.Error && s.Text.Contains(PathOf(left.Split('\\')[0])));
    }

    [Theory]
    [InlineData("35", true, "6G")]
    [InlineData("35", false, "6G")]
    [InlineData("23", true, "2G")]
    [InlineData("23", false, "2G")]
    public async Task A_new_disk_gets_the_size_the_emulator_makes_it(string api, bool wipe, string saved)
    {
        _avd.Config["image.sysdir.1"] = $@"system-images\android-{api}\google_apis\x86_64\";
        if (wipe) Use(Wiped);

        Assert.True(await _config.ResizeDiskAsync(_avd, "2G", wipe, default));

        Assert.Equal(saved, SavedSize());
        Assert.DoesNotContain(_said, s => s.Level == LogLevel.Success && !s.Text.Contains(saved));
    }

    [Theory]
    [InlineData("8G", "8M")]
    [InlineData("8589934592", "8M")]
    [InlineData("9M", "8M")]
    [InlineData("8GiB", "8M")]
    [InlineData("8M", "8M")]
    [InlineData("4M", "4M")]
    [InlineData("8192K", "8192K")]
    [InlineData("lots", "lots")]
    public async Task A_start_or_a_resize_puts_a_size_back_that_would_cost_the_data(string before, string after)
    {
        // Older versions of the app left AVDs like this. The overlay is already as big as the user asks for.
        var home = Directory.CreateDirectory(PathOf("home")).FullName;
        var avd = Directory.CreateDirectory(Path.Combine(home, "Pixel.avd")).FullName;
        void Prepare(string dir)
        {
            File.WriteAllText(Path.Combine(dir, "config.ini"), $"AvdId=Pixel\ndisk.dataPartition.size={before}\n");
            File.WriteAllText(Path.Combine(dir, "userdata-qemu.img.qcow2"), "data");
        }
        UseExt4Base(8 * 1024 * 1024);
        File.Copy(PathOf("userdata-qemu.img"), Path.Combine(avd, "userdata-qemu.img"));
        Prepare(_dir);
        Prepare(avd);

        _qemu.Size = 32 * GB;
        Assert.True(await _config.ResizeDiskAsync(_avd, "32G", wipeData: false, default));
        Assert.Equal(after, SavedSize());

        var emulator = new StandInEmulator(new SdkLocator("", home), _log);
        emulator.Launch("Pixel", wipeData: true);
        Assert.Equal(before, emulator.SizeAtStart);
        // An AVD that's still running isn't started twice.
        while (emulator.RunningAvdNames.Any()) await Task.Delay(20);
        emulator.Launch("Pixel");
        Assert.Equal(after, emulator.SizeAtStart);
        Assert.Equal(before != after, _said.Any(s => s.Level == LogLevel.Warning && s.Text.Contains("the old size is back")));
    }

    [Fact]
    public void An_avd_that_would_lose_its_data_is_not_started()
    {
        var avd = Directory.CreateDirectory(PathOf(@"home\Pixel.avd")).FullName;
        UseExt4Base(8 * 1024 * 1024);
        File.Copy(PathOf("userdata-qemu.img"), Path.Combine(avd, "userdata-qemu.img"));
        File.WriteAllText(Path.Combine(avd, "userdata-qemu.img.qcow2"), "data");
        var config = Path.Combine(avd, "config.ini");
        File.WriteAllText(config, "disk.dataPartition.size=8G\n");
        var emulator = new StandInEmulator(new SdkLocator("", PathOf("home")), _log);

        using (new FileStream(config, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Contains("wasn't started", Assert.Throws<InvalidOperationException>(() => emulator.Launch("Pixel")).Message);

        Assert.Null(emulator.SizeAtStart);
    }

    [Fact]
    public void The_confirmation_lists_everything_a_wipe_deletes()
    {
        Use(Wiped.Concat(Kept));
        var (snapshots, files) = ConfigService.PreviewWipe(_avd);
        Assert.Equal(new[] { "before update", "default_boot" }, snapshots.Order());
        Assert.Equal(Wiped.Where(f => !f.Contains('\\')), files.Select(f => f.Split(' ')[0]));
    }

    [QemuImgFact]
    public async Task The_real_qemu_img_grows_a_disk_and_refuses_one_with_snapshots()
    {
        var sdk = new SdkLocator();
        var config = new RoomyConfig(_log, new QemuImgService(sdk, _log));
        Use(new[] { "userdata-qemu.img" });
        var overlay = PathOf("userdata-qemu.img.qcow2");
        Assert.True((await ProcessRunner.RunAsync(sdk.QemuImgExe!, new[] { "create", "-f", "qcow2", overlay, "1G" })).Success);

        Assert.True(await config.ResizeDiskAsync(_avd, "2G", wipeData: false, default));
        Assert.Equal(2 * GB, await new QemuImgService(sdk, _log).VirtualSizeAsync(overlay));

        Assert.True((await ProcessRunner.RunAsync(sdk.QemuImgExe!, new[] { "snapshot", "-c", "default_boot", overlay })).Success);
        Assert.False(await config.ResizeDiskAsync(_avd, "3G", wipeData: false, default));
        Assert.Contains(_said, s => s.Level == LogLevel.Error && s.Text.Contains("saved snapshots"));
    }

    private string PathOf(string name) => Path.Combine(_dir, name);
    private string SavedSize() => AvdService.ParseIni(_avd.ConfigPath)["disk.dataPartition.size"];
    private string[] Files() => Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(_dir, f)).Order().ToArray();

    /// <summary>Each file holds its own name, so a mix-up on the way back shows.</summary>
    private void Use(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PathOf(name))!);
            File.WriteAllText(PathOf(name), name);
        }
    }

    private void UseExt4Base(int length)
    {
        var image = new byte[length];
        image[1080] = 0x53;
        image[1081] = 0xEF;
        File.WriteAllBytes(PathOf("userdata-qemu.img"), image);
    }

    private sealed class RoomyConfig(LogService log, QemuImgService qemu) : ConfigService(log, qemu)
    {
        public long Free { get; set; } = 100 * GB;
        protected override long? FreeSpace(string folder) => Free;
    }

    private sealed class StandInEmulator(SdkLocator sdk, LogService log) : EmulatorService(sdk, log)
    {
        private readonly string _home = sdk.AvdHome!;
        public string? SizeAtStart { get; private set; }

        protected override Process Start(IReadOnlyList<string> args)
        {
            SizeAtStart = AvdService.ParseIni(Path.Combine(_home, args[1] + ".avd", "config.ini"))["disk.dataPartition.size"];
            return ProcessRunner.StartDetached("cmd.exe", ["/c", "exit 0"]);
        }
    }

    private sealed class FakeQemu(LogService log) : QemuImgService(new SdkLocator("", ""), log)
    {
        public long? Size { get; set; }
        public ProcessResult? Answer { get; set; }
        public List<(string Image, string Size)> Resized { get; } = new();

        public override Task<long?> VirtualSizeAsync(string image, CancellationToken ct = default) => Task.FromResult(Size);

        public override Task<ProcessResult> ResizeAsync(string image, string size, CancellationToken ct = default)
        {
            Resized.Add((image, size));
            if (Answer is null) Size = long.Parse(size[..^1]) * GB;
            return Task.FromResult(Answer ?? new ProcessResult(0, "Image resized.", ""));
        }
    }
}

/// <summary>Runs qemu-img from the installed SDK on throwaway images.</summary>
public sealed class QemuImgFactAttribute : FactAttribute
{
    public QemuImgFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AEP_TEST_EMULATOR") != "1") Skip = "set AEP_TEST_EMULATOR=1 to run";
        else if (new SdkLocator().QemuImgExe is null) Skip = "needs an installed Android emulator";
    }
}
