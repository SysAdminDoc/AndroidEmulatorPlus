using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using AndroidEmulatorPlus.Models;

namespace AndroidEmulatorPlus.Services;

/// <summary>Edits AVD config.ini and changes the size of Android's data disk.</summary>
public class ConfigService
{
    private const string DiskSizeKey = "disk.dataPartition.size";
    private const string WipedFolderPrefix = ".aep-wiped-";

    /// <summary>The emulator makes no smaller data disk than this for Android 7 and up.</summary>
    private const long SmallestDisk = 6L * 1024 * 1024 * 1024;

    /// <summary>
    /// Everything that holds the AVD's data. The emulator only makes a disk of a new size when the
    /// base image, userdata-qemu.img, is missing, so deleting the .qcow2 overlays alone isn't enough.
    /// </summary>
    private static readonly string[] DataFiles =
    {
        "userdata-qemu.img", "userdata-qemu.img.qcow2", "userdata.img.qcow2", "cache.img.qcow2", "encryptionkey.img.qcow2",
    };

    private readonly LogService _log;
    private readonly QemuImgService _qemu;

    public ConfigService(LogService log, QemuImgService qemu)
    {
        _log = log;
        _qemu = qemu;
    }

    public void UpdateConfig(Avd avd, IDictionary<string, string> updates)
    {
        AvdService.WriteIni(avd.ConfigPath, updates);
        _log.Info($"AVD config updated ({updates.Count} keys).");
    }

