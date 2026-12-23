using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace AndroidEmulatorPlus.Services;

/// <summary>Size and shape limits every archive has to pass before anything is written to disk.</summary>
public sealed record ArchiveLimits(
    int MaxEntries = 20_000,
    long MaxEntryBytes = 8L * 1024 * 1024 * 1024,
    long MaxTotalBytes = 32L * 1024 * 1024 * 1024,
    double MaxCompressionRatio = 1_000d,
    long FreeSpaceReserveBytes = 64L * 1024 * 1024)
{
    public static ArchiveLimits Default { get; } = new();

    /// <summary>
    /// For an app-data export: a ZIP around one TAR, which <see cref="SafeArchive.InspectTar"/> checks by itself.
    /// The TAR can hold 32 GB plus its headers, and empty databases compress as far as ZIP goes (about 1,030 times).
    /// </summary>
    public static ArchiveLimits AppData { get; } = new(
        MaxEntries: 16, MaxEntryBytes: 36L * 1024 * 1024 * 1024, MaxTotalBytes: 36L * 1024 * 1024 * 1024, MaxCompressionRatio: 1_100d);
}

public sealed record ArchiveInspection(bool Ok, string Detail, int EntryCount = 0, long TotalBytes = 0);

/// <summary>Raised when an archive breaks the policy. Nothing has been left on disk.</summary>
public sealed class ArchiveRejectedException : InvalidOperationException
{
    public ArchiveRejectedException(string detail, Exception? inner = null) : base(detail, inner) { }
}

/// <summary>
/// The one place archives are inspected and unpacked. Every archive is checked in full
/// first, then unpacked into a fresh staging folder next to its destination, and the
/// staging folder is renamed into place only once every entry has been written. A failure
/// at any point removes the staging folder and leaves the destination untouched.
/// </summary>
public static class SafeArchive
{
    private const int UnixTypeMask = 0xF000;
    private const int UnixDirectory = 0x4000;
    private const int UnixRegularFile = 0x8000;
    private const long RatioCheckFloorBytes = 1024 * 1024;

    /// <summary>Folders <see cref="DeviceRestore"/> keeps inside an app's folder while it swaps data.</summary>
    internal const string DeviceStagingPrefix = ".aep-";

