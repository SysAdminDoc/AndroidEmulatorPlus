using System.Collections.ObjectModel;
using System.ComponentModel;
using AndroidEmulatorPlus.Models;
using AndroidEmulatorPlus.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AndroidEmulatorPlus.ViewModels;

public sealed partial class ConfigViewModel : ObservableObject
{
    private readonly AvdService _avds;
    private readonly ConfigService _cfg;
    private readonly AdbService _adb;
    private readonly DeviceMonitor _monitor;
    private readonly ActiveDeviceContext _activeDevices;
    private readonly LogService _log;
    private readonly AvdUseService _use;
    private readonly AppLifetime _lifetime;

    public ObservableCollection<Avd> Avds { get; } = new();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRamWarning))]
    private Avd? _selected;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRamWarning))]
    private int _ramMb;
    [ObservableProperty] private int _cores;
    [ObservableProperty] private int _diskGb;
    [ObservableProperty] private int _screenW;
    [ObservableProperty] private int _screenH;
    [ObservableProperty] private int _dpi;
    [ObservableProperty] private bool _fastBoot;
    [ObservableProperty] private bool _coldBootAlways;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _gpuMode = "auto";
    [ObservableProperty] private ScreenPreset? _screenPreset;
    [ObservableProperty] private string _perfText = "";
    [ObservableProperty] private bool _hasPerfData;

    /// <summary>Set when config.ini has no readable value for a number shown here.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnreadNote))]
    private string _unreadNote = "";
    public bool HasUnreadNote => UnreadNote.Length > 0;

    public const int Api37MinimumRamMb = 4096;
    public bool HasRamWarning => Selected?.ApiLevel >= 37 && RamMb < Api37MinimumRamMb;

    private static readonly string[] CurrentGpuModes = { "auto", "host", "software", "lavapipe", "swiftshader", "swangle" };

    /// <summary>The modes `emulator -help-gpu` lists, plus the selected AVD's own mode when it's an older one.</summary>
    public ObservableCollection<GpuModeOption> GpuModes { get; } = new(CurrentGpuModes.Select(m => new GpuModeOption(m, m)));

    /// <summary>The config.ini key behind each setting that Save writes.</summary>
    private static readonly Dictionary<string, string> KeyOf = new()
    {
        [nameof(RamMb)] = "hw.ramSize",
        [nameof(Cores)] = "hw.cpu.ncore",
        [nameof(ScreenW)] = "hw.lcd.width",
        [nameof(ScreenH)] = "hw.lcd.height",
        [nameof(Dpi)] = "hw.lcd.density",
        [nameof(FastBoot)] = "fastboot.forceFastBoot",
        [nameof(ColdBootAlways)] = "fastboot.forceColdBoot",
        [nameof(GpuMode)] = "hw.gpu.mode",
    };

    /// <summary>What config.ini said, by property name. Null means it said nothing the app could read.</summary>
    private readonly Dictionary<string, string?> _loaded = new();
    /// <summary>Settings the user changed since they were loaded. Only these are saved.</summary>
    private readonly HashSet<string> _edited = new();
    private bool _loading;

    /// <summary>Choices for the screen preset picker (A-21).</summary>
    public IReadOnlyList<ScreenPreset> ScreenPresets { get; } = ScreenPreset.All;

    public ConfigViewModel(AvdService avds, ConfigService cfg, AdbService adb, DeviceMonitor monitor, ActiveDeviceContext activeDevices, LogService log,
        AvdUseService use, AppLifetime lifetime)
    {
        _use = use;
        _lifetime = lifetime;
        _avds = avds;
        _cfg = cfg;
        _adb = adb;
        _monitor = monitor;
        _activeDevices = activeDevices;
        _log = log;
    }

    [RelayCommand]
    private void Refresh()
    {
        // Emptying the list also empties the picker's selection.
        var name = Selected?.Name;
        Avds.Clear();
        foreach (var a in _avds.List()) Avds.Add(a);
        Selected = Avds.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? Avds.FirstOrDefault();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (!_loading && e.PropertyName is { } name && KeyOf.ContainsKey(name)) _edited.Add(name);
        base.OnPropertyChanged(e);
    }

    partial void OnSelectedChanged(Avd? value) => LoadFromSelected();

    private void LoadFromSelected()
    {
        if (Selected is not { } avd) return;
        _loading = true;
        try
        {
            RamMb = Load(nameof(RamMb), avd.RamMb) ?? 2048;
            Cores = Load(nameof(Cores), Number(avd.Cores)) ?? 4;
            ScreenW = Load(nameof(ScreenW), Number(avd.ScreenW)) ?? 1080;
            ScreenH = Load(nameof(ScreenH), Number(avd.ScreenH)) ?? 2400;
            Dpi = Load(nameof(Dpi), Number(avd.ScreenDpi)) ?? 420;
            var disk = ParseSizeGb(avd.Disk);
            DiskGb = disk ?? 16;
            FastBoot = Load(nameof(FastBoot), avd.Config.GetValueOrDefault("fastboot.forceFastBoot")) is not { } fast || IsYes(fast);
            ColdBootAlways = Load(nameof(ColdBootAlways), avd.Config.GetValueOrDefault("fastboot.forceColdBoot")) is { } cold && IsYes(cold);

            var gpu = Load(nameof(GpuMode), avd.Config.GetValueOrDefault("hw.gpu.mode")) is { Length: > 0 } mode ? mode : "auto";
            foreach (var old in GpuModes.Where(o => !CurrentGpuModes.Contains(o.Value)).ToList()) GpuModes.Remove(old);
            // The picker clears a mode that isn't in its list, so an older one is added before it's selected.
            if (!CurrentGpuModes.Contains(gpu)) GpuModes.Add(new GpuModeOption(gpu, gpu + " (deprecated)"));
            GpuMode = gpu;

            // Match the current W/H/DPI against a known preset for the picker; null if custom.
            ScreenPreset = ScreenPresets.FirstOrDefault(p => p.Matches(ScreenW, ScreenH, Dpi));

            var unread = new[] { ("RAM", nameof(RamMb)), ("CPU cores", nameof(Cores)), ("width", nameof(ScreenW)), ("height", nameof(ScreenH)), ("DPI", nameof(Dpi)) }
                .Where(f => _loaded[f.Item2] is null).Select(f => f.Item1).ToList();
            if (disk is null) unread.Add("disk size");
            UnreadNote = unread.Count == 0 ? ""
                : $"This AVD's config.ini has no readable value for: {string.Join(", ", unread)}. The number shown is only a starting point and isn't saved unless you change it.";
        }
        finally
        {
            _edited.Clear();
            _loading = false;
        }
    }

    private int? Load(string property, int? value) { _loaded[property] = value?.ToString(); return value; }
    private string? Load(string property, string? value) => _loaded[property] = value;
    private static int? Number(string? value) => int.TryParse(value, out var n) ? n : null;
    private static bool IsYes(string value) => value.Equals("yes", StringComparison.OrdinalIgnoreCase);

    /// <summary>Holds what the user typed or dragged to sane limits. A value nobody touched stays as it is.</summary>
    private void NormalizeHardwareInputs()
    {
        if (_edited.Contains(nameof(RamMb))) RamMb = Clamp(RamMb, 512, 65536);
        if (_edited.Contains(nameof(Cores))) Cores = Clamp(Cores, 1, 64);
        if (_edited.Contains(nameof(ScreenW))) ScreenW = Clamp(ScreenW, 240, 8192);
        if (_edited.Contains(nameof(ScreenH))) ScreenH = Clamp(ScreenH, 240, 8192);
        if (_edited.Contains(nameof(Dpi))) Dpi = Clamp(Dpi, 80, 1000);
        DiskGb = Clamp(DiskGb, 1, 4096);
    }

    private string ValueOf(string property) => property switch
    {
        nameof(RamMb) => RamMb.ToString(),
        nameof(Cores) => Cores.ToString(),
        nameof(ScreenW) => ScreenW.ToString(),
        nameof(ScreenH) => ScreenH.ToString(),
        nameof(Dpi) => Dpi.ToString(),
        nameof(FastBoot) => FastBoot ? "yes" : "no",
        nameof(ColdBootAlways) => ColdBootAlways ? "yes" : "no",
        _ => GpuMode,
    };

    private static int Clamp(int value, int min, int max)
        => Math.Min(Math.Max(value, min), max);

    partial void OnScreenPresetChanged(ScreenPreset? value)
    {
        if (value is null) return;
        ScreenW = value.Width;
        ScreenH = value.Height;
        Dpi = value.Dpi;
    }

    private static int? ParseSizeGb(string? s)
    {
        if (s is null) return null;
        s = s.Trim();
        if (s.EndsWith("G", StringComparison.OrdinalIgnoreCase) && int.TryParse(s[..^1], out var g)) return g;
        if (s.EndsWith("M", StringComparison.OrdinalIgnoreCase) && int.TryParse(s[..^1], out var m)) return Math.Max(1, m / 1024);
        if (s.EndsWith("K", StringComparison.OrdinalIgnoreCase) && long.TryParse(s[..^1], out var k)) return Math.Max(1, (int)(k / 1024 / 1024));
        if (long.TryParse(s, out var bytes) && bytes > 0) return Math.Max(1, (int)(bytes / 1024 / 1024 / 1024));
        return null;
    }

    [RelayCommand]
    private void Apply()
    {
        if (Selected is null) return;
        NormalizeHardwareInputs();
        var updates = _edited
            .Where(p => !string.IsNullOrEmpty(ValueOf(p)) && !ValueOf(p).Equals(_loaded.GetValueOrDefault(p), StringComparison.OrdinalIgnoreCase))
            .ToDictionary(p => KeyOf[p], ValueOf);
        if (updates.Count == 0)
        {
            _log.Info($"Nothing to save: no setting of '{Selected.Name}' was changed.");
            return;
        }
        if (updates.ContainsKey("hw.gpu.mode")) updates["hw.gpu.enabled"] = "yes";
        _cfg.UpdateConfig(Selected, updates);
        foreach (var (key, value) in updates) Selected.Config[key] = value;
        LoadFromSelected();
        _log.Success($"Saved {string.Join(", ", updates.Keys)} for '{Selected.Name}'. Some changes need a relaunch.");
    }

    [RelayCommand]
    private async Task RefreshPerfAsync()
    {
        var emu = _activeDevices.ResolveOnlineEmulator(_monitor.Current);
        if (emu is null) { PerfText = _activeDevices.ExplainEmulatorSelection(_monitor.Current); HasPerfData = true; return; }
        try
        {
            var memR = await _adb.ShellAsync(emu.Serial, "cat /proc/meminfo | head -3");
            var cpuR = await _adb.ShellAsync(emu.Serial, "top -bn1 | head -5");
            var uptimeR = await _adb.ShellAsync(emu.Serial, "uptime");

            var lines = new List<string>();
            if (uptimeR.Success)
                lines.Add("Uptime: " + uptimeR.StdOut.Trim());

            foreach (var l in memR.StdOut.Split('\n'))
            {
                var trimmed = l.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                    lines.Add(trimmed);
            }

            foreach (var l in cpuR.StdOut.Split('\n'))
            {
                var trimmed = l.Trim();
                if (trimmed.Contains("cpu", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("mem", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("%idle", StringComparison.OrdinalIgnoreCase))
                    lines.Add(trimmed);
            }

            PerfText = string.Join("\n", lines);
            HasPerfData = true;
        }
        catch (Exception ex)
        {
            PerfText = "Failed: " + ex.Message;
            HasPerfData = true;
        }
    }

    [RelayCommand]
    private async Task ResizeDiskAsync(string mode)
    {
        if (IsBusy || Selected is not { } avd) return;
        NormalizeHardwareInputs();
        var gb = DiskGb;
        bool wipe = mode == "wipe";
        using var hold = await _use.HoldAsync(avd.Name, _lifetime.Stopping);
        if (hold is null) return;
        if (wipe)
        {
            var (snaps, files) = ConfigService.PreviewWipe(avd);
            var detail = new System.Text.StringBuilder();
            if (files.Count > 0)
            {
                detail.AppendLine("Disk images to delete:");
                foreach (var f in files) detail.AppendLine($"  • {f}");
            }
            if (snaps.Count > 0)
            {
                if (detail.Length > 0) detail.AppendLine();
                detail.AppendLine($"Snapshots to destroy ({snaps.Count}):");
                foreach (var s in snaps) detail.AppendLine($"  • {s}");
            }
            if (detail.Length == 0) detail.AppendLine("(this AVD has never started, so there's nothing to delete yet)");

            var ok = Views.ConfirmDialog.Show(
                owner: null,
                header: $"Wipe data on '{avd.Name}'?",
                body: $"This deletes every app, account and file on '{avd.Name}', and its saved snapshots. " +
                      $"It starts empty with a {gb} GB disk next time. " +
                      "Type WIPE to confirm.",
                detail: detail.ToString().TrimEnd(),
                confirmButtonText: "Wipe data",
                typedConfirm: "WIPE");
            if (!ok) { _log.Info("Wipe cancelled."); return; }
            // Another program may have started it while the question was open.
            if (await _use.IsInUseAsync(avd.Name, _lifetime.Stopping)) return;
        }

        IsBusy = true;
        try
        {
            await _cfg.ResizeDiskAsync(avd, $"{gb}G", wipe, default);
            Refresh();
        }
        finally { IsBusy = false; }
    }
}

/// <summary>A graphics mode as config.ini spells it, and how the picker shows it.</summary>
public sealed record GpuModeOption(string Value, string Label);
