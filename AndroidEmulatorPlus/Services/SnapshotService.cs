using System.IO;
using System.Text.RegularExpressions;
using AndroidEmulatorPlus.Models;

namespace AndroidEmulatorPlus.Services;

public sealed record Snapshot(string Name, string Folder, long SizeBytes, DateTime Modified)
{
    public bool IsDefaultBoot => Name.Equals("default_boot", StringComparison.OrdinalIgnoreCase);
    public string Display => SizeBytes < 1024L * 1024
        ? $"{Name}  ({SizeBytes / 1024} KB · {Modified:yyyy-MM-dd HH:mm})"
        : $"{Name}  ({SizeBytes / 1024 / 1024} MB · {Modified:yyyy-MM-dd HH:mm})";
}

/// <summary>
/// Reads / loads / saves / deletes AVD snapshots in
/// <c>~/.android/avd/&lt;name&gt;.avd/snapshots/&lt;snapshotName&gt;/</c>.
///
/// Saving and loading go through the console of a running emulator. Listing reads the
/// AVD's folder, which works whether the emulator is running or not.
/// </summary>
public sealed class SnapshotService
{
    private readonly SdkLocator _sdk;
    private readonly ConsoleService _console;
    private readonly LogService _log;

    public SnapshotService(SdkLocator sdk, ConsoleService console, LogService log)
    {
        _sdk = sdk;
        _console = console;
        _log = log;
    }

    /// <summary>
    /// True for a name a new snapshot can have. The emulator makes a folder of that name, and Windows leaves out a dot
    /// or space at its end.
    /// </summary>
    public static bool IsSafeSnapshotName(string value)
        => value is { Length: > 0 and <= 128 }
           && Regex.IsMatch(value, @"\A[A-Za-z0-9._ -]+\z")
           && value[0] is not ('.' or ' ') && value[^1] is not ('.' or ' ');

    public List<Snapshot> List(string avdName)
    {
        var list = new List<Snapshot>();
        if (!AvdService.IsSafeAvdName(avdName)) return list;
        if (_sdk.AvdHome is null) return list;
        var snapsDir = Path.Combine(_sdk.AvdHome, avdName + ".avd", "snapshots");
        if (!Directory.Exists(snapsDir)) return list;

        foreach (var dir in Directory.EnumerateDirectories(snapsDir))
        {
            long size = 0;
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    try { size += new FileInfo(f).Length; } catch { }
            }
            catch { }
            DateTime mod;
            try { mod = Directory.GetLastWriteTime(dir); } catch { mod = DateTime.MinValue; }
            list.Add(new Snapshot(Path.GetFileName(dir), dir, size, mod));
        }
        return list.OrderByDescending(s => s.Modified).ToList();
    }

    /// <summary>
    /// Deletes a snapshot folder. Safe whether the emulator is running or not, but
    /// loading from a freshly-deleted snapshot will obviously fail.
    /// </summary>
    public bool Delete(string avdName, string snapshotName)
    {
        if (List(avdName).Find(s => s.Name == snapshotName) is not { } snapshot) return false;
        try
        {
            Directory.Delete(snapshot.Folder, recursive: true);
            _log.Info($"Deleted snapshot '{snapshotName}' for AVD '{avdName}'.");
            return true;
        }
        catch (Exception ex)
        {
            _log.Error($"Snapshot delete failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Saves the state of a running AVD. Returns null once it's saved, otherwise what went wrong.</summary>
    public async Task<string?> SaveAsync(string avdName, string serial, string snapshotName, CancellationToken ct = default)
    {
        if (!IsSafeSnapshotName(snapshotName)) return Report("save", snapshotName, "Its name isn't allowed.");
        var started = DateTime.UtcNow;
        var problem = await SendAsync("save", serial, snapshotName, ct);
        // The emulator can say OK without having saved anything, and an older snapshot can have the same name.
        if (problem is null && !(List(avdName).Find(s => s.Name.Equals(snapshotName, StringComparison.OrdinalIgnoreCase)) is { } saved
                && File.GetLastWriteTimeUtc(Path.Combine(saved.Folder, "snapshot.pb")) > started.AddSeconds(-2)))
            problem = "The emulator said it's saved, but it isn't in the AVD's folder.";
        return Report("save", snapshotName, problem);
    }

    /// <summary>Puts a running AVD back to a snapshot. Returns null once it's loaded, otherwise what went wrong.</summary>
    public async Task<string?> LoadAsync(string serial, string snapshotName, CancellationToken ct = default)
        => Report("load", snapshotName, await SendAsync("load", serial, snapshotName, ct));

    private async Task<string?> SendAsync(string verb, string serial, string snapshotName, CancellationToken ct)
    {
        try
        {
            var reply = await _console.SendAsync(serial, ["avd", "snapshot", verb, snapshotName], ct);
            return reply.Success ? null : reply.Combined.Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return ex.Message; }
    }

    private string? Report(string verb, string snapshotName, string? problem)
    {
        if (problem is null) _log.Success($"Snapshot '{snapshotName}' {(verb == "save" ? "saved" : "loaded")}.");
        else _log.Error($"Couldn't {verb} the snapshot '{snapshotName}': {problem}");
        return problem;
    }
}
