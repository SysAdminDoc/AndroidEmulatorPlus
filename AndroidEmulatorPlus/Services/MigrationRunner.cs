namespace AndroidEmulatorPlus.Services;

/// <summary>One app and the parts of it to copy, by receipt name: apk, internal, external or obb.</summary>
public sealed record MigrationItem(string Package, IReadOnlyCollection<string> Legs);

public sealed record MigrationPlan(string PhoneSerial, string EmuSerial, IReadOnlyList<MigrationItem> Items)
{
    /// <summary>Emulator serials get reused, so the AVD's name says which device this really was.</summary>
    public string? TargetAvd { get; init; }
    /// <summary>Copy internal data even when the app opts out of backups.</summary>
    public bool CopyNoBackupData { get; init; }
    /// <summary>The receipt being retried. Its other apps and parts are kept.</summary>
    public MigrationReceipt? Prior { get; init; }
}

/// <summary>
/// Works through a <see cref="MigrationPlan"/>. The receipt lists every requested part as not attempted from the
/// start, so whatever stops the run, it still shows what's missing and "Retry failed" can pick it up.
/// </summary>
public sealed class MigrationRunner
{
    /// <summary>The parts of an app in the order they have to be copied.</summary>
    public static readonly IReadOnlyList<string> LegOrder = ["apk", "internal", "external", "obb"];

    private readonly MigrationService _mig;
    private readonly LogService _log;

    public MigrationRunner(MigrationService mig, LogService log)
    {
        _mig = mig;
        _log = log;
    }

    /// <summary>Everything a receipt says didn't finish.</summary>
    public static List<MigrationItem> Unfinished(MigrationReceipt receipt) => receipt.Packages
        .Select(p => new MigrationItem(p.Package, p.Legs.Where(l => !l.Success).Select(l => l.Leg).ToList()))
        .Where(i => i.Legs.Count > 0)
        .ToList();

