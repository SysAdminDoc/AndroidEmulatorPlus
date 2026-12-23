using System.Collections.ObjectModel;
using AndroidEmulatorPlus.Models;
using AndroidEmulatorPlus.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AndroidEmulatorPlus.ViewModels;

public sealed partial class MigrateViewModel : ObservableObject
{
    private readonly AdbService _adb;
    private readonly MigrationService _mig;
    private readonly MigrationRunner _runner;
    private readonly DeviceMonitor _monitor;
    private readonly ActiveDeviceContext _activeDevices;
    private readonly LogService _log;
    private readonly CacheDiagnosticsService _cache;
    private readonly ToastService _toast;

    public ObservableCollection<AndroidApp> Packages { get; } = new();
    [ObservableProperty] private string _filter = "";
    [ObservableProperty] private bool _doApk = true;
    [ObservableProperty] private bool _doInternal = true;
    [ObservableProperty] private bool _doExternal = true;
    [ObservableProperty] private bool _doObb;
    [ObservableProperty] private bool _forceStopOnPhone;
    /// <summary>C-05: override the allowBackup=false skip and migrate data anyway.</summary>
    [ObservableProperty] private bool _forceDataForNoBackup;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _stepText = "";
    [ObservableProperty] private double _progressFraction;
    [ObservableProperty] private string _phoneStatus = "no phone";
    [ObservableProperty] private string _emuStatus = "no emulator";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string _cacheSummary = "—";
    [ObservableProperty] private bool _hasCache;
    [ObservableProperty] private string _pairHost = "";
    [ObservableProperty] private string _pairCode = "";
    [ObservableProperty] private string _connectHost = "";
    [ObservableProperty] private string _pairStatus = "";
    [ObservableProperty] private bool _hasFailedReceipt;
    [ObservableProperty] private string _failedReceiptText = "";
    [ObservableProperty] private string _dryRunText = "";
    [ObservableProperty] private bool _hasDryRunResult;
    [ObservableProperty] private bool _dryRunBlocked;
    [ObservableProperty] private string _validateText = "";
    [ObservableProperty] private bool _hasValidateResult;
    [ObservableProperty] private string _pairingDoctorText = "";
    [ObservableProperty] private bool _hasPairingDoctor;

    private CancellationTokenSource? _cts;
    private readonly AppLifetime _lifetime;
    private CancellationTokenSource? _refreshCts;
    private int _refreshGeneration;
    private bool _refreshOwed;
    /// <summary>The phone the list came from, and what the user set for each of its packages.</summary>
    private string? _listedPhone;
    private Dictionary<string, AndroidApp> _known = [];

    public MigrateViewModel(AdbService adb, MigrationService mig, DeviceMonitor monitor, ActiveDeviceContext activeDevices, LogService log, CacheDiagnosticsService cache, ToastService toast, AppLifetime lifetime)
    {
        _lifetime = lifetime;
        _adb = adb;
        _mig = mig;
        _runner = new MigrationRunner(mig, log);
        _monitor = monitor;
        _activeDevices = activeDevices;
        _log = log;
        _cache = cache;
        _toast = toast;
        _activeDevices.PhoneChanged += () => _lifetime.Track(RefreshAsync());
        _activeDevices.EmulatorChanged += () => _lifetime.Track(RefreshAsync());
        // C-11: re-measure when other tabs (Apps Export/Import) touch the cache.
        _cache.Changed += () =>
        {
            if (System.Windows.Application.Current?.Dispatcher is { } d)
                _ = d.BeginInvoke(RefreshCache);
            else RefreshCache();
        };
        RefreshCache();
        ShowUnfinished(_mig.ReadLatestReceipt());
    }

