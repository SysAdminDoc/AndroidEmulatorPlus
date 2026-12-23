using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using AndroidEmulatorPlus.Models;
using AndroidEmulatorPlus.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AndroidEmulatorPlus.ViewModels;

public sealed partial class AvdViewModel : ObservableObject
{
    private readonly AvdService _avds;
    private readonly EmulatorService _emu;
    private readonly AdbService _adb;
    private readonly DeviceMonitor _monitor;
    private readonly ActiveDeviceContext _activeDevices;
    private readonly LogService _log;
    private readonly SdkLocator _sdk;
    private readonly SdkmanagerService _sdkman;
    private readonly SnapshotService _snapshots;
    private readonly AvdTemplateService _templates;
    private readonly HandoffExportService _handoff;
    private readonly RecipeService _recipes;
    private readonly AvdUseService _use;

    /// <summary>How long an emulator gets to save its state after Stop.</summary>
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(60);

    public ObservableCollection<Avd> Avds { get; } = new();
    [ObservableProperty] private Avd? _selected;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _hasAvds;
    private int _runningStateGeneration;
    private readonly AppLifetime _lifetime;

    // Create form
    [ObservableProperty] private string _newName = "MyEmulator";
    [ObservableProperty] private string _newDevice = "pixel_7";
    [ObservableProperty] private string? _newImage;
    public ObservableCollection<string> AvailableImages { get; } = new();
    /// <summary>
    /// Device profile IDs accepted by `avdmanager create avd -d`. The phones come first,
    /// then tablets, then form-factor devices (Wear / TV / Auto). avdmanager accepts a
    /// raw id (e.g. <c>pixel_7</c>) as well as numeric profile ids; we keep the IDs.
    /// </summary>
    public ObservableCollection<string> AvailableDevices { get; } = new()
    {
        // Phones
        "pixel_7", "pixel_7_pro", "pixel_8", "pixel_8_pro", "pixel_9", "pixel_9_pro",
        "pixel_fold", "Nexus 6P", "Nexus 5X", "small_phone",
        // Tablets
        "pixel_tablet", "pixel_c",
        // Wear OS
        "wearos_small_round", "wearos_large_round", "wearos_square", "wearos_rect",
        // Android TV
        "tv_1080p", "tv_4k", "tv_720p",
        // Android Automotive
        "automotive_1024p_landscape", "automotive_distant_display",
    };

    public AvdViewModel(AvdService avds, EmulatorService emu, AdbService adb,
        DeviceMonitor monitor, ActiveDeviceContext activeDevices, LogService log, SdkLocator sdk, SdkmanagerService sdkman, SnapshotService snapshots, AvdTemplateService templates, HandoffExportService handoff, RecipeService recipes, AvdUseService use, AppLifetime lifetime)
    {
        _use = use;
        _lifetime = lifetime;
        _avds = avds;
        _emu = emu;
        _adb = adb;
        _monitor = monitor;
        _activeDevices = activeDevices;
        _log = log;
        _sdk = sdk;
        _sdkman = sdkman;
        _snapshots = snapshots;
        _templates = templates;
        _handoff = handoff;
        _recipes = recipes;
        _monitor.Changed += _ => _lifetime.Track(RefreshRunningStateAsync());
        _emu.Changed += () =>
        {
            if (System.Windows.Application.Current?.Dispatcher is { } d) _ = d.BeginInvoke(Refresh);
            else Refresh();
        };

        void Refresh()
        {
            if (!_lifetime.Stopping.IsCancellationRequested) _lifetime.Track(RefreshRunningStateAsync());
        }
    }

    [RelayCommand]
    private void ManageSnapshots(Avd? avd)
    {
        if (avd is null) return;
        var dlg = new Views.SnapshotDialog(_snapshots, avd.Name, avd.RunningSerial, _lifetime)
        {
            Owner = System.Windows.Application.Current?.MainWindow,
        };
        dlg.ShowDialog();
    }

