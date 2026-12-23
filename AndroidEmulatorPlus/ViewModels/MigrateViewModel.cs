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
    private CancellationTokenSource? _refreshCts;
    private int _refreshGeneration;
    private DateTime _lastDeviceRefresh;

    public MigrateViewModel(AdbService adb, MigrationService mig, DeviceMonitor monitor, ActiveDeviceContext activeDevices, LogService log, CacheDiagnosticsService cache, ToastService toast)
    {
        _adb = adb;
        _mig = mig;
        _monitor = monitor;
        _activeDevices = activeDevices;
        _log = log;
        _cache = cache;
        _toast = toast;
        _monitor.Changed += devs =>
        {
            var now = DateTime.UtcNow;
            if ((now - _lastDeviceRefresh).TotalSeconds < 2) return;
            _lastDeviceRefresh = now;
            _ = RefreshAsync();
        };
        _activeDevices.Changed += () => _ = RefreshAsync();
        // C-11: re-measure when other tabs (Apps Export/Import) touch the cache.
        _cache.Changed += () =>
        {
            if (System.Windows.Application.Current?.Dispatcher is { } d)
                _ = d.BeginInvoke(RefreshCache);
            else RefreshCache();
        };
        RefreshCache();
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
            _log.Detail("Migration refresh skipped while a transfer is running.");
            return;
        }

        var generation = Interlocked.Increment(ref _refreshGeneration);
        try { _refreshCts?.Cancel(); } catch { }
        _refreshCts?.Dispose();
        _refreshCts = new CancellationTokenSource();
        var ct = _refreshCts.Token;

        var phone = _activeDevices.ResolveOnlinePhone(_monitor.Current);
        var emu = _activeDevices.ResolveOnlineEmulator(_monitor.Current);

        try
        {
            if (phone is null) PhoneStatus = "no phone connected";
            else
            {
                var rooted = await _adb.IsRootedAsync(phone.Serial, ct);
                if (generation != _refreshGeneration) return;
                PhoneStatus = $"{phone.Display}{(rooted ? "  rooted" : "  not rooted - data copy unavailable")}";
            }

            if (emu is null) EmuStatus = "no emulator running";
            else
            {
                var rooted = await _adb.IsRootedAsync(emu.Serial, ct);
                if (generation != _refreshGeneration) return;
                EmuStatus = $"{emu.Serial}{(rooted ? "  rooted" : "  not rooted - data restore unavailable")}";
            }

            if (phone is null)
            {
                Packages.Clear();
                NotifyPackageListStateChanged();
                return;
            }
            var list = await _adb.ListPackagesAsync(phone.Serial, ct: ct);
            if (generation != _refreshGeneration) return;

            Packages.Clear();
            foreach (var p in list)
                Packages.Add(new AndroidApp { Package = p, IsSelected = true });
            NotifyPackageListStateChanged();

            // C-05: probe each package's allowBackup flag in the background.
            // Sequential because `pm dump` is comparatively cheap and a thousand
            // parallel adb shells flood the bridge. The generation guard prevents
            // stale probes from mutating rows after a newer refresh.
            var snapshot = Packages.ToList();
            _ = Task.Run(() => ProbeAllowBackupAsync(phone.Serial, snapshot, generation, ct), ct);
        }
        catch (OperationCanceledException) { }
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
                            app.AllowBackup = policy == BackupPolicyStatus.Allowed;
                    });
                }
                else
                {
                    app.AllowBackup = policy == BackupPolicyStatus.Allowed;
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
        foreach (var p in Packages) p.IsSelected = true;
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var p in Packages) p.IsSelected = false;
    }

    [RelayCommand]
    private async Task ValidateRestoredAsync()
    {
        if (IsBusy) return;
        var receipt = MigrationService.ReadLatestReceipt();
        if (receipt is null)
        {
            _log.Warning("No migration receipt found. Run a migration first.");
            return;
        }
        var emu = _activeDevices.ResolveOnlineEmulator(_monitor.Current);
        if (emu is null) { _log.Warning(_activeDevices.ExplainEmulatorSelection(_monitor.Current)); return; }

        var packages = receipt.Packages.Where(p => p.Success).Select(p => p.Package).ToList();
        if (packages.Count == 0) { _log.Info("No successful packages in last receipt to validate."); return; }

        IsBusy = true;
        StepText = "Validating restored packages...";
        _cts = new CancellationTokenSource();
        try
        {
            var results = await _mig.ValidateRestoredPackagesAsync(emu.Serial, packages, _cts.Token);
            try
            {
                _mig.UpdateReceiptValidation(receipt, results);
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
                    .Take(5).Select(r => $"\n  {r.Package}: {(r.IsInstalled ? "launch failed" : "not installed")}"));
            _log.Success($"Post-restore validation: {okCount}/{results.Count} ok");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ValidateText = "Validation failed: " + ex.Message;
            HasValidateResult = true;
        }
        finally
        {
            IsBusy = false;
            StepText = "";
            _cts?.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private async Task DryRunAsync()
    {
        if (IsBusy) return;
        var phone = _activeDevices.ResolveOnlinePhone(_monitor.Current);
        var emu = _activeDevices.ResolveOnlineEmulator(_monitor.Current);
        if (phone is null || emu is null) { _log.Warning(ExplainMigrationSelection(phone, emu)); return; }
        var sel = Packages.Where(p => p.IsSelected).Select(p => p.Package).ToList();
        if (sel.Count == 0) { _log.Warning("Select at least one package."); return; }

        IsBusy = true;
        StepText = "Running dry-run preflight...";
        _cts = new CancellationTokenSource();
        try
        {
            var result = await _mig.DryRunAsync(phone.Serial, emu.Serial, sel,
                DoApk, DoInternal, DoExternal, DoObb, ForceDataForNoBackup, _cts.Token);
            HasDryRunResult = true;
            DryRunBlocked = !result.CanProceed;
            DryRunText = result.Summary;
            _log.Info("Dry-run: " + result.Summary);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DryRunText = "Dry-run failed: " + ex.Message;
            HasDryRunResult = true;
            DryRunBlocked = false;
        }
        finally
        {
            IsBusy = false;
            StepText = "";
            _cts?.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private async Task MigrateAsync()
    {
        if (IsBusy) return;
        var phone = _activeDevices.ResolveOnlinePhone(_monitor.Current);
        var emu = _activeDevices.ResolveOnlineEmulator(_monitor.Current);
        if (phone is null || emu is null) { _log.Warning(ExplainMigrationSelection(phone, emu)); return; }

        var sel = Packages.Where(p => p.IsSelected).ToList();
        if (sel.Count == 0) { _log.Warning("Select at least one package."); return; }

        await RunMigrationAsync(phone.Serial, emu.Serial, sel);
    }

    [RelayCommand]
    private async Task RetryFailedAsync()
    {
        if (IsBusy) return;
        var receipt = MigrationService.ReadLatestReceipt();
        if (receipt is null || receipt.FailedPackages.Count == 0)
        {
            _log.Info("No failed packages to retry.");
            return;
        }

        var phone = _activeDevices.ResolveOnlinePhone(_monitor.Current);
        var emu = _activeDevices.ResolveOnlineEmulator(_monitor.Current);
        if (phone is null || emu is null) { _log.Warning(ExplainMigrationSelection(phone, emu)); return; }

        var retryLegs = receipt.Packages
            .Where(p => !p.Success)
            .ToDictionary(
                p => p.Package,
                p => p.Legs
                    .Where(l => !l.Success && !string.Equals(l.Status, "skipped", StringComparison.OrdinalIgnoreCase))
                    .Select(l => l.Leg)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase),
                StringComparer.Ordinal);
        retryLegs = retryLegs
            .Where(pair => pair.Value.Count > 0)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (retryLegs.Count == 0)
        {
            _log.Info("The last receipt has no retryable failed legs.");
            return;
        }

        var failedSet = new HashSet<string>(retryLegs.Keys, StringComparer.Ordinal);
        var toRetry = Packages.Where(p => failedSet.Contains(p.Package)).ToList();
        if (toRetry.Count == 0)
        {
            _log.Warning("Failed packages from last receipt not found in current package list.");
            return;
        }

        var prior = receipt.SourceSerial == phone.Serial && receipt.TargetSerial == emu.Serial
            ? receipt
            : null;
        _log.Info($"Retrying {toRetry.Count} package(s), failed legs only: " +
            string.Join(", ", retryLegs.Select(p => $"{p.Key} [{string.Join(",", p.Value)}]")));
        await RunMigrationAsync(phone.Serial, emu.Serial, toRetry, retryLegs, prior);
    }

    private async Task RunMigrationAsync(
        string phoneSerial,
        string emuSerial,
        IReadOnlyList<AndroidApp> sel,
        IReadOnlyDictionary<string, HashSet<string>>? retryLegs = null,
        MigrationReceipt? priorReceipt = null)
    {
        IsBusy = true;
        _refreshCts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _mig.ForceStopOnPhone = ForceStopOnPhone;
        var packageReceipts = priorReceipt is null
            ? new List<MigrationPackageReceipt>()
            : priorReceipt.Packages.Select(CloneReceipt).ToList();
        var scopes = priorReceipt?.Scopes.ToList() ?? BuildScopes();
        var receiptId = string.IsNullOrWhiteSpace(priorReceipt?.ReceiptId)
            ? MigrationService.NewReceiptId()
            : priorReceipt.ReceiptId;
        bool cancelled = false;
        MigrationReceipt? finalReceipt = null;

        TryWriteReceipt(MigrationService.BuildReceipt(
            phoneSerial, emuSerial, scopes, packageReceipts, cancelled,
            status: "in_progress", receiptId: receiptId));
        try
        {
            int idx = 0;
            foreach (var p in sel)
            {
                if (ct.IsCancellationRequested) { cancelled = true; break; }
                idx++;
                StepText = $"{idx}/{sel.Count}  {p.Package}";
                ProgressFraction = (double)idx / sel.Count;

                var existing = packageReceipts.FirstOrDefault(x => x.Package == p.Package);
                var legs = existing?.Legs.ToList() ?? [];
                bool pkgOk = true;
                var metadata = await _mig.GetPackageMetadataAsync(phoneSerial, p.Package, ct);
                var requestedRetryLegs = retryLegs is not null && retryLegs.TryGetValue(p.Package, out var retrySet)
                    ? retrySet
                    : null;
                bool ShouldRun(string leg, bool selected) => requestedRetryLegs is not null
                    ? requestedRetryLegs.Contains(leg)
                    : selected;

                if (ShouldRun("apk", DoApk && p.MigrateApk))
                {
                    var r = await _mig.TransferApkAsync(phoneSerial, emuSerial, p.Package, ct);
                    UpsertLeg(legs, CreateLeg(phoneSerial, emuSerial, p.Package, "apk", r));
                    if (r.Success) _log.Info($"APK ok {p.Package} ({r.Detail})");
                    else { _log.Warning($"APK fail {p.Package}: {r.Detail}"); pkgOk = false; }
                }

                if (pkgOk && ShouldRun("internal", DoInternal && p.MigrateInternal))
                {
                    var policy = metadata.BackupPolicy;
                    if (policy != BackupPolicyStatus.Allowed && !ForceDataForNoBackup)
                    {
                        var detail = policy == BackupPolicyStatus.Unknown
                            ? "skipped: allowBackup unknown (probe failed)"
                            : "skipped: allowBackup=false";
                        _log.Warning($"data skip {p.Package}: {detail} (toggle 'Force-migrate no-backup apps' to override)");
                        UpsertLeg(legs, new MigrationLegReceipt
                        {
                            Leg = "internal",
                            Success = true,
                            Status = "skipped",
                            Detail = detail,
                        });
                    }
                    else
                    {
                        var r = await _mig.TransferInternalDataAsync(phoneSerial, emuSerial, p.Package, ct);
                        UpsertLeg(legs, CreateLeg(phoneSerial, emuSerial, p.Package, "internal", r));
                        if (r.Success) _log.Info($"data ok {p.Package} ({r.SizeBytes / 1024 / 1024} MB, {r.Detail})");
                        else { _log.Warning($"data fail {p.Package}: {r.Detail}"); pkgOk = false; }
                    }
                }

                if (ShouldRun("external", DoExternal && p.MigrateExternal))
                {
                    var r = await _mig.TransferExternalDataAsync(phoneSerial, emuSerial, p.Package, ct);
                    UpsertLeg(legs, CreateLeg(phoneSerial, emuSerial, p.Package, "external", r));
                    if (r.Success && r.SizeBytes > 0) _log.Info($"ext ok {p.Package} ({r.SizeBytes / 1024 / 1024} MB)");
                    if (!r.Success) { _log.Warning($"ext fail {p.Package}: {r.Detail}"); pkgOk = false; }
                }
                if (ShouldRun("obb", DoObb && p.MigrateObb))
                {
                    var r = await _mig.TransferObbAsync(phoneSerial, emuSerial, p.Package, ct);
                    UpsertLeg(legs, CreateLeg(phoneSerial, emuSerial, p.Package, "obb", r));
                    if (r.Success && r.SizeBytes > 0) _log.Info($"obb ok {p.Package} ({r.SizeBytes / 1024 / 1024} MB)");
                    if (!r.Success) { _log.Warning($"obb fail {p.Package}: {r.Detail}"); pkgOk = false; }
                }

                var packageReceipt = new MigrationPackageReceipt
                {
                    Package = p.Package,
                    VersionName = metadata.VersionName ?? existing?.VersionName,
                    VersionCode = metadata.VersionCode ?? existing?.VersionCode,
                    SignerSha256 = metadata.SignerSha256 ?? existing?.SignerSha256,
                    BackupPolicy = metadata.BackupPolicy.ToString().ToLowerInvariant(),
                    MetadataError = metadata.Error ?? existing?.MetadataError,
                    Success = pkgOk && legs.All(l => l.Success),
                    Legs = legs,
                };
                var existingIndex = packageReceipts.FindIndex(x => x.Package == p.Package);
                if (existingIndex >= 0) packageReceipts[existingIndex] = packageReceipt;
                else packageReceipts.Add(packageReceipt);

                TryWriteReceipt(MigrationService.BuildReceipt(
                    phoneSerial, emuSerial, scopes, packageReceipts, cancelled,
                    status: "in_progress", receiptId: receiptId));
            }

            cancelled = cancelled || ct.IsCancellationRequested;
            finalReceipt = MigrationService.BuildReceipt(
                phoneSerial, emuSerial, scopes, packageReceipts, cancelled,
                status: cancelled ? "cancelled" : "completed", receiptId: receiptId);
            TryWriteReceipt(finalReceipt);
            Summary = $"{finalReceipt.SuccessCount} ok, {finalReceipt.FailCount} fail, {finalReceipt.TotalBytes / 1024 / 1024} MB" +
                (cancelled ? "  (cancelled)" : "");
            _log.Success("Migration " + (cancelled ? "cancelled. " : "finished. ") + Summary);
            _toast.Show(cancelled ? "Migration cancelled" : "Migration complete", Summary);

            HasFailedReceipt = finalReceipt.FailCount > 0;
            FailedReceiptText = HasFailedReceipt
                ? $"{finalReceipt.FailCount} package(s) have failed legs. Use 'Retry failed' to re-run only those legs."
                : "";
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            finalReceipt = MigrationService.BuildReceipt(
                phoneSerial, emuSerial, scopes, packageReceipts, cancelled,
                status: "cancelled", receiptId: receiptId);
            TryWriteReceipt(finalReceipt);
            _log.Warning("Migration cancelled by user.");
        }
        catch (Exception ex)
        {
            finalReceipt = MigrationService.BuildReceipt(
                phoneSerial, emuSerial, scopes, packageReceipts, cancelled,
                status: "failed", receiptId: receiptId);
            TryWriteReceipt(finalReceipt);
            _log.Error("Migration failed: " + ex.Message);
        }
        finally
        {
            IsBusy = false;
            StepText = "";
            ProgressFraction = 0;
            RefreshCache();
            _cts?.Dispose();
            _cts = null;
        }
    }

    private List<string> BuildScopes()
    {
        var scopes = new List<string>();
        if (DoApk) scopes.Add("apk");
        if (DoInternal) scopes.Add("internal");
        if (DoExternal) scopes.Add("external");
        if (DoObb) scopes.Add("obb");
        return scopes;
    }

    private void TryWriteReceipt(MigrationReceipt receipt)
    {
        try { _mig.WriteReceipt(receipt); }
        catch (Exception ex) { _log.Warning("Failed to write migration receipt: " + ex.Message); }
    }

    private static MigrationPackageReceipt CloneReceipt(MigrationPackageReceipt source)
        => new()
        {
            Package = source.Package,
            VersionName = source.VersionName,
            VersionCode = source.VersionCode,
            SignerSha256 = source.SignerSha256,
            BackupPolicy = source.BackupPolicy,
            MetadataError = source.MetadataError,
            Success = source.Success,
            Legs = source.Legs.Select(l => new MigrationLegReceipt
            {
                Leg = l.Leg,
                Success = l.Success,
                Status = l.Status,
                SizeBytes = l.SizeBytes,
                Detail = l.Detail,
                Sha256 = l.Sha256,
                Error = l.Error,
                RetryCommand = l.RetryCommand,
            }).ToList(),
        };

    private static void UpsertLeg(List<MigrationLegReceipt> legs, MigrationLegReceipt replacement)
    {
        var index = legs.FindIndex(l => string.Equals(l.Leg, replacement.Leg, StringComparison.OrdinalIgnoreCase));
        if (index >= 0) legs[index] = replacement;
        else legs.Add(replacement);
    }

    private static MigrationLegReceipt CreateLeg(
        string sourceSerial,
        string targetSerial,
        string package,
        string leg,
        TransferResult result)
        => new()
        {
            Leg = leg,
            Success = result.Success,
            Status = result.Success ? "success" : "failed",
            SizeBytes = result.SizeBytes,
            Detail = result.Detail,
            Sha256 = result.Sha256,
            Error = result.Success ? null : result.Detail,
            RetryCommand = result.Success ? null : MigrationService.BuildRetryCommand(sourceSerial, targetSerial, package, leg),
        };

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
