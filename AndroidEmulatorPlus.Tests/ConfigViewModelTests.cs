using System.IO;
using System.Reflection;
using AndroidEmulatorPlus.Models;
using AndroidEmulatorPlus.Services;
using AndroidEmulatorPlus.ViewModels;
using Xunit;

namespace AndroidEmulatorPlus.Tests;

public class ConfigViewModelTests
{
    /// <summary>
    /// ConfigViewModel.ParseSizeGb is private static. We invoke via reflection to keep
    /// the SUT internal-API-stable while still covering the raw-byte branch that the
    /// post-v0.1.0 audit fixed.
    /// </summary>
    private static int? ParseSizeGb(string? input)
    {
        var mi = typeof(ConfigViewModel).GetMethod("ParseSizeGb",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        return (int?)mi.Invoke(null, new object?[] { input });
    }

    [Theory]
    [InlineData("8G", 8)]
    [InlineData("16G", 16)]
    [InlineData("2048M", 2)]
    [InlineData("1048576K", 1)]
    [InlineData("8589934592", 8)]   // 8 GiB in raw bytes — the v0.1.0 regression
    [InlineData(null, null)]
    [InlineData("nonsense", null)]
    public void ParseSizeGb_handles_known_shapes(string? input, int? expected)
    {
        Assert.Equal(expected, ParseSizeGb(input));
    }

    [Theory]
    [InlineData("512M", 1)]
    [InlineData("256M", 1)]
    [InlineData("536870912", 1)]    // 512 MB raw bytes — must clamp to 1
    [InlineData("1024K", 1)]
    public void ParseSizeGb_clamps_sub_gb_to_1(string input, int expected)
    {
        Assert.Equal(expected, ParseSizeGb(input));
    }

    [Theory]
    [InlineData("3072", 3072)]
    [InlineData("3072M", 3072)]
    [InlineData("2G", 2048)]
    [InlineData(" 1536 M ", 1536)]
    [InlineData("2gb", 2048)]
    [InlineData("4194304K", 4096)]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("0", null)]
    [InlineData("lots", null)]
    public void Memory_sizes_are_read_with_and_without_a_unit(string? value, int? expected)
        => Assert.Equal(expected, Avd.ParseMegabytes(value));

