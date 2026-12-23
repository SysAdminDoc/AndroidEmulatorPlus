using System.IO;
using AndroidEmulatorPlus.Services;
using Xunit;

namespace AndroidEmulatorPlus.Tests;

public sealed class DuplicateAvdTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("aep-duplicate-").FullName;
    private readonly RoomyAvds _avds;

    public DuplicateAvdTests()
    {
        _avds = new RoomyAvds(new SdkLocator(_root, _root));
        Directory.CreateDirectory(PathOf(@"src.avd\snapshots\default_boot"));
        File.WriteAllLines(PathOf("src.ini"), new[]
        {
            "avd.ini.encoding=UTF-8",
            $"path={PathOf("src.avd")}",
            "path.rel=avd/src.avd",
            "target=android-36",
        });
        File.WriteAllLines(PathOf(@"src.avd\config.ini"), new[]
        {
            "AvdId=src",
            "avd.ini.displayname=src",
            "hw.ramSize=2048",
            "disk.dataPartition.size=8G",
        });
        File.WriteAllText(PathOf(@"src.avd\snapshots\default_boot\ram.bin"), "ram");
        File.WriteAllText(PathOf(@"src.avd\userdata-qemu.img"), "data");
        File.WriteAllText(PathOf(@"src.avd\hardware-qemu.ini"), "stale=yes\n");
    }

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void Duplicate_writes_rewritten_ini_and_drops_transients()
    {
        _avds.Duplicate("src", "dst");

        var ini = File.ReadAllLines(PathOf("dst.ini"));
        Assert.Contains($"path={PathOf("dst.avd")}", ini);
        Assert.Contains("path.rel=avd/dst.avd", ini);
        Assert.DoesNotContain(ini, l => l.Contains("src.avd"));

        Assert.Equal(new[] { "AvdId=dst", "avd.ini.displayname=dst", "hw.ramSize=2048", "disk.dataPartition.size=8G" },
            File.ReadAllLines(PathOf(@"dst.avd\config.ini")));
        Assert.Equal("data", File.ReadAllText(PathOf(@"dst.avd\userdata-qemu.img")));
        Assert.Equal("ram", File.ReadAllText(PathOf(@"dst.avd\snapshots\default_boot\ram.bin")));
        Assert.False(File.Exists(PathOf(@"dst.avd\hardware-qemu.ini")));
        Assert.True(File.Exists(PathOf(@"src.avd\hardware-qemu.ini")));
    }

    [Fact]
    public void Duplicate_checks_the_free_space_first()
    {
        _avds.Free = 20;
        Assert.Contains("free", Assert.Throws<IOException>(() => _avds.Duplicate("src", "dst")).Message);
        Assert.False(_avds.IsNameTaken("dst"));
    }

    [Fact]
    public void A_copy_that_stops_halfway_is_deleted()
    {
        // The emulator holds its disk image open while the AVD runs.
        using (new FileStream(PathOf(@"src.avd\userdata-qemu.img"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => _avds.Duplicate("src", "dst"));
        Assert.False(_avds.IsNameTaken("dst"));
        Assert.Equal("data", File.ReadAllText(PathOf(@"src.avd\userdata-qemu.img")));
    }

    private string PathOf(string name) => Path.Combine(_root, name);

    private sealed class RoomyAvds(SdkLocator sdk) : AvdService(sdk, new LogService())
    {
        public long Free { get; set; } = long.MaxValue;
        protected override long? FreeSpace(string folder) => Free;
    }
}
