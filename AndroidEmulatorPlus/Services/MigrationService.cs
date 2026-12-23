using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AndroidEmulatorPlus.Helpers;

namespace AndroidEmulatorPlus.Services;

public enum BackupPolicyStatus
{
    Allowed,
    Disabled,
    Unknown,
}

public sealed record TransferResult(string Package, bool Success, long SizeBytes, string Detail, string? Sha256 = null);

public sealed record MigrationPackageMetadata(
    string Package,
    string? VersionName,
    long? VersionCode,
    string? SignerSha256,
    BackupPolicyStatus BackupPolicy,
    string? Error);

public sealed class MigrationLegReceipt
{
    [JsonPropertyName("leg")] public string Leg { get; init; } = "";
    [JsonPropertyName("success")] public bool Success { get; init; }
    [JsonPropertyName("status")] public string Status { get; init; } = "success";
    [JsonPropertyName("sizeBytes")] public long SizeBytes { get; init; }
    [JsonPropertyName("detail")] public string Detail { get; init; } = "";
    [JsonPropertyName("sha256")] public string? Sha256 { get; init; }
    [JsonPropertyName("error")] public string? Error { get; init; }
    [JsonPropertyName("retryCommand")] public string? RetryCommand { get; init; }
}

public sealed class MigrationPackageReceipt
{
    [JsonPropertyName("package")] public string Package { get; init; } = "";
    [JsonPropertyName("versionName")] public string? VersionName { get; init; }
    [JsonPropertyName("versionCode")] public long? VersionCode { get; init; }
    [JsonPropertyName("signerSha256")] public string? SignerSha256 { get; init; }
    [JsonPropertyName("backupPolicy")] public string BackupPolicy { get; init; } = "unknown";
    [JsonPropertyName("metadataError")] public string? MetadataError { get; init; }
    [JsonPropertyName("success")] public bool Success { get; init; }
    [JsonPropertyName("legs")] public List<MigrationLegReceipt> Legs { get; init; } = [];
}

public sealed class MigrationValidationReceipt
{
    [JsonPropertyName("package")] public string Package { get; init; } = "";
    [JsonPropertyName("installed")] public bool IsInstalled { get; init; }
    [JsonPropertyName("dataSizeBytes")] public long DataSizeBytes { get; init; }
    [JsonPropertyName("launched")] public bool LaunchedOk { get; init; }
    [JsonPropertyName("logcatErrors")] public string LogcatErrors { get; init; } = "";
}

public sealed class MigrationReceipt
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; } = 2;
    [JsonPropertyName("receiptId")] public string ReceiptId { get; set; } = "";
    [JsonPropertyName("timestamp")] public string Timestamp { get; init; } = "";
    [JsonPropertyName("sourceSerial")] public string SourceSerial { get; init; } = "";
    [JsonPropertyName("targetSerial")] public string TargetSerial { get; init; } = "";
    [JsonPropertyName("targetAvd")] public string? TargetAvd { get; init; }
    [JsonPropertyName("scopes")] public List<string> Scopes { get; init; } = [];
    [JsonPropertyName("packages")] public List<MigrationPackageReceipt> Packages { get; init; } = [];
    [JsonPropertyName("totalBytes")] public long TotalBytes { get; init; }
    [JsonPropertyName("successCount")] public int SuccessCount { get; init; }
    [JsonPropertyName("failCount")] public int FailCount { get; init; }
    [JsonPropertyName("cancelled")] public bool Cancelled { get; init; }
    [JsonPropertyName("status")] public string Status { get; set; } = "completed";
    [JsonPropertyName("validationTimestamp")] public string? ValidationTimestamp { get; set; }
    [JsonPropertyName("validation")] public List<MigrationValidationReceipt> Validation { get; set; } = [];

    [JsonIgnore]
    public IReadOnlyList<string> FailedPackages =>
        Packages.Where(p => !p.Success).Select(p => p.Package).ToList();
}

/// <summary>Port of the bash transfer pipeline: APK install-multiple + tar /data/data + optional ext storage.</summary>
public sealed class MigrationService
{
    private readonly AdbService _adb;
    private readonly LogService _log;

    public MigrationService(AdbService adb, LogService log)
    {
        _adb = adb;
        _log = log;
    }

    /// <summary>If true, also force-stop the package on the source phone before tarring (A-30).</summary>
    public bool ForceStopOnPhone { get; set; }

