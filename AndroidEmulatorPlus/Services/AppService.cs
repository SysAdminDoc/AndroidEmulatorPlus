using System.IO;
using System.Formats.Tar;
using System.IO.Compression;
using AndroidEmulatorPlus.Helpers;
using AndroidEmulatorPlus.Models;

namespace AndroidEmulatorPlus.Services;

public sealed class AppService
{
    private readonly AdbService _adb;
    private readonly LogService _log;

    public AppService(AdbService adb, LogService log)
    {
        _adb = adb;
        _log = log;
    }

    private static string BundleStagingRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AndroidEmulatorPlus", "transfer", "bundle-extract");

    /// <summary>
    /// Result of extracting a .apks / .xapk / .apkm archive: list of split APKs to
    /// pass to <c>adb install-multiple</c>, plus any OBB files that should be pushed
    /// into <c>/sdcard/Android/obb/&lt;pkg&gt;/</c>. WorkDir is the temp folder the
    /// caller owns and must delete when done.
    /// </summary>
    public sealed record BundleExtractResult(IReadOnlyList<string> Apks, IReadOnlyList<string> ObbFiles, string? ObbPackage, string WorkDir);

    /// <summary>
    /// Extracts a .apks / .xapk / .apkm archive into a temporary folder. The caller
    /// is responsible for installing the returned APKs (via install-multiple),
    /// pushing the OBBs, and deleting the WorkDir when done.
    /// </summary>
    public BundleExtractResult ExtractBundle(string archivePath, CancellationToken ct = default)
    {
        var work = Path.Combine(BundleStagingRoot, Guid.NewGuid().ToString("N"));
        try { SafeArchive.ExtractZip(archivePath, work, ct: ct); }
        catch (ArchiveRejectedException ex)
        {
            throw new InvalidOperationException($"{Path.GetFileName(archivePath)}: {ex.Message}", ex);
        }

        // C-02 ordering: the base APK must come first to `adb install-multiple`. The
        // base owns AndroidManifest.xml and most resources, so it is usually the
        // *largest* of the inner APKs (per-config splits trim down). The base
        // filename is typically literally `base.apk` (SAI / bundletool convention)
        // but third-party builders sometimes name it `<pkg>.apk`. Selection rule:
        // 1. If an entry named `base.apk` exists, take it.
        // 2. Otherwise treat the largest APK as the base.
        // 3. Splits follow in any order.
        var allApks = Directory.EnumerateFiles(work, "*.apk", SearchOption.AllDirectories).ToList();
        var apks = OrderBaseFirst(allApks);
        var obbs = Directory.EnumerateFiles(work, "*.obb", SearchOption.AllDirectories)
            .ToList();

        if (apks.Count == 0)
        {
            try { Directory.Delete(work, true); } catch { }
            throw new InvalidOperationException(
                $"No APKs found inside {Path.GetFileName(archivePath)}. The bundle may be corrupted.");
        }

        // .xapk and .apkm often ship a manifest.json with the package name. Try to read it
        // so the OBB push knows where to land.
        string? obbPkg = TryReadBundleManifestPackage(work);
        if (obbPkg is not null && !AdbService.IsSafeAndroidPackageName(obbPkg))
        {
            _log.Warning($"Bundle declared an invalid package name for OBB push: {obbPkg}. Skipping OBB push.");
            obbPkg = null;
        }

        // Fallback: derive package name from any .obb filename of the form main.<ver>.<pkg>.obb.
        if (obbPkg is null && obbs.Count > 0)
        {
            foreach (var obb in obbs)
            {
                var parts = Path.GetFileNameWithoutExtension(obb).Split('.');
                if (parts.Length >= 3 && parts[0] is "main" or "patch")
                {
                    obbPkg = string.Join('.', parts.Skip(2));
                    break;
                }
            }
        }

        _log.Info($"Bundle extracted: {apks.Count} APK(s){(obbs.Count > 0 ? $", {obbs.Count} OBB(s) → {obbPkg ?? "<unknown package>"}" : "")}");
        return new BundleExtractResult(apks, obbs, obbPkg, work);
    }

    /// <summary>
    /// Returns the inner APKs in base-first install-multiple order. Public for tests.
    /// </summary>
    public static List<string> OrderBaseFirst(IEnumerable<string> apkPaths)
    {
        var list = apkPaths.ToList();
        if (list.Count <= 1) return list;
        // 1. Prefer an entry literally named base.apk (case-insensitive).
        var named = list.FirstOrDefault(p =>
            Path.GetFileName(p).Equals("base.apk", StringComparison.OrdinalIgnoreCase));
        // 2. Otherwise fall back to the largest file as the base candidate.
        var fallback = named ?? list.OrderByDescending(static p =>
        {
            try { return new FileInfo(p).Length; } catch { return 0L; }
        }).First();
        var rest = list.Where(p => !string.Equals(p, fallback, StringComparison.OrdinalIgnoreCase));
        return new[] { fallback }.Concat(rest).ToList();
    }

