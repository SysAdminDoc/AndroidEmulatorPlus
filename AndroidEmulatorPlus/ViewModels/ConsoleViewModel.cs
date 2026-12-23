using AndroidEmulatorPlus.Helpers;
using AndroidEmulatorPlus.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AndroidEmulatorPlus.ViewModels;

/// <summary>
/// Drives the Console tab: sensor / GPS / battery / telephony / network simulation
/// against a running emulator. All commands go through ConsoleService.SendAsync.
/// </summary>
public sealed partial class ConsoleViewModel : ObservableObject
{
    private readonly ConsoleService _console;
    private readonly AdbService _adb;
    private readonly DeviceMonitor _monitor;
    private readonly ActiveDeviceContext _activeDevices;
    private readonly NetworkProfileService _networkProfiles;
    private readonly LogService _log;

    [ObservableProperty] private double _gpsLatitude = 37.422;
    [ObservableProperty] private double _gpsLongitude = -122.084;
    [ObservableProperty] private int _batteryPercent = 100;
    [ObservableProperty] private string _powerStatus = "full";
    [ObservableProperty] private string _gsmNumber = "5551234";
    [ObservableProperty] private string _smsNumber = "5551234";
    [ObservableProperty] private string _smsBody = "Test from AEP";
    [ObservableProperty] private string _networkSpeed = "full";
    [ObservableProperty] private string _networkDelay = "none";
    [ObservableProperty] private NetworkProfile? _selectedNetworkProfile;
    [ObservableProperty] private string _freeFormArgs = "";
    [ObservableProperty] private string _lastResult = "";
    [ObservableProperty] private string _networkInfoText = "";
    [ObservableProperty] private bool _hasNetworkInfo;
    [ObservableProperty] private double _accelX;
    [ObservableProperty] private double _accelY = 9.8;
    [ObservableProperty] private double _accelZ;
    [ObservableProperty] private double _gyroX;
    [ObservableProperty] private double _gyroY;
    [ObservableProperty] private double _gyroZ;
    [ObservableProperty] private bool _clipboardSyncEnabled;
    [ObservableProperty] private string _clipboardSyncStatus = "Off";

    private CancellationTokenSource? _clipSyncCts;
    private readonly AppLifetime _lifetime;
    private string _lastEmuClip = "";
    private string _lastHostClip = "";

    public IReadOnlyList<string> PowerStates { get; } = new[] { "full", "charging", "discharging", "not-charging", "unknown" };
    public IReadOnlyList<string> Speeds { get; } = new[] { "full", "gsm", "edge", "umts", "hsdpa", "lte" };
    public IReadOnlyList<string> Delays { get; } = new[] { "none", "gprs", "edge", "umts" };
    public IReadOnlyList<NetworkProfile> NetworkProfiles => _networkProfiles.Profiles;

    public ConsoleViewModel(ConsoleService console, AdbService adb, DeviceMonitor monitor, ActiveDeviceContext activeDevices,
        NetworkProfileService networkProfiles, LogService log, AppLifetime lifetime)
    {
        _lifetime = lifetime;
        _console = console;
        _adb = adb;
        _monitor = monitor;
        _activeDevices = activeDevices;
        _networkProfiles = networkProfiles;
        _log = log;
    }

    partial void OnSelectedNetworkProfileChanged(NetworkProfile? value)
    {
        if (value is null) return;
        NetworkSpeed = value.Speed;
        NetworkDelay = value.Delay;
    }

    private string? ActiveSerial() => _activeDevices.ResolveOnlineEmulator(_monitor.Current)?.Serial;

    /// <summary>Sends commands one after another, up to the first one the console refuses, and shows what it said.</summary>
    private async Task SendAsync(string what, params Func<string, CancellationToken, Task<ProcessResult>>[] commands)
    {
        if (ActiveSerial() is not { } serial) { _log.Warning(_activeDevices.ExplainEmulatorSelection(_monitor.Current)); return; }
        using var limit = _lifetime.Link();
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var said = new List<string>();
        var ok = true;
        try
        {
            foreach (var command in commands)
            {
                var reply = await command(serial, limit.Token);
                said.Add(reply.Combined.Trim());
                ok = reply.Success;
                if (!ok) break;
            }
        }
        catch (Exception ex)
        {
            if (_lifetime.Stopping.IsCancellationRequested) return;
            said.Add(ex is OperationCanceledException ? "The emulator didn't answer within 30 seconds." : ex.Message);
            ok = false;
        }
        LastResult = string.Join('\n', said);
        if (ok) _log.Info(what);
        else _log.Error($"{what}: {said[^1]}");
    }

    [RelayCommand]
    private Task SetGeoAsync() => SendAsync($"geo fix {GpsLongitude},{GpsLatitude}",
        (s, ct) => _console.GeoFixAsync(s, GpsLongitude, GpsLatitude, ct));

    [RelayCommand]
    private Task SetBatteryAsync() => SendAsync($"power capacity {BatteryPercent}, status {PowerStatus}",
        (s, ct) => _console.PowerCapacityAsync(s, BatteryPercent, ct),
        (s, ct) => _console.PowerStatusAsync(s, PowerStatus, ct));

    [RelayCommand]
    private Task RingAsync() => SendAsync($"gsm call {GsmNumber}", (s, ct) => _console.GsmCallAsync(s, GsmNumber, ct));

    [RelayCommand]
    private Task SendSmsAsync() => SendAsync($"sms send {SmsNumber}", (s, ct) => _console.SmsSendAsync(s, SmsNumber, SmsBody, ct));

    [RelayCommand]
    private Task SetNetworkAsync() => SendAsync($"network speed {NetworkSpeed}, delay {NetworkDelay}",
        (s, ct) => _console.NetworkSpeedAsync(s, NetworkSpeed, ct),
        (s, ct) => _console.NetworkDelayAsync(s, NetworkDelay, ct));