    /// <summary>
    /// Changes the disk size, either by starting the AVD over or by growing the disk file. True only when all of it
    /// worked; what happened, and what was left as it was, is in the log.
    /// </summary>
    public async Task<bool> ResizeDiskAsync(Avd avd, string size, bool wipeData, CancellationToken ct)
    {
        if (!Regex.IsMatch(size, @"^[1-9][0-9]{0,3}G$", RegexOptions.IgnoreCase))
        {
            _log.Error("Invalid disk size. Use a positive whole number of GB, for example 32G.");
            return false;
        }
        var bytes = long.Parse(size[..^1]) * 1024 * 1024 * 1024;
        try
        {
            return wipeData
                ? await Task.Run(() => Wipe(avd, size, bytes), ct)
                : await GrowAsync(avd, size, bytes, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error($"The disk of '{avd.Name}' wasn't changed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Puts the size in config.ini back when it's above what a used disk has. The emulator would grow the base image at
    /// the next start and delete the overlay, which holds everything the user installed. True when it had to.
    /// </summary>
    public static bool KeepUsedDisk(string avdDir)
    {
        var config = Path.Combine(avdDir, "config.ini");
        var image = Path.Combine(avdDir, "userdata-qemu.img");
        if (!File.Exists(config) || !File.Exists(image) || !File.Exists(image + ".qcow2")) return false;
        long size;
        try
        {
            if (!IsExt4(image)) return false;
            size = new FileInfo(image).Length;
        }
        catch (IOException) { return false; } // An emulator has it open, so this isn't a start.
        if (ParseSize(AvdService.ParseIni(config).GetValueOrDefault(DiskSizeKey)) is not { } wanted || wanted <= size) return false;
        const long mb = 1024 * 1024;
        AvdService.WriteIni(config, new Dictionary<string, string> { [DiskSizeKey] = size % mb == 0 ? $"{size / mb}M" : $"{size}" });
        return true;
    }

    /// <summary>Bytes in a size the way the emulator reads it: a number and one letter. It ignores the rest, as in "16GiB".</summary>
    private static long? ParseSize(string? text)
        => Regex.Match(text ?? "", @"^\s*([0-9]{1,15})([KMGT]?)", RegexOptions.IgnoreCase) is { Success: true } m
            ? long.Parse(m.Groups[1].Value) << (m.Groups[2].Value.ToUpperInvariant() switch { "K" => 10, "M" => 20, "G" => 30, "T" => 40, _ => 0 })
            : null;

    private (string Size, long Bytes) AtLeastSmallest(Avd avd, string size, long bytes)
    {
        if (bytes >= SmallestDisk || avd.ApiLevel is <= 23) return (size, bytes);
        _log.Info($"The emulator makes no disk smaller than 6 GB for this Android version, so '{avd.Name}' gets 6 GB.");
        return ("6G", SmallestDisk);
    }

    private bool Wipe(Avd avd, string size, long bytes)
    {
        (size, bytes) = AtLeastSmallest(avd, size, bytes);
        var dir = Path.GetDirectoryName(avd.ConfigPath)!;
        var files = DataFiles.Select(n => Path.Combine(dir, n)).Where(File.Exists).ToList();
        if (files.Find(IsInUse) is { } busy)
        {
            _log.Error($"'{avd.Name}' is running, or another program has {Path.GetFileName(busy)} open. Stop it and try again. Nothing was changed.");
            return false;
        }

        var snapshots = Path.Combine(dir, "snapshots");
        var old = files.Concat(Directory.Exists(snapshots) ? Directory.EnumerateFiles(snapshots, "*", SearchOption.AllDirectories) : Array.Empty<string>());
        // The emulator refuses to make a disk without 1.2 times its size free.
        var needed = (long)(bytes * 1.2);
        if (FreeSpace(dir) is { } free && free + old.Sum(SizeOnDisk) is var available && available < needed)
        {
            _log.Error($"A {size} disk needs {AvdService.Gigabytes(needed)} free, and there would only be {AvdService.Gigabytes(available)}. Nothing was changed.");
            return false;
        }

        // The old data is moved aside first, which can be undone, and deleted only once the new size is saved.
        var aside = Path.Combine(dir, WipedFolderPrefix + Guid.NewGuid().ToString("N"));
        var moved = new List<string>();
        try
        {
            Directory.CreateDirectory(aside);
            foreach (var path in Directory.Exists(snapshots) ? files.Append(snapshots) : files)
            {
                Move(path, Path.Combine(aside, Path.GetFileName(path)));
                moved.Add(path);
            }
            UpdateConfig(avd, new Dictionary<string, string> { [DiskSizeKey] = size });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var stuck = new List<string>();
            foreach (var path in moved)
                try { Move(Path.Combine(aside, Path.GetFileName(path)), path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { stuck.Add(Path.GetFileName(path)); }
            if (stuck.Count > 0)
            {
                _log.Error($"The wipe of '{avd.Name}' failed ({ex.Message}) and these couldn't be put back: {string.Join(", ", stuck)}. "
                         + $"Move them from {aside} to {dir} before you start this AVD, or its data is lost.");
                return false;
            }
            DeleteFolder(aside);
            _log.Error($"The wipe of '{avd.Name}' failed: {ex.Message} Its data was put back and nothing was changed.");
            return false;
        }

        var left = Directory.GetDirectories(dir, WipedFolderPrefix + "*").Where(d => !DeleteFolder(d)).ToList();
        if (left.Count > 0)
        {
            _log.Warning($"'{avd.Name}' starts empty with a {size} disk next time, but its old data couldn't be deleted and still takes up space. Delete by hand: {string.Join(", ", left)}");
            return false;
        }
        _log.Success($"'{avd.Name}' is wiped. It starts empty with a {size} disk next time.");
        return true;
    }

    private async Task<bool> GrowAsync(Avd avd, string size, long bytes, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(avd.ConfigPath)!;
        var image = Path.Combine(dir, "userdata-qemu.img");
        var overlay = image + ".qcow2";
        if (!File.Exists(image))
        {
            var left = Directory.GetDirectories(dir, WipedFolderPrefix + "*").ToList();
            if (File.Exists(overlay)) left.Add(overlay);
            if (left.Count > 0)
            {
                _log.Error($"'{avd.Name}' has no userdata-qemu.img, but there's still data in {string.Join(" and ", left)}. "
                         + "Put the missing files back first, or start over with Resize and wipe data. Nothing was changed.");
                return false;
            }
            (size, bytes) = AtLeastSmallest(avd, size, bytes);
            UpdateConfig(avd, new Dictionary<string, string> { [DiskSizeKey] = size });
            _log.Success($"'{avd.Name}' has no data yet. It gets a {size} disk the first time it starts.");
            return true;
        }

        var disk = File.Exists(overlay) ? overlay : image;
        if (IsInUse(disk))
        {
            _log.Error($"'{avd.Name}' is running, or another program has {Path.GetFileName(disk)} open. Stop it and try again. Nothing was changed.");
            return false;
        }
        var onlyBase = disk == image && IsExt4(image);
        if ((onlyBase ? new FileInfo(image).Length : await _qemu.VirtualSizeAsync(disk, ct)) is not { } current) return false;
        if (bytes < current)
        {
            _log.Error($"The disk of '{avd.Name}' is already {AvdService.Gigabytes(current)}. Making it smaller needs Resize and wipe data. Nothing was changed.");
            return false;
        }
        if (onlyBase)
        {
            if (FreeSpace(dir) is { } free && free < bytes - current)
            {
                _log.Error($"Growing the disk of '{avd.Name}' to {size} needs {AvdService.Gigabytes(bytes - current)} free, and there's only {AvdService.Gigabytes(free)}. Nothing was changed.");
                return false;
            }
            // With no overlay to lose, the emulator grows this file and the filesystem in it by itself.
            UpdateConfig(avd, new Dictionary<string, string> { [DiskSizeKey] = size });
            _log.Success($"The emulator grows the disk of '{avd.Name}' to {size} the next time it starts, and its data stays.");
            return true;
        }

        if (bytes > current)
        {
            var r = await _qemu.ResizeAsync(disk, size, ct);
            if (!r.Success)
            {
                _log.Error(r.Combined.Contains("has snapshots", StringComparison.OrdinalIgnoreCase)
                    ? $"'{avd.Name}' has saved snapshots (quick boot makes one), and its disk file can't grow while they exist. Use Resize and wipe data. Nothing was changed."
                    : "qemu-img resize failed: " + r.Combined.Trim());
                return false;
            }
            if (await _qemu.VirtualSizeAsync(disk, ct) is var after && after != bytes)
            {
                _log.Error($"qemu-img said it resized {Path.GetFileName(disk)}, but it isn't {size} now.");
                return false;
            }
        }
        // config.ini keeps the old size on purpose, and gets it back if something raised it before.
        if (KeepUsedDisk(dir)) _log.Info($"The disk size in config.ini of '{avd.Name}' is back to what Android has, or the emulator would have deleted its data.");
        _log.Warning($"The disk file of '{avd.Name}' has room for {size} now, but Android keeps its old partition size. Only Resize and wipe data gives Android the space.");
        return true;
    }

    /// <summary>The snapshots and data files that <see cref="ResizeDiskAsync"/> deletes with wipeData, for the confirmation.</summary>
    public static (List<string> Snapshots, List<string> Files) PreviewWipe(Avd avd)
    {
        var dir = Path.GetDirectoryName(avd.ConfigPath)!;
        var snapshotsDir = Path.Combine(dir, "snapshots");
        var snaps = Directory.Exists(snapshotsDir)
            ? Directory.EnumerateDirectories(snapshotsDir).Select(s => Path.GetFileName(s)).ToList()
            : new List<string>();
        var files = DataFiles.Select(n => new FileInfo(Path.Combine(dir, n))).Where(f => f.Exists)
            .Select(f => $"{f.Name} ({SizeOnDisk(f.FullName) / 1024 / 1024} MB)").ToList();
        return (snaps, files);
    }

    /// <summary>Free space on the drive that holds this folder, or null when Windows can't say.</summary>
    protected virtual long? FreeSpace(string folder) => SafeArchive.GetFreeSpace(folder);

    private static void Move(string from, string to)
    {
        if (File.Exists(from)) File.Move(from, to);
        else Directory.Move(from, to);
    }

    private static bool DeleteFolder(string folder)
    {
        try { Directory.Delete(folder, true); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>True while another program, such as an emulator, has the file open.</summary>
    public static bool IsInUse(string file)
    {
        try { using var _ = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None); return false; }
        catch (IOException) { return true; }
    }

    private static bool IsExt4(string image)
    {
        using var stream = File.OpenRead(image);
        stream.Position = 1080;
        return stream.ReadByte() == 0x53 && stream.ReadByte() == 0xEF;
    }

    /// <summary>What the file really takes up. A disk image is mostly holes, so its length says far more.</summary>
    private static long SizeOnDisk(string file)
    {
        var low = GetCompressedFileSizeW(file, out var high);
        return low == uint.MaxValue && Marshal.GetLastPInvokeError() != 0 ? 0 : ((long)high << 32) | low;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string fileName, out uint fileSizeHigh);
}