    /// <summary>Checks a ZIP's directory against the policy without writing anything.</summary>
    /// <param name="unpackedOnDevice">
    /// True when Android unpacks it, where names differ by case and Windows' reserved names are fine.
    /// </param>
    public static ArchiveInspection InspectZip(string zipPath, ArchiveLimits? limits = null, bool unpackedOnDevice = false)
    {
        limits ??= ArchiveLimits.Default;
        if (limits.MaxEntries <= 0) return Reject("entry limit must be positive");
        if (limits.MaxEntryBytes <= 0 || limits.MaxTotalBytes <= 0) return Reject("size limits must be positive");

        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            return InspectZip(zip, limits, unpackedOnDevice);
        }
        catch (Exception ex)
        {
            return Reject(ex.Message);
        }
    }

    private static ArchiveInspection InspectZip(ZipArchive zip, ArchiveLimits limits, bool unpackedOnDevice = false)
    {
        if (zip.Entries.Count == 0) return Reject("archive is empty");
        if (zip.Entries.Count > limits.MaxEntries)
            return Reject($"archive has too many entries ({zip.Entries.Count} > {limits.MaxEntries})");

        var paths = new PathSet(unpackedOnDevice ? StringComparer.Ordinal : null);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            if (!TryNormalizePath(entry.FullName, out var path, out var isDirectory, out var detail, !unpackedOnDevice))
                return Reject(detail);

            var unixType = (entry.ExternalAttributes >> 16) & UnixTypeMask;
            if (unixType is not (0 or UnixDirectory or UnixRegularFile)
                || ((FileAttributes)(entry.ExternalAttributes & 0xFFFF)).HasFlag(FileAttributes.ReparsePoint))
                return Reject($"link or special file '{entry.FullName}'");

            if (!paths.TryAdd(path, isDirectory, out detail)) return Reject($"{detail} '{entry.FullName}'");

            if (entry.Length < 0 || entry.CompressedLength < 0)
                return Reject($"invalid size metadata for '{entry.FullName}'");
            if (entry.Length > limits.MaxEntryBytes)
                return Reject($"entry '{entry.FullName}' is too large");
            if (entry.Length > 0 && entry.CompressedLength == 0)
                return Reject($"entry '{entry.FullName}' has impossible compression metadata");
            if (entry.Length > RatioCheckFloorBytes
                && entry.Length / (double)entry.CompressedLength > limits.MaxCompressionRatio)
                return Reject($"entry '{entry.FullName}' compression ratio is too high");

            if (entry.Length > limits.MaxTotalBytes - total) return Reject("archive uncompressed size exceeds limit");
            total += entry.Length;
        }

        return new ArchiveInspection(true, "ok", zip.Entries.Count, total);
    }

    /// <summary>
    /// Checks a data TAR: every entry must be a plain file or folder under <paramref name="requiredRoot"/>.
    /// The TAR itself is unpacked on the device, never on this PC, so its headers are read here the way
    /// Android's tar (toybox) reads them. Anything another reader could take for something else is refused.
    /// </summary>
    public static ArchiveInspection InspectTar(string tarPath, string requiredRoot, ArchiveLimits? limits = null)
    {
        // App data can hold far more small files than a bundle, so only the byte limits carry over.
        limits ??= ArchiveLimits.Default with { MaxEntries = 2_000_000 };
        try
        {
            using var stream = File.OpenRead(tarPath);
            var paths = new PathSet(StringComparer.Ordinal);
            var header = new byte[TarBlock];
            string? longName = null;
            var linkField = false;
            var count = 0;
            long total = 0;
            while (true)
            {
                if (stream.Length - stream.Position < TarBlock) return Refuse("archive is cut off");
                stream.ReadExactly(header);
                if (header[0] == 0)
                {
                    if (header.AsSpan().ContainsAnyExcept((byte)0)) return Refuse("entry without a name");
                    if (count == 0) return Refuse("tar is empty");
                    // Android's tar stops at the second empty block, so nothing may follow the first.
                    return HoldsOnlyZeros(stream)
                        ? new ArchiveInspection(true, "ok", count, total)
                        : Refuse("data after the end of the archive");
                }

                var type = (char)header[156];
                // With "ustar" formats this is the start of a long path. Android reads it in every format.
                var prefix = TarText(header.AsSpan(345, 155));
                var name = longName ?? (prefix.Length > 0 ? prefix + "/" : "") + TarText(header.AsSpan(0, 100));
                if (!header.AsSpan(257, 5).SequenceEqual("ustar"u8)
                    || !TryReadOctal(header.AsSpan(148, 8), out var checksum) || checksum != TarChecksum(header))
                    return Refuse($"damaged or unsupported header at '{name}'");
                if (!TryReadOctal(header.AsSpan(124, 12), out var size) || size > limits.MaxEntryBytes)
                    return Refuse($"entry '{name}' is too large");
                var next = stream.Position + (size + TarBlock - 1) / TarBlock * TarBlock;
                if (next > stream.Length) return Refuse("archive is cut off");

                if (type is 'x' or 'L')
                {
                    if (size > MaxTarNameBytes) return Refuse($"the extra header at '{name}' is too large");
                    var data = new byte[size];
                    stream.ReadExactly(data);
                    var found = TarText(data);
                    if (type == 'x' && !TryReadPax(data, out found, ref linkField, out var problem)) return Refuse(problem);
                    if (longName is not null && found is not null) return Refuse($"two names for one entry at '{name}'");
                    longName ??= found;
                    stream.Position = next;
                    continue;
                }

                if (++count > limits.MaxEntries) return Refuse($"archive has too many entries (> {limits.MaxEntries})");
                var isFolder = type == '5';
                if (!isFolder && type is not ('0' or '\0' or '7'))
                    return Refuse($"unsupported unsafe entry type {(TarEntryType)type} at '{name}'");
                // Android makes a link of any entry that names a target, and reads its data as more headers.
                if (linkField || header[157] != 0) return Refuse($"link target in a plain entry at '{name}'");
                if (isFolder && size != 0) return Refuse($"folder with contents of its own at '{name}'");

                if (!TryNormalizePath(name, out var path, out var endsInSlash, out var detail, windowsNames: false))
                    return Refuse(detail);
                if (endsInSlash && !isFolder) return Refuse($"file with a folder's name at '{name}'");
                if (!path.Equals(requiredRoot, StringComparison.Ordinal)
                    && !path.StartsWith(requiredRoot + "/", StringComparison.Ordinal))
                    return Refuse($"entry '{name}' is outside package '{requiredRoot}'");
                if (path.StartsWith($"{requiredRoot}/{DeviceStagingPrefix}", StringComparison.Ordinal))
                    return Refuse("it holds an unfinished restore; run that restore again first");

                if (!paths.TryAdd(path, isFolder, out detail)) return Refuse($"{detail} '{name}'");
                if (size > limits.MaxTotalBytes - total) return Refuse("archive uncompressed size exceeds limit");
                total += size;
                longName = null;
                stream.Position = next;
            }
        }
        catch (Exception ex)
        {
            return Reject(ex.Message);
        }

        // Names are kept byte for byte as Latin-1, so two of them never turn into the same text.
        static ArchiveInspection Refuse(string detail) => Reject(Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(detail)));
    }

    private const int TarBlock = 512;
    private const int MaxTarNameBytes = 64 * 1024;

    /// <summary>The fields that only describe an entry. Any other could change what Android's tar does with it.</summary>
    private static readonly HashSet<string> PlainPaxFields = new(StringComparer.Ordinal)
        { "path", "mtime", "atime", "ctime", "uid", "gid", "uname", "gname", "comment" };

    /// <summary>Reads "LENGTH NAME=VALUE" records. <paramref name="path"/> is null when they don't name the entry.</summary>
    private static bool TryReadPax(byte[] data, out string? path, ref bool linkField, out string problem)
    {
        path = null;
        problem = "damaged extra header";
        for (var at = 0; at < data.Length;)
        {
            var rest = data.AsSpan(at);
            var space = rest.IndexOf((byte)' ');
            if (space <= 0 || !int.TryParse(rest[..space], NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                || length <= space + 1 || length > rest.Length || rest[length - 1] != '\n') return false;
            var record = rest[(space + 1)..(length - 1)];
            var equals = record.IndexOf((byte)'=');
            if (equals <= 0 || record.Contains((byte)0)) return false;

            var field = Encoding.Latin1.GetString(record[..equals]);
            if (field == "linkpath") linkField = true;
            else if (!PlainPaxFields.Contains(field))
            {
                problem = $"unsupported '{field}' field";
                return false;
            }
            else if (field == "path")
            {
                if (path is not null) return false;
                path = Encoding.Latin1.GetString(record[(equals + 1)..]);
            }
            at += length;
        }
        return true;
    }

    private static string TarText(ReadOnlySpan<byte> field)
    {
        var end = field.IndexOf((byte)0);
        return Encoding.Latin1.GetString(end < 0 ? field : field[..end]);
    }

    /// <summary>An empty field is 0. False for anything but plain octal digits, such as the binary form for files over 8 GB.</summary>
    private static bool TryReadOctal(ReadOnlySpan<byte> field, out long value)
    {
        value = 0;
        // Android stops at the first NUL, so one in front of the digits isn't padding: it makes the field 0.
        var digits = field.TrimStart((byte)' ').TrimEnd(" \0"u8);
        foreach (var digit in digits)
        {
            if (digit is < (byte)'0' or > (byte)'7') return false;
            value = value * 8 + (digit - '0');
        }
        return true;
    }

    private static long TarChecksum(ReadOnlySpan<byte> header)
    {
        // The checksum's own field counts as spaces.
        long sum = 8 * ' ';
        for (var i = 0; i < header.Length; i++)
            if (i is < 148 or >= 156) sum += header[i];
        return sum;
    }

    private static bool HoldsOnlyZeros(Stream rest)
    {
        var buffer = new byte[81920];
        int read;
        while ((read = rest.Read(buffer)) > 0)
            if (buffer.AsSpan(0, read).ContainsAnyExcept((byte)0)) return false;
        return true;
    }

    /// <summary>
    /// Inspects <paramref name="zipPath"/>, unpacks it into a staging folder beside
    /// <paramref name="destination"/> and renames that into place. The destination must not exist yet.
    /// </summary>
    /// <param name="freeSpace">Free bytes on the destination's drive; tests replace it.</param>
    public static ArchiveInspection ExtractZip(
        string zipPath,
        string destination,
        ArchiveLimits? limits = null,
        Func<string, long?>? freeSpace = null,
        CancellationToken ct = default)
    {
        limits ??= ArchiveLimits.Default;
        destination = Path.GetFullPath(destination);
        var parent = Path.GetDirectoryName(destination)
            ?? throw new ArgumentException("The destination needs a parent folder.", nameof(destination));
        if (Path.Exists(destination)) throw RejectedEarly($"destination already exists: {destination}");

        FileStream file;
        ZipArchive zip;
        try
        {
            // One handle for the check and the unpack, so the file can't be swapped in between.
            file = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            try { zip = new ZipArchive(file, ZipArchiveMode.Read); }
            catch { file.Dispose(); throw; }
        }
        catch (Exception ex) { throw RejectedEarly(ex.Message, ex); }

        using (file)
        using (zip)
        {
            var inspection = InspectZip(zip, limits);
            if (!inspection.Ok) throw RejectedEarly(inspection.Detail);

            Directory.CreateDirectory(parent);
            var free = (freeSpace ?? GetFreeSpace)(parent);
            if (free is { } available && inspection.TotalBytes + limits.FreeSpaceReserveBytes > available)
                throw RejectedEarly(
                    $"not enough free space: needs {ToMb(inspection.TotalBytes + limits.FreeSpaceReserveBytes)} MB, {ToMb(available)} MB available");

            var staging = Path.Combine(parent, $".aep-staging-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(staging);
                foreach (var entry in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    WriteEntry(entry, staging, ct);
                }
                Directory.Move(staging, destination);
            }
            catch (Exception ex)
            {
                DeleteQuietly(staging);
                if (ex is OperationCanceledException) throw;
                throw new ArchiveRejectedException($"extraction failed, nothing was kept: {ex.Message}", ex);
            }
            return inspection;
        }
    }

    /// <summary>
    /// Puts <paramref name="source"/> where <paramref name="destination"/> is. The old folder waits in
    /// <paramref name="parked"/> and goes back if the new one can't be moved in. All three share a drive.
    /// </summary>
    public static void ReplaceFolder(string source, string destination, string parked)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        var hadOld = Directory.Exists(destination);
        if (hadOld) Directory.Move(destination, parked);
        try { Directory.Move(source, destination); }
        catch
        {
            if (hadOld) Directory.Move(parked, destination);
            throw;
        }
        if (hadOld) DeleteQuietly(parked);
    }

    private static ArchiveRejectedException RejectedEarly(string detail, Exception? inner = null)
        => new($"rejected before extraction: {detail}", inner);

    private static void WriteEntry(ZipArchiveEntry entry, string staging, CancellationToken ct)
    {
        if (!TryNormalizePath(entry.FullName, out var path, out var isDirectory, out var detail))
            throw new ArchiveRejectedException(detail);
        var target = Path.GetFullPath(Path.Combine(staging, path.Replace('/', Path.DirectorySeparatorChar)));
        if (!target.StartsWith(staging + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArchiveRejectedException($"path traversal entry '{entry.FullName}'");

        if (isDirectory)
        {
            Directory.CreateDirectory(target);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var input = entry.Open();
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        long written = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            written += read;
            // The directory can understate a size, so the real byte count is held to it.
            if (written > entry.Length) throw new ArchiveRejectedException($"entry '{entry.FullName}' is larger than it declares");
            output.Write(buffer, 0, read);
        }
        if (written != entry.Length) throw new ArchiveRejectedException($"entry '{entry.FullName}' is truncated");
    }

    /// <summary>Turns an entry name into a clean relative path, or explains why it can't be one.</summary>
    private static bool TryNormalizePath(string name, out string path, out bool isDirectory, out string detail, bool windowsNames = true)
    {
        path = "";
        detail = "";
        var slashed = windowsNames ? name.Replace('\\', '/') : name;
        isDirectory = slashed.EndsWith('/');
        if (string.IsNullOrWhiteSpace(slashed))
        {
            detail = "empty entry name";
            return false;
        }
        if (slashed.StartsWith('/') || slashed.Contains('\0')
            || (windowsNames && (slashed.Length > 1 && slashed[1] == ':' || Path.IsPathRooted(slashed))))
        {
            detail = $"absolute or invalid path '{name}'";
            return false;
        }

        var parts = slashed.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(static p => p != ".").ToArray();
        if (parts.Contains("..") || slashed.Replace('\\', '/').Split('/').Contains(".."))
        {
            detail = $"path traversal entry '{name}'";
            return false;
        }
        if (parts.Length == 0)
        {
            detail = "empty entry name";
            return false;
        }
        if (windowsNames && parts.FirstOrDefault(static p => !IsPlainWindowsName(p)) is { } bad)
        {
            detail = $"name Windows can't store safely '{bad}' in '{name}'";
            return false;
        }
        path = string.Join('/', parts);
        return true;
    }

    /// <summary>
    /// Windows drops trailing dots and spaces, treats a colon as an alternate stream and sends
    /// names like NUL to a device, so any of those could land somewhere other than its own name.
    /// </summary>
    private static bool IsPlainWindowsName(string part)
    {
        if (part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        var stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            && !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                 && char.IsDigit(stem[3]));
    }

    public static long? GetFreeSpace(string folder)
    {
        try
        {
            // The folder itself is asked, because a junction in its path can lead to another drive than its letter says.
            var path = Path.GetFullPath(folder);
            while (!Directory.Exists(path))
                if (Path.GetDirectoryName(path) is { } parent) path = parent;
                else return null;
            return GetDiskFreeSpaceExW(path, out var free, out _, out _) ? free : null;
        }
        catch { return null; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string folder, out long freeToCaller, out long total, out long free);

    private static void DeleteQuietly(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch { }
    }

    private static long ToMb(long bytes) => bytes / 1024 / 1024;

    private static ArchiveInspection Reject(string detail) => new(false, detail);

    /// <summary>Spots two entries that would land on the same path, or a file used as a folder.</summary>
    private sealed class PathSet
    {
        private readonly HashSet<string> _files;
        private readonly HashSet<string> _folders;

        public PathSet(StringComparer? comparer = null)
        {
            _files = new HashSet<string>(comparer ?? StringComparer.OrdinalIgnoreCase);
            _folders = new HashSet<string>(comparer ?? StringComparer.OrdinalIgnoreCase);
        }

        public bool TryAdd(string path, bool isDirectory, out string detail)
        {
            detail = "duplicate entry";
            if (_files.Contains(path)) return false;
            if (isDirectory) _folders.Add(path);
            else if (_folders.Contains(path) || !_files.Add(path)) return false;

            for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
            {
                var parent = path[..slash];
                if (_files.Contains(parent))
                {
                    detail = "file used as a folder by";
                    return false;
                }
                if (!_folders.Add(parent)) break;
            }
            return true;
        }
    }
}