    [Theory]
    [InlineData(@"system-images\android-37.0\google_apis\x86_64\", 37)]
    [InlineData("system-images/android-35/google_apis_playstore/x86_64/", 35)]
    [InlineData("system-images/android-Baklava/google_apis/x86_64/", null)]
    [InlineData(null, null)]
    public void The_API_level_comes_from_the_system_image(string? image, int? expected)
        => Assert.Equal(expected, MakeAvd(image is null ? new() : new() { ["image.sysdir.1"] = image }).ApiLevel);

    [Fact]
    public void The_card_shows_RAM_in_megabytes_whatever_the_file_says()
    {
        Assert.Equal("3072 MB RAM", MakeAvd(new() { ["hw.ramSize"] = "3072M" }).Subtitle);
        Assert.Equal("2048 MB RAM", MakeAvd(new() { ["hw.ramSize"] = "2G" }).Subtitle);
    }

    [Fact]
    public void Saving_writes_only_the_setting_that_was_changed()
    {
        using var home = new AvdHome();
        home.Add("Pixel", "hw.ramSize = 3072M", "hw.cpu.ncore=lots", "hw.lcd.width=1080", "hw.lcd.height=2400", "hw.lcd.density=420", "hw.gpu.enabled=no", "hw.gpu.mode=auto");
        var before = home.Read("Pixel");
        var vm = home.Open();
        Assert.Equal(3072, vm.RamMb);
        Assert.Equal("auto", vm.GpuMode);
        Assert.Contains("CPU cores", vm.UnreadNote);
        Assert.DoesNotContain("RAM", vm.UnreadNote);

        vm.ApplyCommand.Execute(null);
        Assert.Equal(before, home.Read("Pixel"));

        vm.Dpi = 320;
        vm.ApplyCommand.Execute(null);
        Assert.Equal(before.Select(l => l == "hw.lcd.density=420" ? "hw.lcd.density=320" : l), home.Read("Pixel"));

        vm.Cores = 6;
        vm.Cores = 4;
        vm.GpuMode = "software";
        vm.ApplyCommand.Execute(null);
        var after = AvdService.ParseIni(home.Config("Pixel"));
        Assert.Equal("4", after["hw.cpu.ncore"]);
        Assert.Equal("software", after["hw.gpu.mode"]);
        Assert.Equal("yes", after["hw.gpu.enabled"]);
        Assert.Equal("3072M", after["hw.ramSize"]);
    }

    [Fact]
    public void Limits_apply_to_what_the_user_enters_and_nothing_else()
    {
        using var home = new AvdHome();
        home.Add("Pixel", "hw.ramSize=256M", "hw.cpu.ncore=2");
        var vm = home.Open();
        vm.Cores = 500;
        vm.ApplyCommand.Execute(null);
        var after = AvdService.ParseIni(home.Config("Pixel"));
        Assert.Equal("64", after["hw.cpu.ncore"]);
        Assert.Equal("256M", after["hw.ramSize"]);
    }

    [Fact]
    public void An_older_graphics_mode_stays_selected_and_is_marked()
    {
        using var home = new AvdHome();
        home.Add("Old", "hw.ramSize=2048", "hw.gpu.mode=angle_indirect");
        home.Add("Pixel", "hw.ramSize=2048", "hw.gpu.mode=host");
        var vm = home.Open();
        Assert.Equal("Old", vm.Selected!.Name);
        Assert.Equal("angle_indirect", vm.GpuMode);
        Assert.Equal("angle_indirect (deprecated)", vm.GpuModes.Single(m => m.Value == "angle_indirect").Label);

        vm.Selected = vm.Avds.Single(a => a.Name == "Pixel");
        Assert.Equal(new[] { "auto", "host", "software", "lavapipe", "swiftshader", "swangle" }, vm.GpuModes.Select(m => m.Value));
        Assert.Equal("host", vm.GpuMode);
    }

    [Fact]
    public void Low_RAM_is_flagged_only_where_Android_needs_more()
    {
        using var home = new AvdHome();
        home.Add("A36", "hw.ramSize=2G", "image.sysdir.1=system-images/android-36/google_apis/x86_64/");
        home.Add("A37", "hw.ramSize=2G", "image.sysdir.1=system-images/android-37.0/google_apis/x86_64/");
        var vm = home.Open();
        Assert.False(vm.HasRamWarning);
        vm.Selected = vm.Avds.Single(a => a.Name == "A37");
        Assert.True(vm.HasRamWarning);
        vm.RamMb = 4096;
        Assert.False(vm.HasRamWarning);
    }

    [Fact]
    public void Refreshing_keeps_the_chosen_AVD()
    {
        using var home = new AvdHome();
        home.Add("A", "hw.ramSize=2G");
        home.Add("B", "hw.ramSize=4G");
        var vm = home.Open();
        vm.Selected = vm.Avds.Single(a => a.Name == "B");
        // The picker drops its selection when the list is emptied.
        vm.Avds.CollectionChanged += (_, e) => { if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) vm.Selected = null; };
        vm.RefreshCommand.Execute(null);
        Assert.Equal("B", vm.Selected!.Name);
        Assert.Equal(4096, vm.RamMb);
    }

    private static Avd MakeAvd(Dictionary<string, string> config)
        => new() { Name = "Pixel", ConfigPath = "", IniPath = "", Config = config };

    private sealed class AvdHome : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("aep-config-").FullName;

        public void Add(string name, params string[] config)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Config(name))!);
            File.WriteAllLines(Path.Combine(_root, name + ".ini"), new[] { $"path={Path.GetDirectoryName(Config(name))}" });
            File.WriteAllLines(Config(name), config);
        }

        public string Config(string name) => Path.Combine(_root, name + ".avd", "config.ini");
        public string[] Read(string name) => File.ReadAllLines(Config(name));

        public ConfigViewModel Open()
        {
            var log = new LogService();
            var sdk = new SdkLocator(_root, _root);
            var vm = new ConfigViewModel(new AvdService(sdk, log), new ConfigService(log, new QemuImgService(sdk, log)), null!, null!, null!, log, null!, null!);
            vm.RefreshCommand.Execute(null);
            return vm;
        }

        public void Dispose() => Directory.Delete(_root, true);
    }
}
