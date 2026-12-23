using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using AndroidEmulatorPlus.Models;
using AndroidEmulatorPlus.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AndroidEmulatorPlus.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    public LogService Log { get; }
    public AvdViewModel AvdVm { get; }
    public RootViewModel RootVm { get; }
    public MigrateViewModel MigrateVm { get; }
    public AppsViewModel AppsVm { get; }
    public ConfigViewModel ConfigVm { get; }
    public InstallViewModel InstallVm { get; }
    public LogcatViewModel LogcatVm { get; }
    public ConsoleViewModel ConsoleVm { get; }

    [ObservableProperty] private string _activeSection = "Avd";

    [ObservableProperty] private string _sdkStatusText = "";
    [ObservableProperty] private string _sdkDetailText = "";
    [ObservableProperty] private string _phoneStatusText = "no phone";
    [ObservableProperty] private string _phoneDetailText = "No phone connected.";
    [ObservableProperty] private string _emulatorStatusText = "no emulator";
    [ObservableProperty] private string _emulatorDetailText = "No emulator connected.";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRecord))]
    private bool _hasEmulatorAttached;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRecord))]
    private bool _isRecording;
    /// <summary>A recording can be stopped whichever emulator is chosen now, or none.</summary>
    public bool CanRecord => HasEmulatorAttached || IsRecording;
    [ObservableProperty] private string _recordButtonText = "Record";
    /// <summary>There's something to choose: several phones, or one that isn't chosen because another disconnected.</summary>
    [ObservableProperty] private bool _canChoosePhone;
    [ObservableProperty] private bool _canChooseEmulator;
    public ObservableCollection<Device> AvailablePhones { get; } = new();
    public ObservableCollection<Device> AvailableEmulators { get; } = new();
    [ObservableProperty] private Device? _selectedPhone;
    [ObservableProperty] private Device? _selectedEmulator;

    private readonly SdkLocator _sdk;
    private readonly DeviceMonitor _devices;
    private readonly ActiveDeviceContext _activeDevices;
    private readonly AdbService _adb;
    private readonly ScreenRecordService _record;
    private readonly SettingsService _settings;
    private readonly ScrcpyService _scrcpy;
    private readonly UpdateService _updates;
    private readonly AppLifetime _lifetime;

    public MainViewModel(LogService log,
        AvdViewModel avd, RootViewModel root, MigrateViewModel mig,
        AppsViewModel apps, ConfigViewModel cfg, InstallViewModel install, LogcatViewModel logcat, ConsoleViewModel console,
        SdkLocator sdk, DeviceMonitor devices, ActiveDeviceContext activeDevices, AdbService adb, ScreenRecordService record,
        SettingsService settings, ScrcpyService scrcpy, UpdateService updates, AppLifetime lifetime)
    {
        _lifetime = lifetime;
        Log = log;
        AvdVm = avd;
        RootVm = root;
        MigrateVm = mig;
        AppsVm = apps;
        ConfigVm = cfg;
        InstallVm = install;
        LogcatVm = logcat;
        ConsoleVm = console;
        _sdk = sdk;
        _devices = devices;
        _activeDevices = activeDevices;
        _adb = adb;
        _record = record;
        _settings = settings;
        _scrcpy = scrcpy;
        _updates = updates;
        _devices.Changed += UpdateDevices;
        RefreshSdk();
        // If the SDK isn't there yet, land on Install rather than the empty AVDs list.
        if (!_sdk.IsReady) _activeSection = "Install";
        Log.Info("AndroidEmulatorPlus v0.2.8 ready.");
    }

    partial void OnSelectedPhoneChanged(Device? value)
    {
        if (_updatingDevices || value is null) return;
        _activeDevices.SelectPhone(value);
        ShowDevices();
    }

    partial void OnSelectedEmulatorChanged(Device? value)
    {
        if (_updatingDevices || value is null) return;
        _activeDevices.SelectEmulator(value);
        ShowDevices();
    }

    [RelayCommand]
    private void OpenSettings()
    {
        var dlg = new Views.SettingsDialog(_settings, _updates, _lifetime)
        {
            Owner = System.Windows.Application.Current?.MainWindow,
        };
        dlg.ShowDialog();

        // C-10: if Settings → "Show welcome wizard…" reset HasSeenWizard, reopen it.
        if (!_settings.Current.HasSeenWizard)
        {
            var sdk = App.Services.GetService(typeof(SdkLocator)) as SdkLocator;
            var avds = App.Services.GetService(typeof(AvdService)) as AvdService;
            if (sdk is not null && avds is not null)
            {
                var w = new Views.WelcomeDialog(this, _settings, sdk, avds)
                {
                    Owner = System.Windows.Application.Current?.MainWindow,
                };
                w.ShowDialog();
            }
        }
    }

    private string? _lastSeenEmuSerial;
    private int _deviceDetailsGeneration;
    private bool _updatingDevices;

    /// <summary>Shows a new device list. The chosen phone and emulator stay chosen while they're connected.</summary>
    public void UpdateDevices(IReadOnlyList<Device> devs)
    {
        // Emptying a list makes its box write back that nothing is chosen. That isn't the user's choice.
        _updatingDevices = true;
        try
        {
            Fill(AvailablePhones, devs.Where(d => !d.IsEmulator));
            Fill(AvailableEmulators, devs.Where(d => d.IsEmulator));
            _activeDevices.Update(devs);
            SelectedPhone = _activeDevices.ResolvePhone(devs);
            SelectedEmulator = _activeDevices.ResolveEmulator(devs);
        }
        finally { _updatingDevices = false; }
        ShowDevices();

        static void Fill(ObservableCollection<Device> list, IEnumerable<Device> devices)
        {
            list.Clear();
            foreach (var d in devices) list.Add(d);
        }

        // C-16: auto-launch scrcpy when a new emulator comes online.
        var currentSerial = SelectedEmulator?.IsOnline == true ? SelectedEmulator.Serial : null;
        if (_settings.Current.AutoScrcpy
            && currentSerial is not null
            && currentSerial != _lastSeenEmuSerial)
        {
            try { _scrcpy.Launch(currentSerial); } catch { }
        }
        _lastSeenEmuSerial = currentSerial;
    }

    private void ShowDevices()
    {
        var phone = SelectedPhone;
        var emu = SelectedEmulator;
        CanChoosePhone = AvailablePhones.Count > 1 || (phone is null && AvailablePhones.Count > 0);
        CanChooseEmulator = AvailableEmulators.Count > 1 || (emu is null && AvailableEmulators.Count > 0);
        PhoneStatusText = phone?.Display ?? (CanChoosePhone ? "choose a phone" : "no phone");
        EmulatorStatusText = emu?.Serial ?? (CanChooseEmulator ? "choose an emulator" : "no emulator");
        PhoneDetailText = phone is null ? _activeDevices.ExplainPhoneSelection(AvailablePhones) : "Checking device trust details...";
        EmulatorDetailText = emu is null ? _activeDevices.ExplainEmulatorSelection(AvailableEmulators) : "Checking device trust details...";
        HasEmulatorAttached = emu is not null && emu.IsOnline;
        _lifetime.Track(RefreshDeviceDiagnosticsAsync(phone, emu, ++_deviceDetailsGeneration));
    }

    private async Task RefreshDeviceDiagnosticsAsync(Device? phone, Device? emu, int generation)
    {
        if (phone is not null)
            await ApplyDiagnosticsAsync(phone, isPhone: true, generation);
        if (emu is not null)
            await ApplyDiagnosticsAsync(emu, isPhone: false, generation);
    }

    private async Task ApplyDiagnosticsAsync(Device device, bool isPhone, int generation)
    {
        DeviceDiagnostics details;
        try
        {
            details = await _adb.GetDeviceDiagnosticsAsync(device);
        }
        catch (Exception ex)
        {
            if (generation != _deviceDetailsGeneration) return;
            var fallback = $"{device.Display}: trust details unavailable ({ex.Message})";
            if (isPhone) PhoneDetailText = fallback;
            else EmulatorDetailText = fallback;
            return;
        }

        if (generation != _deviceDetailsGeneration) return;
        var status = BuildDeviceStatusText(device, details);
        if (isPhone)
        {
            PhoneStatusText = status;
            PhoneDetailText = $"{device.Display}: {details.Summary}";
        }
        else
        {
            EmulatorStatusText = status;
            EmulatorDetailText = $"{device.Serial}: {details.Summary}";
        }

        if (details.IsPatchUnknown)
            Log.Warning($"{device.Serial}: Android security patch level is unknown before privileged ADB actions.");
        else if (details.IsPatchStale)
            Log.Warning($"{device.Serial}: Android security patch level {details.SecurityPatch} is stale before privileged ADB actions.");
        if (details.Transport == "wireless")
            Log.Warning($"{device.Serial}: ADB transport is wireless; confirm this is a trusted network before migration/root actions.");
    }

    private static string BuildDeviceStatusText(Device device, DeviceDiagnostics details)
    {
        var name = device.IsEmulator ? device.Serial : device.Display;
        var api = string.IsNullOrWhiteSpace(details.ApiLevel) ? "API ?" : $"API {details.ApiLevel}";
        var patch = details.IsPatchUnknown ? "patch ?" : details.IsPatchStale ? "patch stale" : "patch ok";
        return $"{name} · {details.Transport} · {api} · {patch}";
    }

    /// <summary>The commands that are running now, on every page.</summary>
    public IEnumerable<Task> RunningCommands()
        => new object[] { this, AvdVm, RootVm, MigrateVm, AppsVm, ConfigVm, InstallVm, LogcatVm, ConsoleVm }
            .SelectMany(page => page.GetType().GetProperties()
                .Where(p => typeof(IAsyncRelayCommand).IsAssignableFrom(p.PropertyType))
                .Select(p => ((IAsyncRelayCommand)p.GetValue(page)!).ExecutionTask))
            .OfType<Task>()
            .Where(t => !t.IsCompleted);

    [RelayCommand]
    private async Task ScreenshotAsync()
    {
        var emu = _activeDevices.ResolveOnlineEmulator(_devices.Current);
        if (emu is null) { Log.Warning(_activeDevices.ExplainEmulatorSelection(_devices.Current)); return; }
        var dir = _settings.MediaFolder;
        var dest = Path.Combine(dir, $"screenshot-{DateTime.Now:yyyyMMdd-HHmmss}.png");
        Log.Info($"Taking screenshot from {emu.Serial}…");
        bool ok;
        try { ok = await _adb.ScreenshotAsync(emu.Serial, dest, _lifetime.Stopping); }
        catch (Exception ex)
        {
            Log.Error("Screenshot failed: " + ex.Message);
            return;
        }
        if (ok)
        {
            Log.Success($"Saved: {dest}");
            try { Process.Start(new ProcessStartInfo(dest) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Warning("Couldn't open viewer: " + ex.Message); }
        }
        else Log.Error("Screenshot failed.");
    }

    public void RefreshSdk()
    {
        _sdk.Refresh();
        SdkStatusText = _sdk.IsReady ? "Ready" : "Not found";
        SdkDetailText = _sdk.IsReady
            ? _sdk.SdkRoot ?? "SDK detected."
            : "Open the Install / SDK tab to set up Android tooling.";
    }

    [RelayCommand]
    private void Navigate(string section)
    {
        ActiveSection = section;
        if (section == "Avd") AvdVm.RefreshCommand.Execute(null);
        if (section == "Apps") AppsVm.RefreshCommand.Execute(null);
        if (section == "Config") ConfigVm.RefreshCommand.Execute(null);
        if (section == "Root") RootVm.RefreshCommand.Execute(null);
        if (section == "Migrate") MigrateVm.RefreshCommand.Execute(null);
        if (section == "Install") InstallVm.RefreshCommand.Execute(null);
    }

    [RelayCommand]
    private void LaunchScrcpy()
    {
        var emu = _activeDevices.ResolveOnlineEmulator(_devices.Current);
        if (emu is null) { Log.Warning(_activeDevices.ExplainEmulatorSelection(_devices.Current)); return; }
        _scrcpy.Launch(emu.Serial);
    }

    /// <summary>Refresh whatever tab is currently active.</summary>
    [RelayCommand]
    private void RefreshActive()
    {
        switch (ActiveSection)
        {
            case "Avd": AvdVm.RefreshCommand.Execute(null); break;
            case "Apps": AppsVm.RefreshCommand.Execute(null); break;
            case "Config": ConfigVm.RefreshCommand.Execute(null); break;
            case "Root": RootVm.RefreshCommand.Execute(null); break;
            case "Migrate": MigrateVm.RefreshCommand.Execute(null); break;
            case "Install": InstallVm.RefreshCommand.Execute(null); break;
            case "Logcat":  /* logcat has start/stop, no refresh */ break;
            case "Console": /* console is request/response, no refresh */ break;
        }
    }

    /// <summary>Clear the in-app log panel.</summary>
    [RelayCommand]
    private void ClearLog() => Log.Clear();

    /// <summary>
    /// A-14: Start/stop screen recording from the top-bar toggle. Saves to
    /// %USERPROFILE%/Pictures/AndroidEmulatorPlus/ once stopped.
    /// </summary>
    [RelayCommand]
    private async Task RecordAsync()
    {
        if (_record.IsRecording)
        {
            var dir = _settings.MediaFolder;
            string? local = null;
            try { local = await _record.StopAsync(dir); }
            catch (Exception ex) { Log.Error("Recording stop failed: " + ex.Message); }
            finally
            {
                IsRecording = false;
                RecordButtonText = "Record";
            }
            if (local is not null && !_lifetime.Stopping.IsCancellationRequested)
            {
                try { Process.Start(new ProcessStartInfo(System.IO.Path.GetDirectoryName(local)!) { UseShellExecute = true }); }
                catch { }
            }
            return;
        }
        var emu = _activeDevices.ResolveOnlineEmulator(_devices.Current);
        if (emu is null) { Log.Warning(_activeDevices.ExplainEmulatorSelection(_devices.Current)); return; }
        var remote = _record.Start(emu.Serial);
        if (remote is null) return;
        IsRecording = true;
        RecordButtonText = "Stop recording";
    }
}