    /// <summary>
    /// Opens the system-image picker dialog. If the user installs an image, refresh
    /// AvailableImages so it lands in the Create form's dropdown.
    /// </summary>
    [RelayCommand]
    private async Task BrowseSystemImagesAsync()
    {
        var dlg = new Views.SystemImagePickerDialog(_sdkman, _lifetime)
        {
            Owner = System.Windows.Application.Current?.MainWindow,
        };
        if (dlg.ShowDialog() == true && !string.IsNullOrEmpty(dlg.InstalledPackage))
        {
            await RefreshAsync();
            NewImage = AvailableImages.FirstOrDefault(i => string.Equals(i, dlg.InstalledPackage, StringComparison.OrdinalIgnoreCase)) ?? NewImage;
            _log.Success($"System image installed: {dlg.InstalledPackage}");
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        IsBusy = true;
        try
        {
            Avds.Clear();
            foreach (var a in _avds.List()) Avds.Add(a);
            HasAvds = Avds.Count > 0;
            AvailableImages.Clear();
            // Order by parsed API level descending, then by variant (playstore > google_apis > default).
            // Alphabetical order put android-9 before android-25 and defaulted Create AVD to API 9.
            foreach (var img in (await _avds.ListSystemImagesAsync()).OrderByDescending(SystemImageSortKey))
                AvailableImages.Add(img);
            NewImage ??= AvailableImages.FirstOrDefault();
            await RefreshRunningStateAsync();
        }
        finally { IsBusy = false; }
    }

    /// <summary>
    /// Sort key for `system-images;android-NN;variant;abi` strings. Higher = pick first.
    /// </summary>
    private static (int Api, int VariantRank, string Raw) SystemImageSortKey(string img)
    {
        var parts = img.Split(';');
        int api = 0;
        if (parts.Length > 1)
        {
            var m = System.Text.RegularExpressions.Regex.Match(parts[1], @"\d+");
            if (m.Success) int.TryParse(m.Value, out api);
        }
        int rank = 0;
        if (parts.Length > 2)
        {
            var v = parts[2].ToLowerInvariant();
            if (v.Contains("playstore")) rank = 3;
            else if (v.Contains("google_apis")) rank = 2;
            else if (v.Contains("default")) rank = 1;
        }
        return (api, rank, img);
    }

    private async Task RefreshRunningStateAsync()
    {
        var gen = Interlocked.Increment(ref _runningStateGeneration);
        foreach (var a in Avds)
        {
            var started = _emu.IsStarted(a.Name);
            // Its emulator has exited, so the serial means nothing anymore, even if adb still lists it for a moment.
            if (a.IsStarted && !started) a.RunningSerial = null;
            a.IsStarted = started;
        }
        try
        {
            var emus = _monitor.Current.Where(d => d.IsEmulator).ToList();
            var serialByAvd = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in emus)
            {
                if (gen != _runningStateGeneration) return;
                var name = await _adb.AvdNameForSerialAsync(d.Serial, _lifetime.Stopping);
                if (!string.IsNullOrEmpty(name)) serialByAvd[name] = d.Serial;
            }
            if (gen != _runningStateGeneration) return;
            foreach (var a in Avds)
                a.RunningSerial = serialByAvd.TryGetValue(a.Name, out var s) ? s : null;
        }
        catch { /* best-effort */ }
    }

    [RelayCommand]
    private void Launch(Avd? avd)
    {
        if (avd is not null) Start(avd.Name, new EmulatorService.LaunchOptions());
    }

    private void Start(string avdName, EmulatorService.LaunchOptions options)
    {
        try { _emu.Launch(avdName, options); }
        catch (Exception ex) { _log.Error($"'{avdName}' didn't start: {ex.Message}"); }
    }

    [RelayCommand]
    private void LaunchCold(Avd? avd)
    {
        if (avd is not null) Start(avd.Name, new EmulatorService.LaunchOptions(ColdBoot: true));
    }

    [RelayCommand]
    private void LaunchWithOptions(Avd? avd)
    {
        if (avd is null) return;
        var opt = Views.LaunchOptionsDialog.Show(null, avd.Name);
        if (opt is null) return;
        Start(avd.Name, opt);
    }

