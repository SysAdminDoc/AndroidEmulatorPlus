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

    private async Task<bool> PhoneTarSupportsExcludeAsync(string serial, CancellationToken ct)
    {
        if (_phoneTarSupportsExclude.TryGetValue(serial, out var v)) return v;
        var probe = await _adb.ShellAsync(serial, "tar --help 2>&1 | grep -i exclude || echo NO", ct);
        var supports = probe.StdOut.Contains("exclude", StringComparison.OrdinalIgnoreCase)
                    && !probe.StdOut.TrimEnd().EndsWith("NO", StringComparison.Ordinal);
        _phoneTarSupportsExclude[serial] = supports;
        _log.Detail($"phone tar (serial {serial}) supports --exclude=: {supports}");
        return supports;
    }

    public string CacheRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AndroidEmulatorPlus", "transfer");

    public async Task<TransferResult> TransferApkAsync(string phoneSerial, string emuSerial, string pkg, CancellationToken ct)
    {
        if (!AdbService.IsSafeAndroidPackageName(pkg))
            return new TransferResult(pkg, false, 0, "invalid package name");
        var work = Path.Combine(CacheRoot, pkg);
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
            var sha256 = ComputeSha256(local);
            var inst = await _adb.InstallAsync(emuSerial, local, ct);
            var total = local.Sum(f => new FileInfo(f).Length);
            if (inst.StdOut.Contains("Success") || inst.Combined.Contains("Success"))
                return new TransferResult(pkg, true, total, $"{local.Count} apk", sha256);
            return new TransferResult(pkg, false, total, ParseFailReason(inst.Combined), sha256);
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }

    public async Task<TransferResult> TransferInternalDataAsync(string phoneSerial, string emuSerial, string pkg, CancellationToken ct)
    {
        if (!AdbService.IsSafeAndroidPackageName(pkg))
            return new TransferResult(pkg, false, 0, "invalid package name");
        var tarOnPhone = $"/sdcard/{pkg}.tar";
        var tarOnEmu = $"/sdcard/{pkg}.tar";
        var local = Path.Combine(CacheRoot, $"{pkg}.tar");
        Directory.CreateDirectory(CacheRoot);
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
            if (await PhoneTarSupportsExcludeAsync(phoneSerial, ct))
            {
                tarCmd = $"cd /data/data && tar --exclude={Q(pkg + "/cache")} --exclude={Q(pkg + "/code_cache")} --exclude={Q(pkg + "/no_backup")} -cf {Q(tarOnPhone)} {Q(pkg)} && chmod 666 {Q(tarOnPhone)}";
            }
            else
            {
                // Older toybox tar lacks --exclude=; use find with -prune to skip cache dirs
                // and feed the surviving paths via -T -.
                tarCmd = $"cd /data/data && find {Q(pkg)} -type d \\( -name cache -o -name code_cache -o -name no_backup \\) -prune -o -print | tar -cf {Q(tarOnPhone)} -T - && chmod 666 {Q(tarOnPhone)}";
            }
            var tar = await _adb.RootShellAsync(phoneSerial, tarCmd, ct);
            if (!tar.Success) return new TransferResult(pkg, false, 0, "tar failed");

            var stat = await _adb.ShellAsync(phoneSerial, $"stat -c %s {Q(tarOnPhone)}", ct);
            if (!long.TryParse(stat.StdOut.Trim(), out var size) || size < 1024)
            {
                await _adb.RootShellAsync(phoneSerial, $"rm -f {Q(tarOnPhone)}", ct);
                return new TransferResult(pkg, false, 0, "tar empty");
            }

            // pull / push
            var pull = await _adb.PullAsync(phoneSerial, tarOnPhone, local, ct);
            if (!pull.Success || !File.Exists(local)) return new TransferResult(pkg, false, size, "pull failed");
            if (!AppService.TryValidateDataTarForImport(local, pkg, out var tarDetail))
                return new TransferResult(pkg, false, size, "unsafe tar: " + tarDetail);
            sha256 = ComputeSha256(local);
            var push = await _adb.PushAsync(emuSerial, local, tarOnEmu, ct);
            if (!push.Success) return new TransferResult(pkg, false, size, "push failed", sha256);

            // force-stop, get UID, untar, chown, restorecon
            await _adb.ShellAsync(emuSerial, $"am force-stop {Q(pkg)}", ct);
            var uidR = await _adb.RootShellAsync(emuSerial, $"stat -c %u {Q($"/data/data/{pkg}")}", ct);
            if (!int.TryParse(uidR.StdOut.Trim(), out var uid))
                return new TransferResult(pkg, false, size, "no emu uid", sha256);

            var ex = await _adb.RootShellAsync(emuSerial,
                $"cd /data/data && tar -xf {Q(tarOnEmu)} && chown -R {uid}:{uid} {Q($"/data/data/{pkg}")} && restorecon -R {Q($"/data/data/{pkg}")} && echo OK",
                ct);
            await _adb.RootShellAsync(emuSerial, $"rm -f {Q(tarOnEmu)}", ct);
            await _adb.RootShellAsync(phoneSerial, $"rm -f {Q(tarOnPhone)}", ct);

            if (ex.Combined.Contains("OK"))
                return new TransferResult(pkg, true, size, $"uid {uid}", sha256);
            return new TransferResult(pkg, false, size, "extract failed: " + ex.Combined.Trim(), sha256);
        }
        finally
        {
            await RemoveRemoteFileBestEffortAsync(phoneSerial, tarOnPhone, root: true);
            await RemoveRemoteFileBestEffortAsync(emuSerial, tarOnEmu, root: true);
            try { File.Delete(local); } catch { }
        }
    }

    /// <summary>
    /// R-04: tar /storage/emulated/0/Android/obb/&lt;pkg&gt; from the phone to the emulator.
    /// Game OBBs can be huge — opt-in toggle on the Migrate tab.
    /// </summary>
    public async Task<TransferResult> TransferObbAsync(string phoneSerial, string emuSerial, string pkg, CancellationToken ct)
    {
        if (!AdbService.IsSafeAndroidPackageName(pkg))
            return new TransferResult(pkg, false, 0, "invalid package name");
        var tarOnPhone = $"/sdcard/{pkg}_obb.tar";
        var tarOnEmu = $"/sdcard/{pkg}_obb.tar";
        var local = Path.Combine(CacheRoot, $"{pkg}_obb.tar");
        Directory.CreateDirectory(CacheRoot);
        string? sha256 = null;

        var exists = await _adb.RootShellAsync(phoneSerial,
            $"[ -d {Q($"/storage/emulated/0/Android/obb/{pkg}")} ] && echo yes", ct);
        if (!exists.StdOut.Contains("yes")) return new TransferResult(pkg, true, 0, "no obb dir");

        try
        {
            var tar = await _adb.RootShellAsync(phoneSerial,
                $"cd /storage/emulated/0/Android/obb && tar -cf {Q(tarOnPhone)} {Q(pkg)} && chmod 666 {Q(tarOnPhone)}", ct);
            if (!tar.Success) return new TransferResult(pkg, false, 0, "obb tar failed");
            var stat = await _adb.ShellAsync(phoneSerial, $"stat -c %s {Q(tarOnPhone)}", ct);
            if (!long.TryParse(stat.StdOut.Trim(), out var size) || size < 1024)
            {
                await _adb.RootShellAsync(phoneSerial, $"rm -f {Q(tarOnPhone)}", ct);
                return new TransferResult(pkg, true, 0, "obb empty");
            }
            var pull = await _adb.PullAsync(phoneSerial, tarOnPhone, local, ct);
            if (!pull.Success) return new TransferResult(pkg, false, size, "obb pull failed");
            if (!AppService.TryValidateDataTarForImport(local, pkg, out var tarDetail))
                return new TransferResult(pkg, false, size, "unsafe obb tar: " + tarDetail);
            sha256 = ComputeSha256(local);
            var push = await _adb.PushAsync(emuSerial, local, tarOnEmu, ct);
            if (!push.Success) return new TransferResult(pkg, false, size, "obb push failed", sha256);

            var ex = await _adb.ShellAsync(emuSerial,
                $"mkdir -p {Q($"/storage/emulated/0/Android/obb/{pkg}")} && cd /storage/emulated/0/Android/obb && tar -xf {Q(tarOnEmu)} && echo OK", ct);
            await _adb.ShellAsync(emuSerial, $"rm -f {Q(tarOnEmu)}", ct);
            await _adb.RootShellAsync(phoneSerial, $"rm -f {Q(tarOnPhone)}", ct);
            if (ex.Combined.Contains("OK"))
                return new TransferResult(pkg, true, size, "obb ok", sha256);
            return new TransferResult(pkg, false, size, "obb extract failed", sha256);
        }
        finally
        {
            await RemoveRemoteFileBestEffortAsync(phoneSerial, tarOnPhone, root: true);
            await RemoveRemoteFileBestEffortAsync(emuSerial, tarOnEmu, root: false);
            try { File.Delete(local); } catch { }
        }
    }

    public async Task<TransferResult> TransferExternalDataAsync(string phoneSerial, string emuSerial, string pkg, CancellationToken ct)
    {
        if (!AdbService.IsSafeAndroidPackageName(pkg))
            return new TransferResult(pkg, false, 0, "invalid package name");
        var tarOnPhone = $"/sdcard/{pkg}_ext.tar";
        var tarOnEmu = $"/sdcard/{pkg}_ext.tar";
        var local = Path.Combine(CacheRoot, $"{pkg}_ext.tar");
        Directory.CreateDirectory(CacheRoot);
        string? sha256 = null;

        var exists = await _adb.RootShellAsync(phoneSerial,
            $"[ -d {Q($"/storage/emulated/0/Android/data/{pkg}")} ] && echo yes", ct);
        if (!exists.StdOut.Contains("yes")) return new TransferResult(pkg, true, 0, "no external dir");

        try
        {
            var tar = await _adb.RootShellAsync(phoneSerial,
                $"cd /storage/emulated/0/Android/data && tar -cf {Q(tarOnPhone)} {Q(pkg)} && chmod 666 {Q(tarOnPhone)}", ct);
            if (!tar.Success) return new TransferResult(pkg, false, 0, "ext tar failed");
            var stat = await _adb.ShellAsync(phoneSerial, $"stat -c %s {Q(tarOnPhone)}", ct);
            if (!long.TryParse(stat.StdOut.Trim(), out var size) || size < 1024)
            {
                await _adb.RootShellAsync(phoneSerial, $"rm -f {Q(tarOnPhone)}", ct);
                return new TransferResult(pkg, true, 0, "ext empty");
            }
            var pull = await _adb.PullAsync(phoneSerial, tarOnPhone, local, ct);
            if (!pull.Success) return new TransferResult(pkg, false, size, "ext pull failed");
            if (!AppService.TryValidateDataTarForImport(local, pkg, out var tarDetail))
                return new TransferResult(pkg, false, size, "unsafe ext tar: " + tarDetail);
            sha256 = ComputeSha256(local);
            var push = await _adb.PushAsync(emuSerial, local, tarOnEmu, ct);
            if (!push.Success) return new TransferResult(pkg, false, size, "ext push failed", sha256);

            var ex = await _adb.RootShellAsync(emuSerial,
                $"mkdir -p {Q($"/storage/emulated/0/Android/data/{pkg}")} && cd /storage/emulated/0/Android/data && tar -xf {Q(tarOnEmu)} && echo OK",
                ct);
            await _adb.RootShellAsync(emuSerial, $"rm -f {Q(tarOnEmu)}", ct);
            await _adb.RootShellAsync(phoneSerial, $"rm -f {Q(tarOnPhone)}", ct);
            if (ex.Combined.Contains("OK"))
                return new TransferResult(pkg, true, size, "ext ok", sha256);
            return new TransferResult(pkg, false, size, "ext extract failed", sha256);
        }
        finally
        {
            await RemoveRemoteFileBestEffortAsync(phoneSerial, tarOnPhone, root: true);
            await RemoveRemoteFileBestEffortAsync(emuSerial, tarOnEmu, root: true);
            try { File.Delete(local); } catch { }
        }
    }

    private async Task RemoveRemoteFileBestEffortAsync(string serial, string remotePath, bool root)
    {
        try
        {
            var cmd = $"rm -f {Q(remotePath)}";
            if (root) await _adb.RootShellAsync(serial, cmd, CancellationToken.None);
            else await _adb.ShellAsync(serial, cmd, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.Warning($"Remote cleanup failed for {serial}:{remotePath}: {ex.Message}");
        }
    }

    public static string ReceiptDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AndroidEmulatorPlus", "logs");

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
        var name = $"migration-{safeId}.json";
        var path = Path.Combine(ReceiptDirectory, name);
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
        _log.Info($"Migration receipt: {path}");
        return path;
    }

    public static string NewReceiptId() =>
        $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}";

    public static MigrationReceipt? ReadLatestReceipt()
    {
        if (!Directory.Exists(ReceiptDirectory)) return null;
        var latest = Directory.EnumerateFiles(ReceiptDirectory, "migration-*.json")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        if (latest is null) return null;
        try
        {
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
        long ObbBytes = 0)
    {
        public bool CanProceed => Blockers.Count == 0;
        public long RequiredBytes => EstimatedSizeBytes + StagingBytes;
    }

    public async Task<DryRunResult> DryRunAsync(
        string phoneSerial,
        string emuSerial,
        IReadOnlyList<string> packages,
        bool doApk,
        bool doInternal,
        bool doExternal,
        bool doObb,
        bool forceDataForNoBackup,
        CancellationToken ct)
    {
        var blockers = new List<string>();
        var scopes = new List<string>();
        if (doApk) scopes.Add("apk");
        if (doInternal) scopes.Add("internal");
        if (doExternal) scopes.Add("external");
        if (doObb) scopes.Add("obb");

        var phoneRooted = await _adb.IsRootedAsync(phoneSerial, ct);
        var emuRooted = await _adb.IsRootedAsync(emuSerial, ct);

        if (doInternal && !phoneRooted)
            blockers.Add("Phone is not rooted — internal data copy requires root on the source.");
        if (doInternal && !emuRooted)
            blockers.Add("Emulator is not rooted — internal data restore requires root on the target.");
        if ((doExternal || doObb) && !phoneRooted)
            blockers.Add("Phone is not rooted — selected external/OBB archive scopes require root on the source.");
        if (doExternal && !emuRooted)
            blockers.Add("Emulator is not rooted — external data restore requires root on the target.");

        int noBackupCount = 0;
        int unknownBackupCount = 0;
        long apkBytes = 0;
        long internalBytes = 0;
        long externalBytes = 0;
        long obbBytes = 0;

        foreach (var pkg in packages)
        {
            ct.ThrowIfCancellationRequested();
            if (doApk)
            {
                var paths = await _adb.PackagePathsAsync(phoneSerial, pkg, ct);
                foreach (var path in paths)
                {
                    var stat = await _adb.ShellAsync(phoneSerial, $"stat -c %s {Q(path)}", ct);
                    if (long.TryParse(stat.StdOut.Trim(), out var apkSize))
                        apkBytes += apkSize;
                }
            }

            if (doInternal && phoneRooted)
            {
                var dataSize = await _adb.DataSizeAsync(phoneSerial, pkg, ct);
                internalBytes += dataSize;
            }

            if (doExternal)
                externalBytes += await EstimateDirectorySizeAsync(phoneSerial,
                    $"/storage/emulated/0/Android/data/{pkg}", ct);
            if (doObb)
                obbBytes += await EstimateDirectorySizeAsync(phoneSerial,
                    $"/storage/emulated/0/Android/obb/{pkg}", ct);

            if (doInternal)
            {
                var policy = await GetBackupPolicyAsync(phoneSerial, pkg, ct);
                if (policy == BackupPolicyStatus.Disabled) noBackupCount++;
                if (policy == BackupPolicyStatus.Unknown) unknownBackupCount++;
            }
        }

        if (doInternal && noBackupCount > 0 && !forceDataForNoBackup)
            _log.Detail($"{noBackupCount} package(s) have allowBackup=false; their internal data will be skipped.");
        if (doInternal && unknownBackupCount > 0 && !forceDataForNoBackup)
            blockers.Add($"Backup policy could not be read for {unknownBackupCount} package(s); enable the explicit force-data override or fix adb access.");

        var estimatedSize = apkBytes + internalBytes + externalBytes + obbBytes;
        var stagingBytes = new[] { apkBytes, internalBytes, externalBytes, obbBytes }.Max();
        var requiredBytes = estimatedSize + stagingBytes;

        var emuFree = await GetDeviceFreeSpaceAsync(emuSerial, ct);
        if (emuFree.HasValue && requiredBytes > emuFree.Value)
            blockers.Add($"Estimated transfer plus staging ({requiredBytes / 1024 / 1024} MB) exceeds emulator free space ({emuFree.Value / 1024 / 1024} MB).");

        var localFree = GetLocalFreeSpace();
        if (localFree.HasValue && stagingBytes > localFree.Value)
            blockers.Add($"Local staging ({stagingBytes / 1024 / 1024} MB) exceeds available space ({localFree.Value / 1024 / 1024} MB).");

        var summary = $"{packages.Count} package(s), scopes: [{string.Join(", ", scopes)}], " +
                       $"apk {apkBytes / 1024 / 1024} MB, internal {internalBytes / 1024 / 1024} MB, " +
                       $"external {externalBytes / 1024 / 1024} MB, obb {obbBytes / 1024 / 1024} MB, " +
                       $"transfer {estimatedSize / 1024 / 1024} MB, staging {stagingBytes / 1024 / 1024} MB, " +
                       $"required {requiredBytes / 1024 / 1024} MB, " +
                       $"phone root: {(phoneRooted ? "yes" : "no")}, " +
                       $"emu root: {(emuRooted ? "yes" : "no")}, " +
                       $"{noBackupCount} no-backup, {unknownBackupCount} unknown backup policy" +
                       (emuFree.HasValue ? $", emu free {emuFree.Value / 1024 / 1024} MB" : ", emu free unknown") +
                       (localFree.HasValue ? $", local free {localFree.Value / 1024 / 1024} MB" : ", local free unknown") +
                       (blockers.Count > 0 ? $", BLOCKED: {string.Join("; ", blockers)}" : "");

        return new DryRunResult(packages.Count, noBackupCount, estimatedSize,
            phoneRooted, emuRooted, scopes, blockers, summary, stagingBytes,
            emuFree, localFree, unknownBackupCount, apkBytes, internalBytes, externalBytes, obbBytes);
    }

    private async Task<long> EstimateDirectorySizeAsync(string serial, string path, CancellationToken ct)
    {
        try
        {
            var r = await _adb.ShellAsync(serial, $"du -sb {Q(path)} 2>/dev/null | awk '{{print $1}}'", ct);
            if (long.TryParse(r.StdOut.Trim(), out var size)) return Math.Max(0, size);
            var root = await _adb.RootShellAsync(serial, $"du -sb {Q(path)} 2>/dev/null | awk '{{print $1}}'", ct);
            if (long.TryParse(root.StdOut.Trim(), out size)) return Math.Max(0, size);
        }
        catch { }
        return 0;
    }

    private long? GetLocalFreeSpace()
    {
        try
        {
            var root = Path.GetPathRoot(CacheRoot);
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
        catch { }
        return null;
    }

    public sealed record PostRestoreCheck(
        string Package,
        bool IsInstalled,
        long DataSizeBytes,
        bool LaunchedOk,
        string LogcatErrors);

    public string UpdateReceiptValidation(MigrationReceipt receipt, IReadOnlyList<PostRestoreCheck> results)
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
        receipt.Status = results.All(r => r.IsInstalled && r.LaunchedOk)
            ? "validated"
            : "validated-with-issues";
        return WriteReceipt(receipt);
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
            catch { }

            long dataSize = 0;
            try { dataSize = await _adb.DataSizeAsync(emuSerial, pkg, ct); } catch { }

            bool launchedOk = false;
            string logcatErrors = "";
            try
            {
                await _adb.ShellAsync(emuSerial, $"am force-stop {Q(pkg)}", ct);
                await Task.Delay(500, ct);
                await _adb.ShellAsync(emuSerial, $"logcat -c", ct);

                var launch = await _adb.ShellAsync(emuSerial,
                    $"monkey -p {Q(pkg)} -c android.intent.category.LAUNCHER 1 2>&1", ct);
                launchedOk = launch.Success && !launch.Combined.Contains("No activities found");

                await Task.Delay(2000, ct);

                var logcat = await _adb.ShellAsync(emuSerial,
                    $"logcat -d -s AndroidRuntime:E ActivityManager:E -v brief | head -20", ct);
                var errors = logcat.StdOut
                    .Split('\n')
                    .Where(l => l.Contains(pkg, StringComparison.OrdinalIgnoreCase)
                             || l.Contains("FATAL", StringComparison.OrdinalIgnoreCase)
                             || l.Contains("crash", StringComparison.OrdinalIgnoreCase))
                    .Take(5);
                logcatErrors = string.Join("\n", errors).Trim();
            }
            catch { }

            results.Add(new PostRestoreCheck(pkg, installed, dataSize, launchedOk, logcatErrors));
            var status = installed ? (launchedOk ? "ok" : "launch failed") : "not installed";
            _log.Detail($"Post-restore: {pkg} — {status}, data {dataSize / 1024} KB" +
                        (string.IsNullOrEmpty(logcatErrors) ? "" : $", errors: {logcatErrors[..Math.Min(80, logcatErrors.Length)]}"));
        }
        return results;
    }

    public static MigrationReceipt BuildReceipt(
        string sourceSerial,
        string targetSerial,
        IReadOnlyList<string> scopes,
        IReadOnlyList<MigrationPackageReceipt> packages,
        bool cancelled,
        string status = "completed",
        string? receiptId = null)
    {
        var totalBytes = packages.SelectMany(p => p.Legs).Sum(l => l.SizeBytes);
        var successCount = packages.Count(p => p.Success);
        var failCount = packages.Count(p => !p.Success);
        return new MigrationReceipt
        {
            ReceiptId = string.IsNullOrWhiteSpace(receiptId) ? NewReceiptId() : receiptId,
            Timestamp = DateTime.UtcNow.ToString("O"),
            SourceSerial = sourceSerial,
            TargetSerial = targetSerial,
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

    /// <summary>The headless command that re-runs one failed leg.</summary>
    public static string BuildRetryCommand(string sourceSerial, string targetSerial, string pkg, string leg)
        => $"AndroidEmulatorPlus --headless --migrate --phone {sourceSerial} --emulator {targetSerial} --package {pkg} --leg {leg}";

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

    private static string? ComputeSha256(IEnumerable<string> paths)
    {
        var entries = new List<string>();
        foreach (var path in paths.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!File.Exists(path)) continue;
                using var stream = File.OpenRead(path);
                var hash = Convert.ToHexString(SHA256.HashData(stream));
                entries.Add($"{Path.GetFileName(path)}:{new FileInfo(path).Length}:{hash}");
            }
            catch { }
        }
        return entries.Count == 0
            ? null
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", entries))));
    }

    private static string? ComputeSha256(string path)
        => ComputeSha256(new[] { path });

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