    /// <summary>
    /// C-05: Probe <c>pm dump &lt;pkg&gt;</c> for the ALLOW_BACKUP flag. An unreadable
    /// dump is deliberately <see cref="BackupPolicyStatus.Unknown"/> rather than
    /// an implicit allow; Android and OEM backup behavior is not uniform enough to
    /// treat a failed probe as permission.
    /// </summary>
    public async Task<BackupPolicyStatus> GetBackupPolicyAsync(string serial, string pkg, CancellationToken ct = default)
    {
        if (!AdbService.IsSafeAndroidPackageName(pkg)) return BackupPolicyStatus.Unknown;
        try
        {
            var r = await _adb.ShellAsync(serial, $"pm dump {Q(pkg)}", ct);
            if (!r.Success) return BackupPolicyStatus.Unknown;
            return ParseBackupPolicy(r.StdOut);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return BackupPolicyStatus.Unknown;
        }
    }

    /// <summary>Compatibility helper for callers that only need a safe yes/no answer.</summary>
    public async Task<bool> AllowsBackupAsync(string serial, string pkg, CancellationToken ct = default)
        => await GetBackupPolicyAsync(serial, pkg, ct) == BackupPolicyStatus.Allowed;

    /// <summary>Parses the stable flag forms emitted by AOSP and common OEM builds.</summary>
    public static BackupPolicyStatus ParseBackupPolicy(string output)
    {
        foreach (var line in output.Split('\n'))
        {
            if (line.Contains("flags=", StringComparison.OrdinalIgnoreCase)
                && line.Contains('[', StringComparison.Ordinal))
            {
                return line.Contains("ALLOW_BACKUP", StringComparison.Ordinal)
                    ? BackupPolicyStatus.Allowed
                    : BackupPolicyStatus.Disabled;
            }
        }

        var m = System.Text.RegularExpressions.Regex.Match(output,
            @"allowBackup\s*=\s*(true|false)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (m.Success)
            return m.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase)
                ? BackupPolicyStatus.Allowed
                : BackupPolicyStatus.Disabled;

        return BackupPolicyStatus.Unknown;
    }