    [RelayCommand]
    private async Task DuplicateAsync(Avd? avd)
    {
        if (IsBusy || avd is null) return;
        using var hold = await _use.HoldAsync(avd.Name, _lifetime.Stopping);
        if (hold is null) return;
        var existing = new HashSet<string>(Avds.Select(a => a.Name), StringComparer.OrdinalIgnoreCase);
        var newName = Views.PromptDialog.Show(
            owner: null,
            header: $"Duplicate '{avd.Name}'",
            body: "Pick a name for the copy. The duplicate inherits userdata and snapshots from the source.",
            initial: $"{avd.Name}-copy",
            okText: "Duplicate",
            validate: text =>
            {
                var t = (text ?? "").Trim();
                if (string.IsNullOrEmpty(t)) return "Name cannot be empty.";
                if (t == avd.Name) return "Pick a different name.";
                if (!AvdService.IsSafeAvdName(t))
                    return "Only letters, digits, '.', '_' and '-' are allowed.";
                if (existing.Contains(t)) return $"An AVD named '{t}' already exists.";
                return null;
            });
        if (newName is null) return;
        newName = newName.Trim();
        // Another program may have started it while the question was open.
        if (await _use.IsInUseAsync(avd.Name, _lifetime.Stopping)) return;
        IsBusy = true;
        try
        {
            await Task.Run(() => _avds.Duplicate(avd.Name, newName, _lifetime.Stopping));
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.Error("Duplicate failed: " + ex.Message); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task DeleteAsync(Avd? avd)
    {
        if (IsBusy || avd is null) return;
        using var hold = await _use.HoldAsync(avd.Name, _lifetime.Stopping);
        if (hold is null) return;
        // Build the confirmation detail with folder + best-effort size of the .avd dir.
        var folder = _avds.FolderFor(avd.Name);
        var size = "";
        if (folder is not null)
        {
            try
            {
                long bytes = 0;
                foreach (var f in System.IO.Directory.EnumerateFiles(folder, "*", System.IO.SearchOption.AllDirectories))
                    try { bytes += new System.IO.FileInfo(f).Length; } catch { }
                size = bytes switch
                {
                    < 1024L * 1024 => $"{bytes / 1024} KB",
                    < 1024L * 1024 * 1024 => $"{bytes / 1024 / 1024} MB",
                    _ => $"{bytes / 1024.0 / 1024.0 / 1024.0:0.0} GB",
                };
            }
            catch { }
        }
        var detail = folder is null
            ? null
            : $"Folder: {folder}{(string.IsNullOrEmpty(size) ? "" : $"\nSize:   {size}")}";
        var ok = Views.ConfirmDialog.Show(
            owner: null,
            header: $"Delete AVD '{avd.Name}'?",
            body: "This calls `avdmanager delete avd` and removes the AVD folder. All data inside the emulator (apps, accounts, snapshots) will be lost.",
            detail: detail,
            confirmButtonText: "Delete AVD");
        if (!ok) { _log.Info("Delete cancelled."); return; }
        // Another program may have started it while the question was open.
        if (await _use.IsInUseAsync(avd.Name, _lifetime.Stopping)) return;

        IsBusy = true;
        try
        {
            var r = await _avds.DeleteAsync(avd.Name);
            if (r.Success) _log.Success($"Deleted AVD '{avd.Name}'.");
            else _log.Error("Delete failed: " + r.Combined.Trim());
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.Error("Delete failed: " + ex.Message); }
        finally { IsBusy = false; }
    }

    // One emulator can take a while to save its state, so another can be stopped meanwhile.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task StopAsync(Avd? avd)
    {
        if (avd is not { IsRunning: true }) { _log.Warning("That AVD is not currently running."); return; }
        _log.Info($"Stopping '{avd.Name}'…");
        try
        {
            if (_emu.IsStarted(avd.Name))
            {
                await _emu.StopAsync(avd.Name, () => _adb.ShutDownAvdAsync(avd.Name), StopLimit);
                _log.Success($"Stopped '{avd.Name}'.");
            }
            else if (avd.RunningSerial is { } serial)
            {
                if (await _adb.ShutDownEmulatorAsync(serial)) _log.Success($"Asked '{avd.Name}' ({serial}) to shut down.");
                else _log.Warning($"'{avd.Name}' ({serial}) didn't take the request to shut down.");
            }
        }
        catch (Exception ex) { _log.Error($"Stopping '{avd.Name}' failed: {ex.Message}"); }
        await RefreshRunningStateAsync();
    }

    [RelayCommand]
    private void ShowOnDisk(Avd? avd)
    {
        if (avd is null) return;
        var dir = _avds.FolderFor(avd.Name);
        if (dir is null) { _log.Warning("AVD folder not found on disk."); return; }
        try { Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true }); }
        catch (Exception ex) { _log.Error("Open folder failed: " + ex.Message); }
    }

