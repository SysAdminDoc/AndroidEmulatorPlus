using System.Collections.ObjectModel;
using AndroidEmulatorPlus.Models;
using AndroidEmulatorPlus.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace AndroidEmulatorPlus.ViewModels;

public sealed partial class RootViewModel : ObservableObject
{
    private readonly RootService _root;
    private readonly AdbService _adb;
    private readonly AvdService _avds;
    private readonly LogService _log;
    private readonly DeviceMonitor _monitor;
    private readonly ActiveDeviceContext _activeDevices;
    private readonly SdkLocator _sdk;
    private readonly MagiskService _magisk;
    private readonly CaCertService _caCert;
    private readonly FridaService _frida;
    private readonly ToastService _toast;

    public ObservableCollection<Avd> Avds { get; } = new();
    [ObservableProperty] private Avd? _selectedAvd;
    [ObservableProperty] private string _status = "—";
    [ObservableProperty] private string _step = "";
    [ObservableProperty] private bool _isBusy;
    /// <summary>A Magisk release newer than the tested one, once the user has looked for it.</summary>
    [ObservableProperty] private DownloadService.MagiskAsset? _newerMagisk;
    public string TestedMagisk => RootService.TestedMagisk;
    public string NewerMagiskNextStep => NewerMagisk is null ? "" : RootService.NextStep(NewerMagisk.Tag);
    partial void OnNewerMagiskChanged(DownloadService.MagiskAsset? value) => OnPropertyChanged(nameof(NewerMagiskNextStep));
    [ObservableProperty] private string _caCertStatus = "No CA certificate installed this session.";
    [ObservableProperty] private string _fridaStatus = "No emulator attached.";
    [ObservableProperty] private bool _isFridaRunning;
    [ObservableProperty] private bool _hasDownloadProgress;
    [ObservableProperty] private bool _isDownloadProgressIndeterminate = true;
    [ObservableProperty] private double _downloadProgress;
    [ObservableProperty] private string _downloadProgressText = "";

    private CancellationTokenSource? _cts;
    private readonly AppLifetime _lifetime;

    public RootViewModel(RootService root, AdbService adb, AvdService avds, LogService log,
        DeviceMonitor monitor, ActiveDeviceContext activeDevices, SdkLocator sdk, MagiskService magisk,
        CaCertService caCert, FridaService frida, ToastService toast, AppLifetime lifetime)
    {
        _lifetime = lifetime;
        _root = root;
        _adb = adb;
        _avds = avds;
        _log = log;
        _monitor = monitor;
        _activeDevices = activeDevices;
        _sdk = sdk;
        _magisk = magisk;
        _caCert = caCert;
        _frida = frida;
        _toast = toast;
        _activeDevices.EmulatorChanged += () => _lifetime.Track(RefreshAsync());
    }

    /// <summary>C-07 / R-03: opens the Magisk module manager for the selected AVD.</summary>
    [RelayCommand]
    private async Task OpenModulesAsync()
    {
        string? serial = null;
        await RunExclusiveAsync(async (_, ct) => serial = (await SelectedEmulatorAsync(ct))?.Serial);
        if (serial is null) return;
        var dlg = new Views.MagiskModulesDialog(_magisk, serial, _lifetime)
        {
            Owner = System.Windows.Application.Current?.MainWindow,
        };
        dlg.ShowDialog();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        // Emptying the list also empties the box, and then another AVD than the chosen one would be rooted.
        var chosen = SelectedAvd?.Name;
        Avds.Clear();
        foreach (var a in _avds.List()) Avds.Add(a);
        SelectedAvd = chosen is null ? Avds.FirstOrDefault() : Avds.FirstOrDefault(a => a.Name == chosen);
        var emu = _activeDevices.ResolveOnlineEmulator(_monitor.Current);
        if (emu is not null)
        {
            var rooted = await _root.CheckRootAsync(emu.Serial, attempts: 1, default);
            Status = rooted ? $"{emu.Serial} is rooted: su answers as root." : $"{emu.Serial} isn't rooted, or root isn't granted to the shell.";
            await RefreshFridaStateAsync(emu.Serial);
        }
        else
        {
            Status = _activeDevices.ExplainEmulatorSelection(_monitor.Current);
            FridaStatus = "No emulator attached.";
            IsFridaRunning = false;
        }
    }

    /// <summary>Roots the selected AVD with the Magisk version this app was tested with. Starts the AVD if it isn't running.</summary>
    [RelayCommand]
    private Task RootAsync() => RootWithAsync(null);

    [RelayCommand]
    private Task RootWithNewerAsync() => RootWithAsync(NewerMagisk);