    /// <summary>Collects source metadata once per migration package for the receipt.</summary>
    public async Task<MigrationPackageMetadata> GetPackageMetadataAsync(
        string serial,
        string pkg,
        CancellationToken ct = default)
    {
        if (!AdbService.IsSafeAndroidPackageName(pkg))
            return new MigrationPackageMetadata(pkg, null, null, null, BackupPolicyStatus.Unknown, "invalid package name");

        try
        {
            var r = await _adb.ShellAsync(serial, $"pm dump {Q(pkg)}", ct);
            if (!r.Success)
                return new MigrationPackageMetadata(pkg, null, null, null, BackupPolicyStatus.Unknown,
                    r.Combined.Trim());

            var output = r.StdOut;
            var versionName = MatchGroup(output, @"versionName=([^\s]+)");
            long? versionCode = long.TryParse(MatchGroup(output, @"versionCode=(\d+)"), out var code)
                ? code
                : null;
            var signer = TryParseSignerSha256(output);
            var policy = ParseBackupPolicy(output);
            var missing = versionName is null && versionCode is null && signer is null;
            return new MigrationPackageMetadata(pkg, versionName, versionCode, signer, policy,
                missing ? "package metadata fields were not present in pm dump" : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new MigrationPackageMetadata(pkg, null, null, null, BackupPolicyStatus.Unknown, ex.Message);
        }
    }

    private static string? MatchGroup(string input, string pattern)
    {
        var match = System.Text.RegularExpressions.Regex.Match(input, pattern,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string? TryParseSignerSha256(string output)
    {
        var digest = new System.Text.RegularExpressions.Regex(@"(?<![0-9a-f])([0-9a-f]{64})(?![0-9a-f])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        foreach (var line in output.Split('\n'))
        {
            if (!line.Contains("sign", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("cert", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("sha256", StringComparison.OrdinalIgnoreCase))
                continue;
            var match = digest.Match(line);
            if (match.Success) return match.Groups[1].Value.ToUpperInvariant();
        }
        return null;
    }

    // A-29: cache the phone's tar flavor per serial so we don't re-detect on every package.
    // The boolean tracks whether `tar --exclude=` is supported (toybox 0.7+, GNU tar).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _phoneTarSupportsExclude = new(StringComparer.Ordinal);

    /// <summary>Null when the phone didn't answer. That isn't kept, so the next app asks again.</summary>
    private async Task<bool?> PhoneTarSupportsExcludeAsync(string serial, CancellationToken ct)
    {
        if (_phoneTarSupportsExclude.TryGetValue(serial, out var v)) return v;
        var probe = await _adb.ShellAsync(serial, "tar --help 2>&1 | grep -i exclude || echo NO", ct);
        var supports = probe.StdOut.Contains("exclude", StringComparison.OrdinalIgnoreCase);
        if (!supports && probe.StdOut.Trim() != "NO") return null;
        _phoneTarSupportsExclude[serial] = supports;
        _log.Detail($"phone tar (serial {serial}) supports --exclude=: {supports}");
        return supports;
    }

    private const string SharedRoot = "/storage/emulated/0/Android";
    private const string ObbRoot = SharedRoot + "/obb";
    private const string ExternalRoot = SharedRoot + "/data";

    // One folder per instance: the app and a --headless run can copy the same package at the same time.
    private readonly string _work = Path.Combine(CacheDiagnosticsService.TransferDir, "run-" + Guid.NewGuid().ToString("N"));

    /// <summary>Removes this run's staging folder once nothing is left in it.</summary>
    private void RemoveEmptyWorkFolder()
    {
        try { Directory.Delete(_work); } catch { }
    }

    public async Task<TransferResult> TransferApkAsync(string phoneSerial, string emuSerial, string pkg, CancellationToken ct)
    {
        if (!AdbService.IsSafeAndroidPackageName(pkg))
            return new TransferResult(pkg, false, 0, "invalid package name");
        var work = Path.Combine(_work, pkg);
        Directory.CreateDirectory(work);
        try
        {
            var paths = await _adb.PackagePathsAsync(phoneSerial, pkg, ct);
            if (paths.Count == 0) return new TransferResult(pkg, false, 0, "no path on phone");
            var local = new List<string>();
            foreach (var remote in paths)
            {
                var name = Path.GetFileName(remote);
                var dst = Path.Combine(work, name);
                var pr = await _adb.PullAsync(phoneSerial, remote, dst, ct);
                if (!pr.Success || !File.Exists(dst)) return new TransferResult(pkg, false, 0, "pull failed");
                local.Add(dst);
            }
            var sha256 = await Sha256Async(local, ct);
            var inst = await _adb.InstallAsync(emuSerial, local, ct);
            var total = local.Sum(f => new FileInfo(f).Length);
            if (inst.StdOut.Contains("Success") || inst.Combined.Contains("Success"))
                return new TransferResult(pkg, true, total, $"{local.Count} apk", sha256);
            return new TransferResult(pkg, false, total, ParseFailReason(inst.Combined), sha256);
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
            RemoveEmptyWorkFolder();
        }
    }

    public async Task<TransferResult> TransferInternalDataAsync(string phoneSerial, string emuSerial, string pkg, CancellationToken ct)
    {
        if (!AdbService.IsSafeAndroidPackageName(pkg))
            return new TransferResult(pkg, false, 0, "invalid package name");
        var tarOnPhone = $"/sdcard/{pkg}.tar";
        var tarOnEmu = $"/sdcard/{pkg}.tar";
        var local = Path.Combine(_work, $"{pkg}.tar");
        Directory.CreateDirectory(_work);
        string? sha256 = null;
        try
        {
            // A-30: optionally force-stop on the phone before tarring so the DB isn't torn.
            if (ForceStopOnPhone)
            {
                try { await _adb.ShellAsync(phoneSerial, $"am force-stop {Q(pkg)}", ct); } catch { }
            }

            // A-29: pick the right tar pipeline for the phone's tar flavor.
            string tarCmd;
            var canExclude = await PhoneTarSupportsExcludeAsync(phoneSerial, ct);
            if (canExclude is null)
                return new TransferResult(pkg, false, 0, "the phone didn't say what its tar supports; check the connection and retry");
            if (canExclude.Value)
            {
                tarCmd = $"cd /data/data && tar --exclude={Q(pkg + "/cache")} --exclude={Q(pkg + "/code_cache")} --exclude={Q(pkg + "/no_backup")} --exclude={Q(pkg + "/lib")} -cf {Q(tarOnPhone)} {Q(pkg)} && chmod 666 {Q(tarOnPhone)}";
            }
            else
            {
                // Older toybox tar lacks --exclude=; use find with -prune to skip cache dirs
                // and feed the surviving files via -T -. Folders would bring their contents in twice, and links are refused.
                tarCmd = $"cd /data/data && find {Q(pkg)} \\( -path {Q(pkg + "/cache")} -o -path {Q(pkg + "/code_cache")} -o -path {Q(pkg + "/no_backup")} \\) -prune -o -type f -print | tar -cf {Q(tarOnPhone)} -T - && chmod 666 {Q(tarOnPhone)}";
            }
            var tar = await _adb.RootShellAsync(phoneSerial, tarCmd, ct);
            if (!tar.Success) return new TransferResult(pkg, false, 0, "tar failed: " + FirstLine(tar));

            var stat = await _adb.ShellAsync(phoneSerial, $"stat -c %s {Q(tarOnPhone)}", ct);
            if (!long.TryParse(stat.StdOut.Trim(), out var size) || size < 1024)
                return new TransferResult(pkg, false, 0, "tar empty");

            // pull / push
            var pull = await _adb.PullAsync(phoneSerial, tarOnPhone, local, ct);
            if (!pull.Success || !File.Exists(local)) return new TransferResult(pkg, false, size, "pull failed");
            var inspection = await Task.Run(() => SafeArchive.InspectTar(local, pkg), ct);
            if (!inspection.Ok) return new TransferResult(pkg, false, size, "unsafe tar: " + inspection.Detail);
            sha256 = await Sha256Async([local], ct);
            var push = await _adb.PushAsync(emuSerial, local, tarOnEmu, ct);
            if (!push.Success) return new TransferResult(pkg, false, size, "push failed", sha256);

            // force-stop, get UID, untar, chown, restorecon
            await _adb.ShellAsync(emuSerial, $"am force-stop {Q(pkg)}", ct);
            var uidR = await _adb.RootShellAsync(emuSerial, $"stat -c %u {Q($"/data/data/{pkg}")}", ct);
            if (!int.TryParse(uidR.StdOut.Trim(), out var uid))
                return new TransferResult(pkg, false, size, "no emu uid", sha256);

            var ex = await _adb.RootShellAsync(emuSerial,
                DeviceRestore.BuildScript("/data/data", pkg, tarOnEmu, inspection, uid), ct);
            return DeviceRestore.ErrorFrom(ex, "/data/data", pkg) is { } error
                ? new TransferResult(pkg, false, size, error, sha256)
                : new TransferResult(pkg, true, size, $"uid {uid}", sha256);
        }
        finally
        {
            await RemoveRemoteFileBestEffortAsync(phoneSerial, tarOnPhone, root: true);
            await RemoveRemoteFileBestEffortAsync(emuSerial, tarOnEmu, root: true);
            try { File.Delete(local); } catch { }
            RemoveEmptyWorkFolder();
        }
    }

    /// <summary>
    /// R-04: tar /storage/emulated/0/Android/obb/&lt;pkg&gt; from the phone to the emulator.
    /// Game OBBs can be huge — opt-in toggle on the Migrate tab.
    /// </summary>
    public Task<TransferResult> TransferObbAsync(string phoneSerial, string emuSerial, string pkg, CancellationToken ct)
        => TransferSharedAsync(phoneSerial, emuSerial, pkg, ObbRoot, "obb", rootOnEmulator: false, ct);

    public Task<TransferResult> TransferExternalDataAsync(string phoneSerial, string emuSerial, string pkg, CancellationToken ct)
        => TransferSharedAsync(phoneSerial, emuSerial, pkg, ExternalRoot, "ext", rootOnEmulator: true, ct);

    private async Task<TransferResult> TransferSharedAsync(
        string phoneSerial, string emuSerial, string pkg, string root, string name, bool rootOnEmulator, CancellationToken ct)
    {
        if (!AdbService.IsSafeAndroidPackageName(pkg))
            return new TransferResult(pkg, false, 0, "invalid package name");
        var tarOnPhone = $"/sdcard/{pkg}_{name}.tar";
        var tarOnEmu = $"/sdcard/{pkg}_{name}.tar";
        var local = Path.Combine(_work, $"{pkg}_{name}.tar");

        // Only an explicit "no" means there's nothing to copy; silence means the check itself failed.
        // Until the phone is unlocked after a restart, its shared storage isn't there at all.
        var exists = await _adb.RootShellAsync(phoneSerial,
            $"if [ -d {Q($"{root}/{pkg}")} ]; then echo yes; elif [ -d {SharedRoot} ]; then echo no; else echo locked; fi", ct);
        if (exists.StdOut.Trim() == "no") return new TransferResult(pkg, true, 0, $"no {name} dir");
        if (exists.StdOut.Trim() == "locked")
            return new TransferResult(pkg, false, 0, "the phone's shared storage isn't available; unlock the phone and retry");
        if (exists.StdOut.Trim() != "yes")
            return new TransferResult(pkg, false, 0, $"couldn't look for the {name} dir: {FirstLine(exists)}");

        try
        {
            Directory.CreateDirectory(_work);
            var tar = await _adb.RootShellAsync(phoneSerial,
                $"cd {root} && tar -cf {Q(tarOnPhone)} {Q(pkg)} && chmod 666 {Q(tarOnPhone)}", ct);
            if (!tar.Success) return new TransferResult(pkg, false, 0, $"{name} tar failed: {FirstLine(tar)}");
            // Even an empty folder makes a 1.5 KB TAR, so anything smaller is a failed one.
            var stat = await _adb.ShellAsync(phoneSerial, $"stat -c %s {Q(tarOnPhone)}", ct);
            if (!long.TryParse(stat.StdOut.Trim(), out var size) || size < 1024)
                return new TransferResult(pkg, false, 0, $"{name} tar incomplete");
            var pull = await _adb.PullAsync(phoneSerial, tarOnPhone, local, ct);
            if (!pull.Success || !File.Exists(local)) return new TransferResult(pkg, false, size, $"{name} pull failed");
            var inspection = await Task.Run(() => SafeArchive.InspectTar(local, pkg), ct);
            if (!inspection.Ok) return new TransferResult(pkg, false, size, $"unsafe {name} tar: {inspection.Detail}");
            var sha256 = await Sha256Async([local], ct);
            var push = await _adb.PushAsync(emuSerial, local, tarOnEmu, ct);
            if (!push.Success) return new TransferResult(pkg, false, size, $"{name} push failed", sha256);

            var script = DeviceRestore.BuildScript(root, pkg, tarOnEmu, inspection, uid: null);
            var restore = rootOnEmulator
                ? await _adb.RootShellAsync(emuSerial, script, ct)
                : await _adb.ShellAsync(emuSerial, script, ct);
            return DeviceRestore.ErrorFrom(restore, root, pkg) is { } error
                ? new TransferResult(pkg, false, size, error, sha256)
                : new TransferResult(pkg, true, size, $"{name} ok", sha256);
        }
        finally
        {
            await RemoveRemoteFileBestEffortAsync(phoneSerial, tarOnPhone, root: true);
            await RemoveRemoteFileBestEffortAsync(emuSerial, tarOnEmu, root: rootOnEmulator);
            try { File.Delete(local); } catch { }
            RemoveEmptyWorkFolder();
        }
    }

    private async Task RemoveRemoteFileBestEffortAsync(string serial, string remotePath, bool root)
    {
        try
        {
            // Not the run's own token: this also cleans up after a cancel. A dead device mustn't hold it up.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var cmd = $"rm -f {Q(remotePath)}";
            if (root && (await _adb.RootShellAsync(serial, cmd, limit.Token)).Success) return;
            // Without root there's usually no file either, and then this succeeds.
            var r = await _adb.ShellAsync(serial, cmd, limit.Token);
            if (!r.Success)
                _log.Warning($"Couldn't delete {remotePath} on {serial}. It can hold the app's private data, so delete it by hand. ({FirstLine(r)})");
        }
        catch (Exception ex)
        {
            _log.Warning($"Remote cleanup failed for {serial}:{remotePath}: {ex.Message}");
        }
    }

    public string ReceiptDirectory { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AndroidEmulatorPlus", "logs");

    public string ReceiptPath(MigrationReceipt receipt)
        => Path.Combine(ReceiptDirectory, $"migration-{receipt.ReceiptId}.json");

    public string WriteReceipt(MigrationReceipt receipt)
    {
        Directory.CreateDirectory(ReceiptDirectory);
        if (string.IsNullOrWhiteSpace(receipt.ReceiptId))
            receipt.ReceiptId = NewReceiptId();

        var safeId = new string(receipt.ReceiptId
            .Where(c => char.IsLetterOrDigit(c) || c is '-' or '_')
            .ToArray());
        if (string.IsNullOrWhiteSpace(safeId)) safeId = NewReceiptId();
        receipt.ReceiptId = safeId;
        var path = ReceiptPath(receipt);
        var json = JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true });
        var temp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
        return path;
    }

    public static string NewReceiptId() =>
        $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}";

    public MigrationReceipt? ReadLatestReceipt()
    {
        try
        {
            if (!Directory.Exists(ReceiptDirectory)) return null;
            var latest = Directory.EnumerateFiles(ReceiptDirectory, "migration-*.json")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (latest is null) return null;
            var json = File.ReadAllText(latest);
            return JsonSerializer.Deserialize<MigrationReceipt>(json);
        }
        catch { return null; }
    }

    public sealed record DryRunResult(
        int TotalPackages,
        int NoBackupCount,
        long EstimatedSizeBytes,
        bool PhoneRooted,
        bool EmulatorRooted,
        IReadOnlyList<string> Scopes,
        IReadOnlyList<string> Blockers,
        string Summary,
        long StagingBytes = 0,
        long? EmulatorFreeBytes = null,
        long? LocalFreeBytes = null,
        int UnknownBackupCount = 0,
        long ApkBytes = 0,
        long InternalBytes = 0,
        long ExternalBytes = 0,
        long ObbBytes = 0,
        long? PhoneFreeBytes = null,
        int UnknownSizeCount = 0)
    {
        public bool CanProceed => Blockers.Count == 0;
        public long RequiredBytes => EstimatedSizeBytes + StagingBytes;
    }

    public async Task<DryRunResult> DryRunAsync(
        string phoneSerial,
        string emuSerial,
        IReadOnlyList<MigrationItem> items,
        bool forceDataForNoBackup,
        CancellationToken ct)
    {
        var blockers = new List<string>();
        var scopes = MigrationRunner.LegOrder.Where(l => items.Any(i => i.Legs.Contains(l))).ToList();
        bool doInternal = scopes.Contains("internal"), doExternal = scopes.Contains("external"), doObb = scopes.Contains("obb");

        var phoneRooted = await _adb.IsRootedAsync(phoneSerial, ct);
        var emuRooted = await _adb.IsRootedAsync(emuSerial, ct);

        if (doInternal && !phoneRooted)
            blockers.Add("Phone is not rooted, and copying internal data needs root on it.");
        if (doInternal && !emuRooted)
            blockers.Add("Emulator is not rooted, and restoring internal data needs root on it.");
        if ((doExternal || doObb) && !phoneRooted)
            blockers.Add("Phone is not rooted, and copying external data or OBBs needs root on it.");
        if (doExternal && !emuRooted)
            blockers.Add("Emulator is not rooted, and restoring external data needs root on it.");

        int noBackupCount = 0;
        int unknownBackupCount = 0;
        int unknownSizes = 0;
        // Archives are deleted after each part, so only the largest one needs room at any time.
        long largest = 0;
        long largestOnPhone = 0;
        var bytes = MigrationRunner.LegOrder.ToDictionary(l => l, _ => 0L);

        foreach (var (pkg, legs) in items)
        {
            foreach (var leg in legs)
            {
                ct.ThrowIfCancellationRequested();
                if (leg == "internal")
                {
                    var policy = await GetBackupPolicyAsync(phoneSerial, pkg, ct);
                    if (policy == BackupPolicyStatus.Disabled) noBackupCount++;
                    if (policy == BackupPolicyStatus.Unknown) unknownBackupCount++;
                    if (policy != BackupPolicyStatus.Allowed && !forceDataForNoBackup) continue;
                }
                var size = leg switch
                {
                    "apk" => await ApkSizeAsync(phoneSerial, pkg, ct),
                    "internal" => await _adb.DirectorySizeAsync(phoneSerial, "/data/data", pkg, ct),
                    "external" => await _adb.DirectorySizeAsync(phoneSerial, SharedRoot, $"data/{pkg}", ct),
                    _ => await _adb.DirectorySizeAsync(phoneSerial, SharedRoot, $"obb/{pkg}", ct),
                };
                if (size is null) unknownSizes++;
                bytes[leg] += size ?? 0;
                largest = Math.Max(largest, size ?? 0);
                if (leg != "apk") largestOnPhone = Math.Max(largestOnPhone, size ?? 0);
            }
        }

        if (noBackupCount > 0 && !forceDataForNoBackup)
            _log.Detail($"{noBackupCount} package(s) have allowBackup=false; their internal data will be skipped.");
        if (unknownBackupCount > 0 && !forceDataForNoBackup)
            blockers.Add($"Backup policy could not be read for {unknownBackupCount} package(s); enable the explicit force-data override or fix adb access.");

        var estimatedSize = bytes.Values.Sum();
        var requiredBytes = estimatedSize + largest;

        var phoneFree = await GetDeviceFreeSpaceAsync(phoneSerial, ct);
        if (largestOnPhone > phoneFree)
            blockers.Add($"The largest archive ({Mb(largestOnPhone)}) exceeds the phone's free space ({Mb(phoneFree)}).");

        var emuFree = await GetDeviceFreeSpaceAsync(emuSerial, ct);
        if (requiredBytes > emuFree)
            blockers.Add($"Estimated transfer plus staging ({Mb(requiredBytes)}) exceeds emulator free space ({Mb(emuFree)}).");

        var localFree = GetLocalFreeSpace();
        if (largest > localFree)
            blockers.Add($"Local staging ({Mb(largest)}) exceeds available space ({Mb(localFree)}).");

        var summary = $"{items.Count} package(s), scopes: [{string.Join(", ", scopes)}], " +
                       $"apk {Mb(bytes["apk"])}, internal {Mb(bytes["internal"])}, " +
                       $"external {Mb(bytes["external"])}, obb {Mb(bytes["obb"])}, " +
                       $"transfer {Mb(estimatedSize)}, staging {Mb(largest)}, required {Mb(requiredBytes)}, " +
                       (unknownSizes > 0 ? $"{unknownSizes} size(s) couldn't be read, " : "") +
                       $"phone root: {(phoneRooted ? "yes" : "no")}, " +
                       $"emu root: {(emuRooted ? "yes" : "no")}, " +
                       $"{noBackupCount} no-backup, {unknownBackupCount} unknown backup policy, " +
                       $"phone free {Mb(phoneFree)}, emu free {Mb(emuFree)}, local free {Mb(localFree)}" +
                       (blockers.Count > 0 ? $", BLOCKED: {string.Join(" ", blockers)}" : "");

        return new DryRunResult(items.Count, noBackupCount, estimatedSize,
            phoneRooted, emuRooted, scopes, blockers, summary, largest,
            emuFree, localFree, unknownBackupCount, bytes["apk"], bytes["internal"], bytes["external"], bytes["obb"],
            phoneFree, unknownSizes);
    }

    private static string Mb(long? bytes) => bytes is { } b ? $"{b / 1024 / 1024} MB" : "unknown";

    private async Task<long?> ApkSizeAsync(string serial, string pkg, CancellationToken ct)
    {
        var paths = await _adb.PackagePathsAsync(serial, pkg, ct);
        long total = 0;
        foreach (var path in paths)
        {
            var stat = await _adb.ShellAsync(serial, $"stat -c %s {Q(path)}", ct);
            if (!long.TryParse(stat.StdOut.Trim(), out var size)) return null;
            total += size;
        }
        return paths.Count == 0 ? null : total;
    }

    private long? GetLocalFreeSpace()
    {
        try
        {
            var root = Path.GetPathRoot(_work);
            return string.IsNullOrWhiteSpace(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch { return null; }
    }

    private async Task<long?> GetDeviceFreeSpaceAsync(string serial, CancellationToken ct)
    {
        try
        {
            var r = await _adb.ShellAsync(serial, "df /data | tail -1 | awk '{print $4}'", ct);
            if (long.TryParse(r.StdOut.Trim(), out var kb))
                return kb * 1024;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return null;
    }

    public sealed record PostRestoreCheck(
        string Package,
        bool IsInstalled,
        long DataSizeBytes,
        bool LaunchedOk,
        string LogcatErrors);

    /// <summary>Adds the results to the receipt. The run's own status stays: a canceled run is still a canceled run.</summary>
    public static void AddValidation(MigrationReceipt receipt, IReadOnlyList<PostRestoreCheck> results)
    {
        receipt.ValidationTimestamp = DateTime.UtcNow.ToString("O");
        receipt.Validation = results.Select(r => new MigrationValidationReceipt
        {
            Package = r.Package,
            IsInstalled = r.IsInstalled,
            DataSizeBytes = r.DataSizeBytes,
            LaunchedOk = r.LaunchedOk,
            LogcatErrors = r.LogcatErrors,
        }).ToList();
    }

    public async Task<List<PostRestoreCheck>> ValidateRestoredPackagesAsync(
        string emuSerial,
        IReadOnlyList<string> packages,
        CancellationToken ct)
    {
        var results = new List<PostRestoreCheck>();
        foreach (var pkg in packages)
        {
            ct.ThrowIfCancellationRequested();
            if (!AdbService.IsSafeAndroidPackageName(pkg)) continue;

            var installed = false;
            try
            {
                var paths = await _adb.PackagePathsAsync(emuSerial, pkg, ct);
                installed = paths.Count > 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }

            long dataSize = 0;
            try { dataSize = await _adb.DataSizeAsync(emuSerial, pkg, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { }

            bool launchedOk = false;
            string logcatErrors = "";
            try
            {
                await _adb.ShellAsync(emuSerial, $"am force-stop {Q(pkg)}", ct);
                await Task.Delay(500, ct);
                await _adb.ShellAsync(emuSerial, $"logcat -c", ct);

                var launch = await _adb.ShellAsync(emuSerial,
                    $"monkey -p {Q(pkg)} -c android.intent.category.LAUNCHER 1 2>&1", ct);
                launchedOk = launch.Success && launch.Combined.Contains("Events injected");

                await Task.Delay(2000, ct);

                var logcat = await _adb.ShellAsync(emuSerial,
                    $"logcat -d -s AndroidRuntime:E ActivityManager:E DEBUG:F -v brief | head -1000", ct);
                var errors = logcat.StdOut
                    .Split('\n')
                    .Where(l => l.Contains(pkg, StringComparison.OrdinalIgnoreCase)
                             || l.Contains("FATAL", StringComparison.OrdinalIgnoreCase)
                             || l.Contains("crash", StringComparison.OrdinalIgnoreCase))
                    .Take(5);
                logcatErrors = string.Join("\n", errors).Trim();
                // An emulator that went down can't say whether the app crashed.
                if (!logcat.Success || CrashedIn(logcat.StdOut, pkg)) launchedOk = false;
                if (!logcat.Success) logcatErrors = "couldn't read the log: " + logcat.Combined.Trim();
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { launchedOk = false; }

            results.Add(new PostRestoreCheck(pkg, installed, dataSize, launchedOk, logcatErrors));
            var status = installed ? (launchedOk ? "ok" : "launch failed") : "not installed";
            _log.Detail($"Post-restore: {pkg} — {status}, data {dataSize / 1024} KB" +
                        (string.IsNullOrEmpty(logcatErrors) ? "" : $", errors: {logcatErrors[..Math.Min(80, logcatErrors.Length)]}"));
        }
        return results;
    }

    /// <summary>True when the log has a crash (Java or native) or freeze of the app itself, in any of its processes.</summary>
    public static bool CrashedIn(string logcat, string pkg)
        => System.Text.RegularExpressions.Regex.IsMatch(logcat,
            $@"(Process: |ANR in |>>> ){System.Text.RegularExpressions.Regex.Escape(pkg)}(?![\w.])");

    public static MigrationReceipt BuildReceipt(
        string sourceSerial,
        string targetSerial,
        IReadOnlyList<string> scopes,
        IReadOnlyList<MigrationPackageReceipt> packages,
        bool cancelled,
        string status = "completed",
        string? receiptId = null,
        string? targetAvd = null)
    {
        var totalBytes = packages.SelectMany(p => p.Legs).Where(l => l.Success).Sum(l => l.SizeBytes);
        var successCount = packages.Count(p => p.Success);
        var failCount = packages.Count(p => !p.Success);
        return new MigrationReceipt
        {
            ReceiptId = string.IsNullOrWhiteSpace(receiptId) ? NewReceiptId() : receiptId,
            Timestamp = DateTime.UtcNow.ToString("O"),
            SourceSerial = sourceSerial,
            TargetSerial = targetSerial,
            TargetAvd = targetAvd,
            Scopes = scopes.ToList(),
            Packages = packages.ToList(),
            TotalBytes = totalBytes,
            SuccessCount = successCount,
            FailCount = failCount,
            Cancelled = cancelled,
            Status = cancelled && string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)
                ? "cancelled"
                : status,
        };
    }

    /// <summary>The headless command that re-runs one failed leg. Wi-Fi serials can hold spaces and brackets.</summary>
    public static string BuildRetryCommand(string sourceSerial, string targetSerial, string pkg, string leg, bool copyNoBackupData = false)
        => $"AndroidEmulatorPlus --headless --migrate --phone \"{sourceSerial}\" --emulator \"{targetSerial}\" --package {pkg} --leg {leg}"
            + (copyNoBackupData && leg == "internal" ? " --force-no-backup" : "");

    /// <summary>The first of the two devices that isn't connected, or null when both are.</summary>
    public async Task<string?> FindMissingAsync(string phoneSerial, string emuSerial, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var devices = await _adb.ListDevicesAsync(ct);
            var missing = new[] { phoneSerial, emuSerial }.FirstOrDefault(s => !devices.Any(d => d.Serial == s && d.IsOnline));
            // adb lists nothing for a moment after its server restarts.
            if (missing is null || attempt == 3) return missing;
            await Task.Delay(MissingRetryDelay, ct);
        }
    }

    public TimeSpan MissingRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Runs a single migration leg by its receipt name (apk, internal, external or obb).</summary>
    public Task<TransferResult> TransferLegAsync(string phoneSerial, string emuSerial, string pkg, string leg, CancellationToken ct)
        => leg.ToLowerInvariant() switch
        {
            "apk" => TransferApkAsync(phoneSerial, emuSerial, pkg, ct),
            "internal" => TransferInternalDataAsync(phoneSerial, emuSerial, pkg, ct),
            "external" => TransferExternalDataAsync(phoneSerial, emuSerial, pkg, ct),
            "obb" => TransferObbAsync(phoneSerial, emuSerial, pkg, ct),
            _ => Task.FromResult(new TransferResult(pkg, false, 0, $"unknown migration leg '{leg}'")),
        };

    /// <summary>The file's SHA-256, or for split APKs the SHA-256 of their <c>sha256sum</c> listing in name order.</summary>
    public static async Task<string> Sha256Async(IReadOnlyCollection<string> paths, CancellationToken ct = default)
    {
        var hash = "";
        var listing = new StringBuilder();
        foreach (var path in paths.OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            await using var stream = File.OpenRead(path);
            hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
            listing.Append(hash).Append("  ").Append(Path.GetFileName(path)).Append('\n');
        }
        return paths.Count == 1 ? hash : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(listing.ToString())));
    }

    private static string FirstLine(ProcessResult r)
        => (string.IsNullOrWhiteSpace(r.StdErr) ? r.StdOut : r.StdErr).Trim().Split('\n')[0].Trim() is { Length: > 0 } line
            ? line
            : $"no answer (exit code {r.ExitCode})";

    private static string ParseFailReason(string output)
    {
        foreach (var line in output.Split('\n'))
        {
            var idx = line.IndexOf("INSTALL_FAILED_", StringComparison.Ordinal);
            if (idx >= 0)
            {
                var rest = line[idx..];
                var end = rest.IndexOfAny(new[] { ':', ' ', ']' });
                return end > 0 ? rest[..end] : rest;
            }
        }
        return "install failed";
    }

    private static string Q(string value) => AdbService.ShellQuote(value);
}
