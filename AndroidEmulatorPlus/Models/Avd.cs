using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AndroidEmulatorPlus.Models;

public sealed partial class Avd : ObservableObject
{
    public required string Name { get; init; }
    public required string ConfigPath { get; init; }     // .../avd/<name>.avd/config.ini
    public required string IniPath { get; init; }        // .../avd/<name>.ini
    public Dictionary<string, string> Config { get; init; } = new();

    /// <summary>The app launched it and that emulator hasn't exited, whether or not adb lists it yet.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning))]
    private bool _isStarted;

    /// <summary>The emulator adb lists for this AVD, in any state.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning), nameof(StateText))]
    private string? _runningSerial;

    public bool IsRunning => IsStarted || RunningSerial is not null;
    public string StateText => RunningSerial is null ? "Starting" : "Running";

    public string? SystemImage => Config.GetValueOrDefault("image.sysdir.1");
    public bool PlayStoreEnabled => Config.GetValueOrDefault("PlayStore.enabled", "false")
        .Equals("true", StringComparison.OrdinalIgnoreCase);
    public string? Tag => Config.GetValueOrDefault("tag.id");
    public string? ScreenW => Config.GetValueOrDefault("hw.lcd.width");
    public string? ScreenH => Config.GetValueOrDefault("hw.lcd.height");
    public string? ScreenDpi => Config.GetValueOrDefault("hw.lcd.density");
    /// <summary>RAM in megabytes, or null when config.ini has no value the app can read.</summary>
    public int? RamMb => ParseMegabytes(Config.GetValueOrDefault("hw.ramSize"));
    public int? ApiLevel => Regex.Match(SystemImage ?? "", @"android-(\d{1,4})(?!\d)") is { Success: true } m
        ? int.Parse(m.Groups[1].Value) : null;
    public string? Cores => Config.GetValueOrDefault("hw.cpu.ncore");
    public string? Disk => Config.GetValueOrDefault("disk.dataPartition.size");
    public string? DisplayName => Config.GetValueOrDefault("avd.ini.displayname");

    /// <summary>Reads a config.ini memory size: a plain number of MB, or a number with a unit such as 1536M or 2G.</summary>
    public static int? ParseMegabytes(string? value)
    {
        var m = Regex.Match(value ?? "", @"^\s*(\d{1,9})\s*([KMG]?)B?\s*$", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        var number = long.Parse(m.Groups[1].Value);
        var mb = m.Groups[2].Value.ToUpperInvariant() switch { "G" => number * 1024, "K" => number / 1024, _ => number };
        return mb is > 0 and <= int.MaxValue ? (int)mb : null;
    }

    public string Subtitle
    {
        get
        {
            var parts = new List<string>();
            if (ScreenW is not null && ScreenH is not null) parts.Add($"{ScreenW}×{ScreenH}");
            if (ScreenDpi is not null) parts.Add($"{ScreenDpi}dpi");
            if (RamMb is not null) parts.Add($"{RamMb} MB RAM");
            if (Disk is not null) parts.Add($"{Disk} disk");
            if (Cores is not null) parts.Add($"{Cores} cores");
            return string.Join(" · ", parts);
        }
    }

    public string Badge
    {
        get
        {
            if (PlayStoreEnabled) return "Play Store";
            if (Tag is not null && Tag.Contains("google", StringComparison.OrdinalIgnoreCase)) return "Google APIs";
            return Tag ?? "AOSP";
        }
    }
}