    /// <summary>Runs one operation at a time, busy and cancelable from before its first await.</summary>
    private async Task RunExclusiveAsync(string step, Func<CancellationToken, Task> work)
    {
        if (IsBusy) return;
        IsBusy = true;
        StepText = step;
        using var cts = _cts = _lifetime.Link();
        try
        {
            await work(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            _log.Info("Canceled.");
        }
        finally
        {
            _cts = null;
            IsBusy = false;
            StepText = "";
            ProgressFraction = 0;
            if (_refreshOwed && !_lifetime.Stopping.IsCancellationRequested) _lifetime.Track(RefreshAsync());
        }
    }

    /// <summary>Offers "Retry failed" for whatever the last migration left undone, also after a restart.</summary>
    private void ShowUnfinished(MigrationReceipt? receipt)
    {
        var count = receipt is null ? 0 : MigrationRunner.Unfinished(receipt).Count;
        HasFailedReceipt = count > 0;
        FailedReceiptText = count > 0
            ? $"{count} package(s) in the last migration aren't fully copied. 'Retry failed' copies only the parts that are missing."
            : "";
    }

    private string ExplainMigrationSelection(Device? phone, Device? emulator)
    {
        var messages = new List<string>();
        if (phone is null) messages.Add(_activeDevices.ExplainPhoneSelection(_monitor.Current));
        if (emulator is null) messages.Add(_activeDevices.ExplainEmulatorSelection(_monitor.Current));
        return string.Join(" ", messages);
    }

    [RelayCommand]
    private void RefreshCache()
    {
        var u = _cache.Measure();
        if (u.Total <= 0)
        {
            HasCache = false;
            CacheSummary = "Cache is empty.";
            return;
        }
        HasCache = true;
        var parts = new List<string>();
        if (u.TransferBytes > 0) parts.Add($"migration {u.Human(u.TransferBytes)}");
        if (u.BundleBytes > 0) parts.Add($"bundles {u.Human(u.BundleBytes)}");
        if (u.RootBytes > 0) parts.Add($"root {u.Human(u.RootBytes)}");
        CacheSummary = $"Cache total {u.Human(u.Total)}  ·  " + string.Join(" · ", parts);
    }

    [RelayCommand]
    private void ClearTransferCache()
    {
        _cache.ClearTransfer();
        RefreshCache();
    }

    [RelayCommand]
    private void ClearRootCache()
    {
        _cache.ClearRootCache();
        RefreshCache();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsBusy)
        {
            _log.Detail("The Migrate page is refreshed once the running transfer ends.");
            _refreshOwed = true;
            return;
        }
        _refreshOwed = false;

        var generation = Interlocked.Increment(ref _refreshGeneration);
        try { _refreshCts?.Cancel(); } catch { }
        _refreshCts?.Dispose();
        _refreshCts = _lifetime.Link();
        var ct = _refreshCts.Token;

        var phone = _activeDevices.ResolveOnlinePhone(_monitor.Current);
        var emu = _activeDevices.ResolveOnlineEmulator(_monitor.Current);
        // Packages checked on one phone must never be copied from another.
        if (phone?.Serial != _listedPhone) ShowPackages(phone, []);

        try
        {
            if (phone is null) PhoneStatus = _activeDevices.ExplainPhoneSelection(_monitor.Current);
            else
            {
                var rooted = await _adb.IsRootedAsync(phone.Serial, ct);
                if (generation != _refreshGeneration) return;
                PhoneStatus = $"{phone.Display}{(rooted ? "  rooted" : "  not rooted - data copy unavailable")}";
            }

            if (emu is null) EmuStatus = _activeDevices.ExplainEmulatorSelection(_monitor.Current);
            else
            {
                var rooted = await _adb.IsRootedAsync(emu.Serial, ct);
                if (generation != _refreshGeneration) return;
                EmuStatus = $"{emu.Serial}{(rooted ? "  rooted" : "  not rooted - data restore unavailable")}";
            }

            if (phone is null) return;
            var list = await _adb.ListPackagesAsync(phone.Serial, ct: ct);
            if (generation != _refreshGeneration) return;

            ShowPackages(phone, list);

            // C-05: probe each package's allowBackup flag in the background.
            // Sequential because `pm dump` is comparatively cheap and a thousand
            // parallel adb shells flood the bridge. The generation guard prevents
            // stale probes from mutating rows after a newer refresh.
            var snapshot = Packages.ToList();
            _lifetime.Track(Task.Run(() => ProbeAllowBackupAsync(phone.Serial, snapshot, generation, ct), ct));
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Lists a phone's packages. The ones it had before keep what the user set, also after it was away for a while.</summary>
    private void ShowPackages(Device? phone, IReadOnlyList<string> packages)
    {
        if (phone is not null && phone.Serial != _listedPhone)
        {
            _listedPhone = phone.Serial;
            _known = [];
        }
        Packages.Clear();
        foreach (var p in packages)
        {
            if (!_known.TryGetValue(p, out var app)) _known[p] = app = new AndroidApp { Package = p };
            Packages.Add(app);
        }
        NotifyPackageListStateChanged();
    }

    private async Task ProbeAllowBackupAsync(string serial, IReadOnlyList<AndroidApp> snapshot, int generation, CancellationToken ct)
    {
        try
        {
            foreach (var app in snapshot)
            {
                ct.ThrowIfCancellationRequested();
                var policy = await _mig.GetBackupPolicyAsync(serial, app.Package, ct);
                if (generation != _refreshGeneration) continue;

                if (System.Windows.Application.Current?.Dispatcher is { } d)
                {
                    _ = d.BeginInvoke(() =>
                    {
                        if (generation == _refreshGeneration)
                            app.BackupPolicy = policy;
                    });
                }
                else
                {
                    app.BackupPolicy = policy;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (generation == _refreshGeneration)
                _log.Warning("allowBackup probe failed: " + ex.Message);
        }
    }

    public IEnumerable<AndroidApp> FilteredPackages => string.IsNullOrWhiteSpace(Filter)
        ? Packages
        : Packages.Where(p => p.Package.Contains(Filter, StringComparison.OrdinalIgnoreCase));

    public bool HasPackages => Packages.Count > 0;
    public bool HasFilteredPackages => FilteredPackages.Any();
    public bool IsPackageFilterEmpty => HasPackages && !HasFilteredPackages;

    private void NotifyPackageListStateChanged()
    {
        OnPropertyChanged(nameof(FilteredPackages));
        OnPropertyChanged(nameof(HasPackages));
        OnPropertyChanged(nameof(HasFilteredPackages));
        OnPropertyChanged(nameof(IsPackageFilterEmpty));
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var p in FilteredPackages) p.IsSelected = true;
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var p in Packages) p.IsSelected = false;
    }

    [RelayCommand]
    private Task ValidateRestoredAsync() => RunExclusiveAsync("Validating restored packages...", async ct =>
    {
        var receipt = _mig.ReadLatestReceipt();
        if (receipt is null)
        {
            _log.Warning("No migration receipt found. Run a migration first.");
            return;
        }
        // The run went to this emulator, which may not be the one selected now.
        if (!await IsReceiptTargetOnlineAsync(receipt, ct)) return;

        var packages = receipt.Packages.Where(p => p.Success).Select(p => p.Package).ToList();
        if (packages.Count == 0) { _log.Info("No successful packages in last receipt to validate."); return; }

        try
        {
            var results = await _mig.ValidateRestoredPackagesAsync(receipt.TargetSerial, packages, ct);
            try
            {
                MigrationService.AddValidation(receipt, results);
                _mig.WriteReceipt(receipt);
            }
            catch (Exception ex)
            {
                _log.Warning("Validation completed but receipt update failed: " + ex.Message);
            }
            var okCount = results.Count(r => r.IsInstalled && r.LaunchedOk);
            var failCount = results.Count - okCount;
            HasValidateResult = true;
            ValidateText = $"Validated {results.Count}: {okCount} ok, {failCount} issues." +
                string.Join("", results.Where(r => !r.LaunchedOk)
                    .Take(5).Select(r => $"\n  {r.Package}: {(r.IsInstalled ? "didn't open or crashed" : "not installed")}"));
            _log.Success($"Post-restore validation: {okCount}/{results.Count} ok");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ValidateText = "Validation failed: " + ex.Message;
            HasValidateResult = true;
        }
    });

    [RelayCommand]
    private Task DryRunAsync() => RunExclusiveAsync("Running dry-run preflight...", async ct =>
    {
        var phone = _activeDevices.ResolveOnlinePhone(_monitor.Current);
        var emu = _activeDevices.ResolveOnlineEmulator(_monitor.Current);
        if (phone is null || emu is null) { _log.Warning(ExplainMigrationSelection(phone, emu)); return; }
        var items = SelectedItems();
        if (items.Count == 0) { _log.Warning("Select at least one package and something to copy."); return; }

        try
        {
            var result = await _mig.DryRunAsync(phone.Serial, emu.Serial, items, ForceDataForNoBackup, ct);
            HasDryRunResult = true;
            DryRunBlocked = !result.CanProceed;
            DryRunText = result.Summary;
            _log.Info("Dry-run: " + result.Summary);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            DryRunText = "Dry-run failed: " + ex.Message;
            HasDryRunResult = true;
            DryRunBlocked = false;
        }
    });

    [RelayCommand]
    private Task MigrateAsync() => RunExclusiveAsync("Starting...", async ct =>
    {
        var phone = _activeDevices.ResolveOnlinePhone(_monitor.Current);
        var emu = _activeDevices.ResolveOnlineEmulator(_monitor.Current);
        if (phone is null || emu is null) { _log.Warning(ExplainMigrationSelection(phone, emu)); return; }

        var items = SelectedItems();
        if (items.Count == 0) { _log.Warning("Select at least one package and something to copy."); return; }

        var avd = await _adb.AvdNameForSerialAsync(emu.Serial, ct);
        await RunMigrationAsync(new MigrationPlan(phone.Serial, emu.Serial, items)
        {
            TargetAvd = avd,
            CopyNoBackupData = ForceDataForNoBackup,
        }, ct);
    });

    /// <summary>The checked apps with the parts that are on both for the run and for that app.</summary>
    private List<MigrationItem> SelectedItems()
        => Packages.Where(p => p.IsSelected)
            .Select(p => new MigrationItem(p.Package, new[]
            {
                (Leg: "apk", On: DoApk && p.MigrateApk),
                (Leg: "internal", On: DoInternal && p.MigrateInternal),
                (Leg: "external", On: DoExternal && p.MigrateExternal),
                (Leg: "obb", On: DoObb && p.MigrateObb),
            }.Where(l => l.On).Select(l => l.Leg).ToList()))
            .Where(i => i.Legs.Count > 0)
            .ToList();

    [RelayCommand]
    private Task RetryFailedAsync() => RunExclusiveAsync("Starting...", async ct =>
    {
        var receipt = _mig.ReadLatestReceipt();
        var items = receipt is null ? [] : MigrationRunner.Unfinished(receipt);
        if (receipt is null || items.Count == 0)
        {
            _log.Info("The last migration has nothing left to retry.");
            return;
        }

        // Retry between the same two devices, whatever is selected now.
        if (!_monitor.Current.Any(d => d.Serial == receipt.SourceSerial && d.IsOnline))
        {
            _log.Warning($"Connect {receipt.SourceSerial} to retry. The last migration came from that phone.");
            return;
        }
        if (!await IsReceiptTargetOnlineAsync(receipt, ct)) return;

        _log.Info($"Retrying {items.Count} package(s), unfinished parts only: " +
            string.Join(", ", items.Select(i => $"{i.Package} [{string.Join(",", i.Legs)}]")));
        await RunMigrationAsync(new MigrationPlan(receipt.SourceSerial, receipt.TargetSerial, items)
        {
            CopyNoBackupData = ForceDataForNoBackup,
            Prior = receipt,
        }, ct);
    });

    /// <summary>Serials like emulator-5554 get reused, so this also compares the AVD's name.</summary>
    private async Task<bool> IsReceiptTargetOnlineAsync(MigrationReceipt receipt, CancellationToken ct)
    {
        var name = receipt.TargetAvd is { } known ? $"{known} ({receipt.TargetSerial})" : receipt.TargetSerial;
        if (!_monitor.Current.Any(d => d.Serial == receipt.TargetSerial && d.IsOnline))
        {
            _log.Warning($"Start {name} first. The last migration went to that emulator.");
            return false;
        }
        var avd = await _adb.AvdNameForSerialAsync(receipt.TargetSerial, ct);
        if (receipt.TargetAvd is null || avd == receipt.TargetAvd) return true;
        _log.Warning(avd is null
            ? $"Couldn't read which AVD is running on {receipt.TargetSerial}, and the last migration went to {name}. Nothing was copied. Try again once it has started."
            : $"The last migration went to {name}, but {avd} is running there now.");
        return false;
    }

    private async Task RunMigrationAsync(MigrationPlan plan, CancellationToken ct)
    {
        _refreshCts?.Cancel();
        _mig.ForceStopOnPhone = ForceStopOnPhone;
        try
        {
            var receipt = await _runner.RunAsync(plan, (index, package) =>
            {
                StepText = $"{index + 1}/{plan.Items.Count}  {package}";
                ProgressFraction = (double)(index + 1) / plan.Items.Count;
            }, TryWriteReceipt, ct);

            ShowUnfinished(receipt);
            Summary = $"{receipt.SuccessCount} ok, {receipt.FailCount} not finished, {receipt.TotalBytes / 1024 / 1024} MB" +
                (receipt.Cancelled ? "  (canceled)" : "");
            var title = receipt.Status switch
            {
                "cancelled" => "Migration canceled",
                "stopped" => "Migration stopped",
                _ => "Migration finished",
            };
            var text = $"{title}. {Summary}. Receipt: {_mig.ReceiptPath(receipt)}";
            if (receipt.Cancelled || HasFailedReceipt) _log.Warning(text);
            else _log.Success(text);
            _toast.Show(title, Summary);
        }
        catch (Exception ex)
        {
            _log.Error("Migration failed: " + ex.Message);
        }
        finally
        {
            RefreshCache();
        }
    }

    private void TryWriteReceipt(MigrationReceipt receipt)
    {
        try { _mig.WriteReceipt(receipt); }
        catch (Exception ex) { _log.Warning("Failed to write migration receipt: " + ex.Message); }
    }

    [RelayCommand]
    private void Cancel()
    {
        try { _cts?.Cancel(); } catch { }
    }

    /// <summary>
    /// B-06: Pair with an Android 11+ phone over Wi-Fi. The user supplies the
    /// pairing host:port + 6-digit code from "Wireless debugging → Pair using
    /// pairing code"; if successful, they then enter the connect host:port (the
    /// other line on the same Wireless debugging screen).
    /// </summary>
    [RelayCommand]
    private async Task PairAsync()
    {
        var host = (PairHost ?? "").Trim();
        var code = (PairCode ?? "").Trim();
        if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(code))
        {
            PairStatus = "Both host:port and the 6-digit code are required.";
            return;
        }
        PairStatus = "Pairing…";
        var r = await _adb.PairAsync(host, code);
        if (r.Success && r.Combined.Contains("Successfully", StringComparison.OrdinalIgnoreCase))
        {
            PairStatus = "Paired. Enter the connect host:port below.";
            _log.Success($"Paired with {host}.");
        }
        else
        {
            PairStatus = "Pair failed - " + r.Combined.Trim();
            _log.Error("adb pair: " + r.Combined.Trim());
        }
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        var host = (ConnectHost ?? "").Trim();
        if (string.IsNullOrEmpty(host)) { PairStatus = "Enter the connect host:port."; return; }
        PairStatus = "Connecting…";
        var r = await _adb.ConnectAsync(host);
        if (r.Combined.Contains("connected", StringComparison.OrdinalIgnoreCase)
            && !r.Combined.Contains("cannot", StringComparison.OrdinalIgnoreCase))
        {
            PairStatus = "Connected. " + r.StdOut.Trim();
            _log.Success($"adb connect {host}: " + r.StdOut.Trim());
        }
        else
        {
            PairStatus = "Connect failed - " + r.Combined.Trim();
            _log.Error("adb connect: " + r.Combined.Trim());
        }
    }

    [RelayCommand]
    private async Task RunPairingDoctorAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        StepText = "Running pairing diagnostics...";
        try
        {
            var lines = new List<string>();
            var ptVer = await _adb.PlatformToolsVersionAsync();
            lines.Add($"platform-tools: {ptVer ?? "not found"}");

            if (ptVer is not null)
            {
                var parts = ptVer.Split('.');
                if (parts.Length >= 1 && int.TryParse(parts[0], out var major))
                {
                    lines.Add(major >= 34
                        ? "ADB Wi-Fi 2.0: supported (platform-tools 34+)"
                        : "ADB Wi-Fi 2.0: requires platform-tools 34+, update recommended");
                }
            }

            try
            {
                var mdns = await _adb.RawAsync(new[] { "mdns", "check" });
                lines.Add(mdns.Success
                    ? $"mDNS: {mdns.StdOut.Trim()}"
                    : $"mDNS: unavailable ({mdns.Combined.Trim()})");
            }
            catch
            {
                lines.Add("mDNS: check failed (older ADB version)");
            }

            try
            {
                var services = await _adb.RawAsync(new[] { "mdns", "services" });
                var svcLines = services.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Where(l => l.Contains("_adb-tls", StringComparison.OrdinalIgnoreCase))
                    .Take(5)
                    .ToList();
                if (svcLines.Count > 0)
                {
                    lines.Add($"TLS services discovered: {svcLines.Count}");
                    foreach (var sl in svcLines) lines.Add($"  {sl.Trim()}");
                }
                else
                {
                    lines.Add("TLS services: none discovered (phone may not be advertising)");
                }
            }
            catch
            {
                lines.Add("TLS service discovery: not available");
            }

            lines.Add("");
            lines.Add("Guidance:");
            lines.Add("1. On phone: Settings → Developer options → Wireless debugging → ON");
            lines.Add("2. Tap 'Pair device with pairing code' and enter host:port + code above");
            lines.Add("3. After pairing, copy the Connect host:port from the Wireless debugging screen");
            lines.Add("4. If pairing fails, try 'adb kill-server' via the button below");

            PairingDoctorText = string.Join("\n", lines);
            HasPairingDoctor = true;
        }
        catch (Exception ex)
        {
            PairingDoctorText = "Diagnostics failed: " + ex.Message;
            HasPairingDoctor = true;
        }
        finally
        {
            IsBusy = false;
            StepText = "";
            if (_refreshOwed && !_lifetime.Stopping.IsCancellationRequested) _lifetime.Track(RefreshAsync());
        }
    }

    [RelayCommand]
    private async Task RestartAdbServerAsync()
    {
        _log.Info("Restarting ADB server...");
        await _adb.KillServerAsync();
        _log.Success("ADB server restarted.");
        PairStatus = "ADB server restarted. Try pairing again.";
    }

    partial void OnFilterChanged(string value) => NotifyPackageListStateChanged();
}