    [RelayCommand]
    private Task SetAccelerometerAsync() => SetSensorAsync("acceleration", AccelX, AccelY, AccelZ);

    [RelayCommand]
    private Task SetGyroscopeAsync() => SetSensorAsync("gyroscope", GyroX, GyroY, GyroZ);

    private Task SetSensorAsync(string sensor, double x, double y, double z)
    {
        // The console wants a decimal point, also where Windows writes a comma.
        var value = FormattableString.Invariant($"{x:F2}:{y:F2}:{z:F2}");
        return SendAsync($"{sensor} {value}", (s, ct) => _console.SendAsync(s, ["sensor", "set", sensor, value], ct));
    }

    [RelayCommand]
    private async Task ShowNetworkInfoAsync()
    {
        if (ActiveSerial() is not { } s) { _log.Warning(_activeDevices.ExplainEmulatorSelection(_monitor.Current)); return; }
        var r = await _adb.ShellAsync(s, "ip -4 addr show | grep inet");
        var lines = new List<string>();
        lines.Add($"Serial: {s}");
        foreach (var line in r.StdOut.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!string.IsNullOrEmpty(trimmed)) lines.Add(trimmed);
        }

        var devices = _monitor.Current.Where(d => d.IsEmulator && d.IsOnline).ToList();
        if (devices.Count > 1)
        {
            lines.Add("");
            lines.Add($"Peer AVDs: {devices.Count} emulators running");
            foreach (var d in devices)
                lines.Add($"  {d.Serial} ({d.Model})");
            lines.Add("");
            lines.Add("Peer connectivity test:");
            lines.Add($"  adb -s {s} shell ping -c 3 10.0.2.15");
        }
        NetworkInfoText = string.Join("\n", lines);
        HasNetworkInfo = true;
    }

    [RelayCommand]
    private async Task SendFreeFormAsync()
    {
        if (string.IsNullOrWhiteSpace(FreeFormArgs)) return;
        IReadOnlyList<string> args;
        try { args = ConsoleService.ParseEmuArgs(FreeFormArgs); }
        catch (FormatException ex) { _log.Warning(ex.Message); return; }
        await SendAsync("Console command", (s, ct) => _console.SendAsync(s, args, ct));
    }

    [RelayCommand]
    private void ToggleClipboardSync()
    {
        if (ClipboardSyncEnabled)
        {
            _clipSyncCts?.Cancel();
            _clipSyncCts?.Dispose();
            _clipSyncCts = null;
            ClipboardSyncEnabled = false;
            ClipboardSyncStatus = "Off";
            _log.Info("Clipboard sync stopped.");
            return;
        }
        ClipboardSyncEnabled = true;
        ClipboardSyncStatus = "Syncing...";
        _clipSyncCts = _lifetime.Link();
        _lifetime.Track(ClipboardSyncLoopAsync(_clipSyncCts.Token));
        _log.Info("Clipboard sync started.");
    }

    private async Task ClipboardSyncLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(2000, ct);
                if (ActiveSerial() is not { } s) continue;

                try
                {
                    var hostText = "";
                    if (System.Windows.Application.Current?.Dispatcher is { } d)
                        hostText = await d.InvokeAsync(() =>
                        {
                            try { return System.Windows.Clipboard.GetText(); } catch { return ""; }
                        });

                    if (!string.IsNullOrEmpty(hostText) && hostText != _lastHostClip)
                    {
                        _lastHostClip = hostText;
                        await _console.ClipboardSetAsync(_adb, s, hostText, ct);
                        ClipboardSyncStatus = "Host → Emu";
                    }

                    var emuR = await _console.ClipboardGetAsync(_adb, s, ct);
                    var emuText = emuR.Success ? emuR.StdOut.Trim() : "";
                    if (!string.IsNullOrEmpty(emuText) && emuText != _lastEmuClip && emuText != _lastHostClip)
                    {
                        _lastEmuClip = emuText;
                        if (System.Windows.Application.Current?.Dispatcher is { } d2)
                            await d2.InvokeAsync(() =>
                            {
                                try { System.Windows.Clipboard.SetText(emuText); } catch { }
                            });
                        ClipboardSyncStatus = "Emu → Host";
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            ClipboardSyncEnabled = false;
            ClipboardSyncStatus = "Off";
        }
    }

    /// <summary>B-07 clipboard helpers — manual paste/pull, not background sync.</summary>
    [RelayCommand]
    private async Task PullClipboardAsync()
    {
        if (ActiveSerial() is not { } s) { _log.Warning(_activeDevices.ExplainEmulatorSelection(_monitor.Current)); return; }
        var r = await _console.ClipboardGetAsync(_adb, s);
        if (r.Success)
        {
            try { System.Windows.Clipboard.SetText(r.StdOut.Trim()); }
            catch { /* ignored */ }
            LastResult = "Pulled from emulator → host clipboard.";
            _log.Info("clipboard pulled");
        }
        else LastResult = "Pull failed: " + r.Combined.Trim();
    }

    [RelayCommand]
    private async Task PushClipboardAsync()
    {
        if (ActiveSerial() is not { } s) { _log.Warning(_activeDevices.ExplainEmulatorSelection(_monitor.Current)); return; }
        string text = "";
        try { text = System.Windows.Clipboard.GetText(); } catch { }
        if (string.IsNullOrEmpty(text)) { LastResult = "Host clipboard is empty."; return; }
        var r = await _console.ClipboardSetAsync(_adb, s, text);
        LastResult = r.Success ? "Pushed host clipboard → emulator." : ("Push failed: " + r.Combined.Trim());
        if (r.Success) _log.Info("clipboard pushed");
    }
}