    private Task RootWithAsync(DownloadService.MagiskAsset? newerMagisk) => RunExclusiveAsync(async (progress, ct) =>
    {
        if (SelectedAvd is null) { _log.Warning("Pick an AVD first."); return; }
        var avd = SelectedAvd.Name;
        ResetDownloadProgress();
        var rooted = await _root.RootAsync(avd, newerMagisk, progress, l => _log.Detail(l),
            new Progress<(long received, long? total)>(ReportDownloadProgress), ct);
        if (rooted)
        {
            _log.Success($"'{avd}' is rooted: su answered as root after the restart.");
            _toast.Show("Root complete", $"'{avd}' restarted with root.");
        }
        else
        {
            var next = RootService.NextStep(newerMagisk?.Tag ?? RootService.TestedMagisk);
            _log.Warning($"'{avd}' started with Magisk, but Magisk doesn't give the shell root yet. {next}");
            _toast.Show("One step left", next);
        }
        await RefreshAsync();
    });

    [RelayCommand]
    private Task FindNewerMagiskAsync() => RunExclusiveAsync(async (progress, ct) =>
    {
        progress.Report("Looking for a newer Magisk…");
        NewerMagisk = await _root.FindNewerMagiskAsync(ct);
        if (NewerMagisk is null) _log.Info($"No release newer than Magisk {RootService.TestedMagisk} was found.");
    });