    [RelayCommand]
    private void CreateShortcut(Avd? avd)
    {
        if (avd is null) return;
        try { _avds.CreateDesktopShortcut(avd.Name); }
        catch (Exception ex) { _log.Error("Shortcut create failed: " + ex.Message); }
    }

    [RelayCommand]
    private async Task RenameAsync(Avd? avd)
    {
        if (IsBusy || avd is null) return;
        using var hold = await _use.HoldAsync(avd.Name, _lifetime.Stopping);
        if (hold is null) return;
        var existing = new HashSet<string>(Avds.Select(a => a.Name), StringComparer.OrdinalIgnoreCase);
        var newName = Views.PromptDialog.Show(
            owner: null,
            header: $"Rename '{avd.Name}'",
            body: "AVD names may contain letters, digits, '.', '_' and '-'.",
            initial: avd.Name,
            okText: "Rename",
            validate: text =>
            {
                var t = (text ?? "").Trim();
                if (string.IsNullOrEmpty(t)) return "Name cannot be empty.";
                if (t == avd.Name) return "Pick a different name.";
                if (!AvdService.IsSafeAvdName(t))
                    return "Only letters, digits, '.', '_' and '-' are allowed.";
                if (existing.Contains(t)) return $"An AVD named '{t}' already exists.";
                return null;
            });
        if (newName is null) return;
        newName = newName.Trim();
        // Another program may have started it while the question was open.
        if (await _use.IsInUseAsync(avd.Name, _lifetime.Stopping)) return;
        IsBusy = true;
        try
        {
            var r = await _avds.RenameAsync(avd.Name, newName);
            if (r.Success) _log.Success($"Renamed '{avd.Name}' → '{newName}'.");
            else _log.Error("avdmanager move: " + r.Combined.Trim());
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.Error("Rename failed: " + ex.Message); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task CreateAsync()
    {
        if (string.IsNullOrWhiteSpace(NewName) || string.IsNullOrWhiteSpace(NewImage))
        {
            _log.Warning("Pick a name and a system image first.");
            return;
        }
        if (!AvdService.IsSafeAvdName(NewName.Trim()))
        {
            _log.Warning("AVD names may contain only letters, digits, '.', '_' and '-'.");
            return;
        }
        if (_avds.IsNameTaken(NewName.Trim()))
        {
            _log.Warning($"An AVD named '{NewName.Trim()}' already exists. Pick another name.");
            return;
        }
        IsBusy = true;
        try
        {
            var r = await _avds.CreateAsync(NewName.Trim(), NewImage!, NewDevice);
            if (r.Success) _log.Success($"Created AVD '{NewName}'.");
            else _log.Error("avdmanager: " + r.Combined.Trim());
            await RefreshAsync();
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void ExportTemplate(Avd? avd)
    {
        if (avd is null) return;
        var name = Views.PromptDialog.Show(
            owner: null,
            header: $"Save template from '{avd.Name}'",
            body: "Pick a template name. The AVD's hardware config and system image will be saved.",
            initial: avd.Name,
            okText: "Save",
            validate: text => string.IsNullOrWhiteSpace(text) ? "Name cannot be empty." : null);
        if (name is null) return;
        var template = _templates.ExportTemplate(avd, name.Trim());
        _templates.SaveTemplate(template);
    }

    [RelayCommand]
    private async Task CreateFromTemplateAsync()
    {
        if (IsBusy) return;
        var templates = _templates.ListTemplates();
        if (templates.Count == 0) { _log.Warning("No saved templates found."); return; }

        var names = templates.Select(t => t.Name).ToList();
        var pick = Views.PromptDialog.Show(
            owner: null,
            header: "Create AVD from template",
            body: $"Available templates: {string.Join(", ", names)}\n\nEnter the template name to use:",
            initial: names[0],
            okText: "Next",
            validate: text => templates.Any(t => t.Name.Equals(text?.Trim(), StringComparison.OrdinalIgnoreCase))
                ? null : "No template with that name.");
        if (pick is null) return;

        var template = templates.First(t => t.Name.Equals(pick.Trim(), StringComparison.OrdinalIgnoreCase));
        var avdName = Views.PromptDialog.Show(
            owner: null,
            header: $"Name for new AVD from '{template.Name}'",
            body: "Pick a name for the new AVD.",
            initial: $"{template.Name}-new",
            okText: "Create",
            validate: text =>
            {
                var t = text?.Trim() ?? "";
                if (string.IsNullOrEmpty(t)) return "Name cannot be empty.";
                if (!AvdService.IsSafeAvdName(t)) return "Only letters, digits, '.', '_' and '-' are allowed.";
                if (_avds.IsNameTaken(t)) return $"An AVD named '{t}' already exists.";
                return null;
            });
        if (avdName is null) return;

        IsBusy = true;
        try
        {
            await _templates.ApplyTemplateAsync(avdName.Trim(), template);
            await RefreshAsync();
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task ExportHandoffAsync(Avd? avd)
    {
        if (IsBusy || avd is null) return;
        if (avd.RunningSerial is null) { _log.Warning("Launch this AVD first to export its environment."); return; }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export environment handoff",
            Filter = "JSON (*.json)|*.json|All files|*.*",
            FileName = $"{avd.Name}-handoff.json",
        };
        if (dlg.ShowDialog() != true) return;

        IsBusy = true;
        try
        {
            var descriptor = await _handoff.BuildDescriptorAsync(avd.RunningSerial);
            _handoff.ExportJson(descriptor, dlg.FileName);
        }
        catch (System.Exception ex) { _log.Error("Handoff export failed: " + ex.Message); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task RunRecipeAsync()
    {
        if (IsBusy) return;
        var recipes = _recipes.List();
        if (recipes.Count == 0) { _log.Warning("No saved recipes. Save one from Settings or create a JSON in %LOCALAPPDATA%\\AndroidEmulatorPlus\\recipes\\."); return; }

        var emu = _activeDevices.ResolveOnlineEmulator(_monitor.Current);
        if (emu is null) { _log.Warning(_activeDevices.ExplainEmulatorSelection(_monitor.Current)); return; }

        var names = recipes.Select(r => r.Name).ToList();
        var pick = Views.PromptDialog.Show(
            owner: null,
            header: "Run recipe",
            body: $"Available: {string.Join(", ", names)}\n\nEnter recipe name:",
            initial: names[0],
            okText: "Run",
            validate: text => recipes.Any(r => r.Name.Equals(text?.Trim(), System.StringComparison.OrdinalIgnoreCase))
                ? null : "No recipe with that name.");
        if (pick is null) return;

        var recipe = recipes.First(r => r.Name.Equals(pick.Trim(), System.StringComparison.OrdinalIgnoreCase));
        IsBusy = true;
        try
        {
            var result = await _recipes.RunAsync(recipe, emu.Serial, new Progress<string>(s => _log.Info(s)), _lifetime.Stopping);
            _log.Success($"Recipe '{recipe.Name}': {result.Completed} ok, {result.Failed} fail.");
        }
        catch (OperationCanceledException) { _log.Warning("Recipe cancelled."); }
        catch (System.Exception ex) { _log.Error("Recipe failed: " + ex.Message); }
        finally { IsBusy = false; }
    }
}