    /// <summary>Returns the final receipt, also when canceled. <paramref name="save"/> gets a current one before and after each part.</summary>
    public async Task<MigrationReceipt> RunAsync(
        MigrationPlan plan, Action<int, string>? onPackage, Action<MigrationReceipt> save, CancellationToken ct)
    {
        var prior = plan.Prior;
        var receiptId = string.IsNullOrWhiteSpace(prior?.ReceiptId) ? MigrationService.NewReceiptId() : prior.ReceiptId;
        var scopes = prior?.Scopes ?? LegOrder.Where(l => plan.Items.Any(i => i.Legs.Contains(l))).ToList();
        var rerun = plan.Items.Select(i => i.Package).ToHashSet(StringComparer.Ordinal);
        // A check of an app that's copied again no longer says anything about it.
        var validation = prior?.Validation.Where(v => !rerun.Contains(v.Package)).ToList() ?? [];
        var packages = prior?.Packages.ToList() ?? [];

        MigrationReceipt Receipt(string status)
        {
            var receipt = MigrationService.BuildReceipt(plan.PhoneSerial, plan.EmuSerial, scopes, packages,
                cancelled: status == "cancelled", status, receiptId, plan.TargetAvd ?? prior?.TargetAvd);
            receipt.Validation = validation;
            receipt.ValidationTimestamp = validation.Count > 0 ? prior?.ValidationTimestamp : null;
            return receipt;
        }

        MigrationLegReceipt Leg(string package, string leg, string status, string detail, TransferResult? result = null)
        {
            var ok = status is "success" or "skipped";
            return new MigrationLegReceipt
            {
                Leg = leg,
                Success = ok,
                Status = status,
                SizeBytes = result?.SizeBytes ?? 0,
                Detail = detail,
                Sha256 = result?.Sha256,
                Error = ok ? null : detail,
                RetryCommand = ok ? null : MigrationService.BuildRetryCommand(plan.PhoneSerial, plan.EmuSerial, package, leg, plan.CopyNoBackupData),
            };
        }

        void Set(string package, MigrationPackageMetadata? metadata, params MigrationLegReceipt[] changed)
        {
            var index = packages.FindIndex(p => p.Package == package);
            var old = index >= 0 ? packages[index] : null;
            var legs = LegOrder
                .Select(l => changed.FirstOrDefault(c => c.Leg == l) ?? old?.Legs.FirstOrDefault(o => o.Leg == l))
                .OfType<MigrationLegReceipt>()
                .ToList();
            var updated = new MigrationPackageReceipt
            {
                Package = package,
                VersionName = metadata?.VersionName ?? old?.VersionName,
                VersionCode = metadata?.VersionCode ?? old?.VersionCode,
                SignerSha256 = metadata?.SignerSha256 ?? old?.SignerSha256,
                BackupPolicy = metadata?.BackupPolicy.ToString().ToLowerInvariant() ?? old?.BackupPolicy ?? "unknown",
                MetadataError = metadata is null ? old?.MetadataError : metadata.Error,
                Success = legs.All(l => l.Success),
                Legs = legs,
            };
            if (index >= 0) packages[index] = updated;
            else packages.Add(updated);
        }

        foreach (var item in plan.Items)
            Set(item.Package, null, item.Legs.Select(l => Leg(item.Package, l, "not-attempted", "not attempted")).ToArray());
        save(Receipt("in_progress"));

        try
        {
            for (var i = 0; i < plan.Items.Count; i++)
            {
                var (package, requested) = plan.Items[i];
                ct.ThrowIfCancellationRequested();
                onPackage?.Invoke(i, package);
                if (await _mig.FindMissingAsync(plan.PhoneSerial, plan.EmuSerial, ct) is { } gone) return Stopped(gone);
                var metadata = await _mig.GetPackageMetadataAsync(plan.PhoneSerial, package, ct);
                Set(package, metadata);

                foreach (var leg in LegOrder.Where(requested.Contains))
                {
                    ct.ThrowIfCancellationRequested();
                    Set(package, null, Leg(package, leg, "interrupted", "stopped before it finished"));
                    save(Receipt("in_progress"));

                    var done = await RunLegAsync(package, leg, metadata.BackupPolicy);
                    // Without this, every part that's left would be tried and fail for a reason that isn't the real one.
                    if (!done.Success && await _mig.FindMissingAsync(plan.PhoneSerial, plan.EmuSerial, ct) is { } lost)
                    {
                        Set(package, null, Leg(package, leg, "interrupted", $"{lost} disconnected"));
                        return Stopped(lost);
                    }
                    Set(package, null, done);
                    save(Receipt("in_progress"));
                    if (!done.Success) _log.Warning($"{leg} not copied for {package}: {done.Detail}");
                    else if (done.Status == "skipped") _log.Warning($"{leg} skipped for {package}: {done.Detail}");
                    else _log.Info($"{leg} ok for {package} ({done.SizeBytes / 1024 / 1024} MB, {done.Detail})");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Finish("cancelled");
        }
        return Finish("completed");

        MigrationReceipt Stopped(string serial)
        {
            _log.Error($"The migration stopped because {serial} isn't connected anymore. Connect it again and choose Retry failed to copy the rest.");
            return Finish("stopped");
        }

        MigrationReceipt Finish(string status)
        {
            var receipt = Receipt(status);
            save(receipt);
            return receipt;
        }

        async Task<MigrationLegReceipt> RunLegAsync(string package, string leg, BackupPolicyStatus policy)
        {
            if (leg == "internal")
            {
                if (packages.First(p => p.Package == package).Legs.Any(l => l.Leg == "apk" && !l.Success))
                    return Leg(package, leg, "not-attempted", "not attempted because the APK wasn't installed");
                if (policy == BackupPolicyStatus.Disabled && !plan.CopyNoBackupData)
                    return Leg(package, leg, "skipped", "allowBackup=false; turn on 'Force-migrate no-backup apps' to copy it anyway");
                if (policy == BackupPolicyStatus.Unknown && !plan.CopyNoBackupData)
                    return Leg(package, leg, "failed", "couldn't read whether the app allows backups; retry, or turn on 'Force-migrate no-backup apps'");
            }

            try
            {
                var r = await _mig.TransferLegAsync(plan.PhoneSerial, plan.EmuSerial, package, leg, ct);
                return Leg(package, leg, r.Success ? "success" : "failed", r.Detail, r);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return Leg(package, leg, "failed", ex.Message);
            }
        }
    }
}
