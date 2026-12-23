using System.IO;

namespace AndroidEmulatorPlus.Services;

public sealed record CacheUsage(long TransferBytes, long BundleBytes, long RootBytes)
{
    public long Total => TransferBytes + BundleBytes + RootBytes;

    public string Human(long bytes) => bytes switch
    {
        < 1024L => $"{bytes} B",
        < 1024L * 1024 => $"{bytes / 1024.0:0.0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:0.0} MB",
        _ => $"{bytes / 1024.0 / 1024.0 / 1024.0:0.00} GB",
    };
}

/// <summary>
/// Reports and clears the on-disk caches at
/// <c>%LOCALAPPDATA%\AndroidEmulatorPlus\{transfer,cache}\</c>.
///
/// Each long-running flow uses `try { ... } finally { Directory.Delete(...) }` for
/// cleanup, but a crash or cancellation can leave multi-GB tarballs / qcow2-like
/// artifacts on disk. The user used to have no visibility into this.
/// </summary>
public sealed class CacheDiagnosticsService
{
    private readonly LogService _log;

    /// <summary>
    /// Fires after the cache contents change. The Migrate tab subscribes so its
    /// usage card auto-refreshes when other tabs (Apps export/import) write to
    /// %LOCALAPPDATA%/AndroidEmulatorPlus/transfer/.
    /// </summary>
    public event Action? Changed;

    public CacheDiagnosticsService(LogService log) => _log = log;

    /// <summary>Notify subscribers that the on-disk cache likely changed.</summary>
    public void NotifyChanged() => Changed?.Invoke();

    public static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AndroidEmulatorPlus");

    public static string TransferDir => Path.Combine(Root, "transfer");
    public static string BundleDir => Path.Combine(Root, "transfer", "bundle-extract");
    public static string RootAvdDir => Path.Combine(Root, "cache");

    public CacheUsage Measure()
    {
        return new CacheUsage(
            TransferBytes: MeasureFolder(TransferDir, excludeChild: BundleDir),
            BundleBytes: MeasureFolder(BundleDir),
            RootBytes: MeasureFolder(RootAvdDir));
    }

    private static long MeasureFolder(string dir, string? excludeChild = null)
    {
        if (!Directory.Exists(dir)) return 0;
        long total = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                if (excludeChild is not null && f.StartsWith(excludeChild, StringComparison.OrdinalIgnoreCase))
                    continue;
                try { total += new FileInfo(f).Length; } catch { }
            }
        }
        catch { /* permission or in-use file — best effort */ }
        return total;
    }

    /// <summary>
    /// Deletes contents of <see cref="TransferDir"/> and <see cref="BundleDir"/>.
    /// Leaves the rootAVD/Magisk cache alone because downloading it again takes a while.
    /// Returns the number of bytes freed.
    /// </summary>
    public long ClearTransfer()
    {
        var before = MeasureFolder(TransferDir);
        TryDelete(TransferDir);
        Directory.CreateDirectory(TransferDir);
        _log.Info($"Migration transfer cache cleared ({Human(before)}).");
        NotifyChanged();
        return before;
    }

    /// <summary>Deletes the downloaded rootAVD script and Magisk (cache/).</summary>
    public long ClearRootCache()
    {
        var before = MeasureFolder(RootAvdDir);
        TryDelete(RootAvdDir);
        Directory.CreateDirectory(RootAvdDir);
        _log.Info($"Root cache cleared ({Human(before)}). The next root run downloads rootAVD and Magisk again.");
        NotifyChanged();
        return before;
    }

    private static void TryDelete(string dir)
    {
        if (!Directory.Exists(dir)) return;
        try { Directory.Delete(dir, recursive: true); }
        catch
        {
            // Fall back to file-by-file (e.g. when an emulator process still has a handle).
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                // Earlier versions kept a git clone here, and git marks its files read-only.
                try { File.SetAttributes(f, FileAttributes.Normal); File.Delete(f); } catch { }
            }
            foreach (var d in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories).OrderByDescending(p => p.Length))
            {
                try { Directory.Delete(d, recursive: true); } catch { }
            }
        }
    }

    private static string Human(long bytes) => new CacheUsage(0, 0, 0).Human(bytes);
}