    /// <summary>Runs one rooting command at a time, with its steps on the page and errors in the log.</summary>
    private async Task RunExclusiveAsync(Func<IProgress<string>, CancellationToken, Task> work)
    {
        if (IsBusy) return;
        IsBusy = true;
        _cts = _lifetime.Link();
        try
        {
            await work(new Progress<string>(s => { if (IsBusy) Step = s; _log.Info(s); }), _cts.Token);
        }
        catch (OperationCanceledException)
        {
            _log.Warning("Canceled.");
        }
        catch (Exception ex)
        {
            _log.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
            Step = "";
            HasDownloadProgress = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        try { _cts?.Cancel(); } catch { }
    }

    [RelayCommand]
    private async Task InstallCaCertAsync()
    {
        if (IsBusy) return;
        var emu = CurrentOnlineEmulator();
        if (emu is null) { _log.Warning("CA cert install: " + _activeDevices.ExplainEmulatorSelection(_monitor.Current)); return; }

        var dlg = new OpenFileDialog
        {
            Title = "Choose proxy CA certificate",
            Filter = "Certificate files (*.cer;*.crt;*.pem;*.der)|*.cer;*.crt;*.pem;*.der|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dlg.ShowDialog() != true) return;

        IsBusy = true;
        _cts = _lifetime.Link();
        var progress = new Progress<string>(s => { Step = s; CaCertStatus = s; _log.Info(s); });
        try
        {
            var ok = await _caCert.InstallCaCertAsync(emu.Serial, dlg.FileName, progress, _cts.Token);
            CaCertStatus = ok ? "Installed. Reboot the emulator to activate." : "Install failed.";
        }
        catch (OperationCanceledException)
        {
            CaCertStatus = "Install cancelled.";
            _log.Warning("CA cert install cancelled.");
        }
        catch (Exception ex)
        {
            CaCertStatus = "Install failed.";
            _log.Error("CA cert install failed: " + ex.Message);
        }
        finally
        {
            IsBusy = false;
            Step = "";
            _cts?.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private async Task DeployFridaAsync()
    {
        if (IsBusy) return;
        var emu = CurrentOnlineEmulator();
        if (emu is null) { _log.Warning("Frida deploy: " + _activeDevices.ExplainEmulatorSelection(_monitor.Current)); return; }

        IsBusy = true;
        ResetDownloadProgress();
        _cts = _lifetime.Link();
        var progress = new Progress<string>(s => { Step = s; FridaStatus = s; _log.Info(s); });
        try
        {
            var ok = await _frida.DeployAsync(emu.Serial, progress,
                new Progress<(long received, long? total)>(ReportDownloadProgress), _cts.Token);
            IsFridaRunning = ok && await _frida.IsRunningAsync(emu.Serial);
            FridaStatus = IsFridaRunning ? "frida-server is running." : "frida-server deployed; start status uncertain.";
        }
        catch (OperationCanceledException)
        {
            FridaStatus = "Deploy cancelled.";
            _log.Warning("Frida deploy cancelled.");
        }
        catch (Exception ex)
        {
            FridaStatus = "Deploy failed.";
            _log.Error("Frida deploy failed: " + ex.Message);
        }
        finally
        {
            IsBusy = false;
            Step = "";
            HasDownloadProgress = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private async Task StopFridaAsync()
    {
        var emu = CurrentOnlineEmulator();
        if (emu is null) { _log.Warning("Frida stop: " + _activeDevices.ExplainEmulatorSelection(_monitor.Current)); return; }
        IsBusy = true;
        try
        {
            await _frida.StopAsync(emu.Serial);
            IsFridaRunning = false;
            FridaStatus = "frida-server stopped.";
        }
        catch (Exception ex)
        {
            FridaStatus = "Stop failed.";
            _log.Error("Frida stop failed: " + ex.Message);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task RefreshFridaStatusAsync()
    {
        var emu = CurrentOnlineEmulator();
        if (emu is null)
        {
            FridaStatus = "No emulator attached.";
            IsFridaRunning = false;
            return;
        }
        await RefreshFridaStateAsync(emu.Serial);
    }

    /// <summary>B-08: says what Root would do, or why it can't, without changing anything.</summary>
    [RelayCommand]
    private Task DryRunAsync() => RunExclusiveAsync(async (_, ct) =>
    {
        if (SelectedAvd is null) { _log.Warning("Pick an AVD first."); return; }
        var plan = await _root.PlanAsync(SelectedAvd.Name, ct);
        _log.Info($"'{plan.Avd}' can be rooted. rootAVD {RootService.RootAvdPinnedRef[..7]} would patch a copy of {plan.Ramdisk} with Magisk {RootService.TestedMagisk} "
            + $"through {plan.Serial} (API {plan.ApiLevel}, {plan.Abi}). The copy goes to {AvdRoot.RamdiskOf(plan.AvdDir)}. The system image stays as it is.");
    });

    [RelayCommand]
    private Task VerifyAsync() => RunExclusiveAsync(async (progress, ct) =>
    {
        if (await SelectedEmulatorAsync(ct) is not (string avd, string serial)) return;
        progress.Report($"Asking '{avd}' for root. If the emulator shows a request, choose Grant.");
        if (!await _root.CheckRootAsync(serial, attempts: 3, ct))
            _log.Warning($"Magisk doesn't give the shell root in '{avd}' yet. " + RootService.NextStep(_root.MagiskVersionOf(avd) ?? RootService.TestedMagisk));
        else if (await _root.PersistShellPolicyAsync(serial, ct))
            _log.Success($"'{avd}' is rooted, and Magisk always allows the shell from now on.");
        else
            _log.Success($"'{avd}' is rooted.");
        await RefreshAsync();
    });

    /// <summary>The emulator that runs the AVD selected on this page. Null, with the reason in the log, when there's none.</summary>
    private async Task<(string Avd, string Serial)?> SelectedEmulatorAsync(CancellationToken ct)
    {
        if (SelectedAvd?.Name is not { } avd) { _log.Warning("Pick an AVD first."); return null; }
        if (await _adb.EmulatorForAvdAsync(avd, ct) is { } emulator) return (avd, emulator.Serial);
        _log.Warning($"'{avd}' isn't running, or Android isn't up yet. Start it, then try again.");
        return null;
    }

    private Device? CurrentOnlineEmulator()
        => _activeDevices.ResolveOnlineEmulator(_monitor.Current);

    private async Task RefreshFridaStateAsync(string serial)
    {
        try
        {
            IsFridaRunning = await _frida.IsRunningAsync(serial);
            FridaStatus = IsFridaRunning ? "frida-server is running." : "frida-server is not running.";
        }
        catch (Exception ex)
        {
            IsFridaRunning = false;
            FridaStatus = "Frida status unavailable.";
            _log.Warning("Frida status check failed: " + ex.Message);
        }
    }

    private void ResetDownloadProgress()
    {
        HasDownloadProgress = false;
        IsDownloadProgressIndeterminate = true;
        DownloadProgress = 0;
        DownloadProgressText = "";
    }

    private void ReportDownloadProgress((long received, long? total) update)
    {
        HasDownloadProgress = true;
        if (update.total is > 0)
        {
            IsDownloadProgressIndeterminate = false;
            DownloadProgress = Math.Clamp(update.received * 100.0 / update.total.Value, 0, 100);
            DownloadProgressText = $"{FormatBytes(update.received)} / {FormatBytes(update.total.Value)} ({DownloadProgress:0}%)";
        }
        else
        {
            IsDownloadProgressIndeterminate = true;
            DownloadProgressText = $"{FormatBytes(update.received)} downloaded";
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{value:0.0} {units[unit]}";
    }

    [RelayCommand]
    private Task UnRootAsync() => RunExclusiveAsync(async (_, ct) =>
    {
        if (SelectedAvd is null) { _log.Warning("Pick an AVD first."); return; }
        var avd = SelectedAvd.Name;
        var removed = await _root.UnrootAsync(avd, ct);
        if (removed)
        {
            _log.Success($"'{avd}' starts without root from now on.");
            _toast.Show("Un-rooted", $"'{avd}' starts without root from now on.");
        }

        // Earlier versions patched the system image itself.
        if (_root.PatchedSystemImage(avd) is not { } image)
        {
            if (!removed) _log.Warning($"'{avd}' has no patched ramdisk, so there's nothing to undo.");
            return;
        }
        if (image.Backup is null)
        {
            _log.Warning($"The system image of '{avd}' has Magisk in it and no stock copy next to it. Reinstall the image on the Install page to get the original back.");
            return;
        }
        var ok = Views.ConfirmDialog.Show(
            owner: null,
            header: $"Un-root the system image for '{avd}'?",
            body: "Magisk is in the system image itself. This puts back the copy that was saved before the patch. Every AVD that uses this image loses root; cold boot them after.",
            detail: $"Ramdisk: {image.Ramdisk}\nBackup:  {image.Backup}",
            confirmButtonText: "Restore stock ramdisk");
        if (!ok) return;
        _root.RestoreSystemImage(image.Ramdisk, image.Backup);
        _log.Success("Restored the stock ramdisk. Cold boot the AVDs that use this image.");
    });
}