    /// <summary>
    /// Looks for a manifest.json / info.json in the extracted folder and reads the
    /// package_name field. Used by SAI exports (.apks), APKMirror bundles (.apkm),
    /// and a few .xapk producers.
    /// </summary>
    private static string? TryReadBundleManifestPackage(string workDir)
    {
        foreach (var fname in new[] { "manifest.json", "info.json", "icon.png" })
        {
            // skip pngs, just listing files to keep search small
            if (!fname.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var path in Directory.EnumerateFiles(workDir, fname, SearchOption.TopDirectoryOnly))
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
                    foreach (var key in new[] { "package_name", "packageName", "package", "pkg" })
                    {
                        if (doc.RootElement.TryGetProperty(key, out var prop) && prop.ValueKind == System.Text.Json.JsonValueKind.String)
                            return prop.GetString();
                    }
                }
                catch { /* ignored */ }
            }
        }
        return null;
    }

    /// <summary>
    /// Puts a bundle's OBBs into <c>/sdcard/Android/obb/&lt;pkg&gt;</c>, all of them or none. A plain push
    /// would delete the old OBB before the new one has arrived. Returns what went wrong, or null.
    /// </summary>
    public async Task<string?> InstallObbsAsync(string serial, string pkg, BundleExtractResult bundle, CancellationToken ct = default)
    {
        if (!AdbService.IsSafeAndroidPackageName(pkg)) return "invalid package name in bundle metadata";
        const string root = "/sdcard/Android/obb";
        var local = Path.Combine(bundle.WorkDir, "aep-obb.tar");
        var remote = $"/sdcard/aep-obb-{pkg}.tar";
        try
        {
            // Not Gnu: .NET puts the access time where Android's tar looks for the start of the path.
            await using var writer = new TarWriter(File.Create(local), TarEntryFormat.Pax);
            foreach (var obb in bundle.ObbFiles)
                await writer.WriteEntryAsync(obb, $"{pkg}/{Path.GetFileName(obb)}", ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "they couldn't be packed on this PC: " + ex.Message;
        }
        var inspection = await Task.Run(() => SafeArchive.InspectTar(local, pkg), ct);
        if (!inspection.Ok) return inspection.Detail;
        try
        {
            var push = await _adb.PushAsync(serial, local, remote, ct);
            if (!push.Success) return "push failed: " + push.Combined.Trim();
            var restore = await _adb.ShellAsync(serial, DeviceRestore.BuildScript(root, pkg, remote, inspection, uid: null), ct);
            return DeviceRestore.ErrorFrom(restore, root, pkg);
        }
        finally
        {
            try { await _adb.ShellAsync(serial, $"rm -f {AdbService.ShellQuote(remote)}", CancellationToken.None); } catch { }
        }
    }

    /// <summary>
    /// Returns the union of selected package classes, each row tagged with the right
    /// system / disabled flag. The flags only widen the listing — at minimum the
    /// third-party (-3) set is always included.
    /// </summary>
    public async Task<List<AndroidApp>> ListAsync(string serial, bool includeSystem, bool includeDisabled, CancellationToken ct = default)
    {
        var third = await _adb.ListPackagesFlagAsync(serial, "-3", ct);
        var system = includeSystem ? await _adb.ListPackagesFlagAsync(serial, "-s", ct) : new HashSet<string>(StringComparer.Ordinal);
        var disabled = await _adb.ListPackagesFlagAsync(serial, "-d", ct);

        var all = new HashSet<string>(third, StringComparer.Ordinal);
        if (includeSystem) all.UnionWith(system);
        if (includeDisabled) all.UnionWith(disabled);

        return all.OrderBy(static p => p).Select(p => new AndroidApp
        {
            Package = p,
            IsSystem = system.Contains(p),
            IsDisabled = disabled.Contains(p),
        }).ToList();
    }

    public async Task<ProcessResult> UninstallAsync(string serial, string pkg, bool keepData = false, CancellationToken ct = default)
    {
        if (!AdbService.IsSafeAndroidPackageName(pkg))
            return new ProcessResult(-1, "", "invalid package name");
        _log.Info($"Uninstalling {pkg}{(keepData ? " (keeping data)" : "")}…");
        if (keepData)
        {
            var args = new List<string> { "-s", serial, "uninstall", "-k", pkg };
            return await _adb.RawAsync(args, ct);
        }
        return await _adb.UninstallAsync(serial, pkg, ct);
    }

    /// <summary>
    /// Per-user uninstall via <c>pm uninstall --user 0</c>. Preinstalled OEM apps marked
    /// as system reject plain <c>adb uninstall</c>; the per-user form removes the app
    /// from user 0 (survives reboot, undone by <see cref="ReinstallExistingAsync"/>
    /// or factory reset). No root required.
    /// </summary>
    public async Task<ProcessResult> UninstallForUser0Async(string serial, string pkg, CancellationToken ct = default)
    {
        if (!AdbService.IsSafeAndroidPackageName(pkg)) return new ProcessResult(-1, "", "invalid package name");
        _log.Info($"Disabling {pkg} for user 0 (pm uninstall --user 0)…");
        var r = await _adb.ShellAsync(serial, $"pm uninstall --user 0 {AdbService.ShellQuote(pkg)}", ct);
        return r;
    }

    /// <summary>Reverse of <see cref="UninstallForUser0Async"/>: reinstalls the system APK for user 0.</summary>
    public async Task<ProcessResult> ReinstallExistingAsync(string serial, string pkg, CancellationToken ct = default)
    {
        if (!AdbService.IsSafeAndroidPackageName(pkg)) return new ProcessResult(-1, "", "invalid package name");
        _log.Info($"Re-enabling {pkg} for user 0…");
        return await _adb.ShellAsync(serial, $"cmd package install-existing {AdbService.ShellQuote(pkg)}", ct);
    }

    public Task<ProcessResult> InstallApkAsync(string serial, string apk, CancellationToken ct = default)
        => _adb.InstallAsync(serial, new[] { apk }, ct);

    /// <summary>Calls <c>adb install-multiple</c> with a list of split APKs.</summary>
    public Task<ProcessResult> InstallSplitApksAsync(string serial, IEnumerable<string> apks, CancellationToken ct = default)
        => _adb.InstallAsync(serial, apks, ct);

    // Preset bloat lists moved to Resources/bloat-presets.json + PresetService (B-04).

    /// <summary>
    /// R-05: Export /data/data/&lt;pkg&gt; from the emulator into a local .zip. Requires
    /// root on the emulator. The zip contains a single top-level entry: the package's
    /// data tarball, plus a metadata.json with the package name and emulator UID.
    /// </summary>
    public async Task<bool> ExportAppDataAsync(string serial, string pkg, string destZip, CancellationToken ct = default)
    {
        if (!AdbService.IsSafeAndroidPackageName(pkg))
        {
            _log.Error("Export skipped: invalid package name.");
            return false;
        }
        var staging = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AndroidEmulatorPlus", "transfer", $"export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        var remoteTar = $"/sdcard/aep-export-{pkg}.tar";
        try
        {
            // A restore that was cut off leaves half the data in hidden folders. Put that right before copying it.
            var repair = await _adb.RootShellAsync(serial, DeviceRestore.BuildRepairScript("/data/data", pkg), ct);
            if (DeviceRestore.ErrorFrom(repair, "/data/data", pkg) is { } problem)
            {
                _log.Error($"Export of {pkg} stopped: {problem}");
                return false;
            }
            // Older Androids' tar doesn't know --exclude. The check below catches what it would have left out.
            string name = AdbService.ShellQuote(pkg), target = AdbService.ShellQuote(remoteTar);
            var tar = await _adb.RootShellAsync(serial,
                $"cd /data/data && {{ tar --exclude={AdbService.ShellQuote(pkg + "/lib")} --exclude={AdbService.ShellQuote(pkg + "/.aep-*")} -cf {target} {name} 2>/dev/null"
                + $" || tar -cf {target} {name}; }} && chmod 666 {target}", ct);
            if (!tar.Success) { _log.Error("export tar failed: " + tar.Combined.Trim()); return false; }
            var localTar = Path.Combine(staging, $"{pkg}.tar");
            var pull = await _adb.PullAsync(serial, remoteTar, localTar, ct);
            if (!pull.Success || !File.Exists(localTar)) { _log.Error("export pull failed."); return false; }
            var inspection = await Task.Run(() => SafeArchive.InspectTar(localTar, pkg), ct);
            if (!inspection.Ok)
            {
                _log.Error($"Export of {pkg} stopped, because it couldn't be imported again: {inspection.Detail}");
                return false;
            }

            // Sidecar metadata so Import can restore against a different UID.
            var uidR = await _adb.RootShellAsync(serial, $"stat -c %u {AdbService.ShellQuote($"/data/data/{pkg}")}", ct);
            var uid = int.TryParse(uidR.StdOut.Trim(), out var u) ? u : -1;
            var meta = $$"""
                { "package": "{{pkg}}", "uid": {{uid}}, "exported": "{{DateTime.UtcNow:o}}", "version": 1 }
                """;
            File.WriteAllText(Path.Combine(staging, "metadata.json"), meta);

            var partial = destZip + ".partial";
            try
            {
                File.Delete(partial);
                ZipFile.CreateFromDirectory(staging, partial);
                var zip = SafeArchive.InspectZip(partial, ArchiveLimits.AppData);
                if (!zip.Ok)
                {
                    _log.Error($"Export of {pkg} stopped, because it couldn't be imported again: {zip.Detail}");
                    return false;
                }
                File.Move(partial, destZip, overwrite: true);
            }
            finally { File.Delete(partial); }
            _log.Success($"Exported {pkg} → {destZip} ({new FileInfo(destZip).Length / 1024 / 1024} MB).");
            return true;
        }
        finally
        {
            try { await _adb.RootShellAsync(serial, $"rm -f {AdbService.ShellQuote(remoteTar)}", ct); } catch { }
            try { Directory.Delete(staging, true); } catch { }
        }
    }

    /// <summary>
    /// R-05: Restore a .zip produced by <see cref="ExportAppDataAsync"/> back into
    /// /data/data/&lt;pkg&gt; on the emulator (root required). The metadata.json's UID is
    /// re-mapped to whatever uid the package currently has on the target.
    /// </summary>
    public async Task<bool> ImportAppDataAsync(string serial, string zipPath, CancellationToken ct = default)
    {
        var staging = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AndroidEmulatorPlus", "transfer", $"import-{Guid.NewGuid():N}");
        string? remoteTar = null;
        try
        {
            try { SafeArchive.ExtractZip(zipPath, staging, ArchiveLimits.AppData, ct: ct); }
            catch (ArchiveRejectedException ex)
            {
                _log.Error("Import: " + ex.Message);
                return false;
            }
            var metaPath = Path.Combine(staging, "metadata.json");
            if (!File.Exists(metaPath)) { _log.Error("Import: metadata.json missing in zip."); return false; }
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(metaPath));
            var pkg = doc.RootElement.GetProperty("package").GetString();
            if (string.IsNullOrEmpty(pkg)) { _log.Error("Import: package field missing."); return false; }
            if (!AdbService.IsSafeAndroidPackageName(pkg)) { _log.Error("Import: invalid package field in metadata.json."); return false; }

            var tars = Directory.EnumerateFiles(staging, "*.tar").ToList();
            if (tars.Count == 0) { _log.Error("Import: no tar inside zip."); return false; }
            if (tars.Count > 1) { _log.Error("Import: expected exactly one tar inside zip."); return false; }
            var tar = tars[0];
            var inspection = await Task.Run(() => SafeArchive.InspectTar(tar, pkg), ct);
            if (!inspection.Ok)
            {
                _log.Error("Import: unsafe tar archive: " + inspection.Detail);
                return false;
            }

            remoteTar = $"/sdcard/aep-import-{pkg}.tar";
            var push = await _adb.PushAsync(serial, tar, remoteTar, ct);
            if (!push.Success) { _log.Error("Import push failed."); return false; }

            await _adb.ShellAsync(serial, $"am force-stop {AdbService.ShellQuote(pkg)}", ct);
            var uidR = await _adb.RootShellAsync(serial, $"stat -c %u {AdbService.ShellQuote($"/data/data/{pkg}")}", ct);
            if (!int.TryParse(uidR.StdOut.Trim(), out var uid))
            {
                _log.Error($"Import: package {pkg} not installed on this emulator. Install the APK first.");
                return false;
            }

            var restore = await _adb.RootShellAsync(serial,
                DeviceRestore.BuildScript("/data/data", pkg, remoteTar, inspection, uid), ct);
            if (DeviceRestore.ErrorFrom(restore, "/data/data", pkg) is { } error)
            {
                _log.Error("Import: " + error);
                return false;
            }
            _log.Success($"Imported {pkg} (uid {uid}).");
            return true;
        }
        finally
        {
            if (remoteTar is not null)
            {
                try { await _adb.RootShellAsync(serial, $"rm -f {AdbService.ShellQuote(remoteTar)}", CancellationToken.None); }
                catch (Exception ex) { _log.Warning($"Import remote cleanup failed for {remoteTar}: {ex.Message}"); }
            }
            try { Directory.Delete(staging, true); } catch { }
        }
    }
}
