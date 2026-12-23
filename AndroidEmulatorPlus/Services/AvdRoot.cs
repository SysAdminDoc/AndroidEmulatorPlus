using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AndroidEmulatorPlus.Services;

/// <summary>One look at whether `su` gives root, tied to the boot it was asked in.</summary>
public sealed record RootCheck(DateTime AtUtc, string BootId, bool Rooted, string Answer);

/// <summary>How an AVD was rooted, and what `su` has answered since.</summary>
public sealed record RootReceipt
{
    /// <summary>When the AVD was last rooted or un-rooted.</summary>
    public DateTime ChangedUtc { get; init; }
    public string Image { get; init; } = "";
    public string? ImageRevision { get; init; }
    public string? ApiLevel { get; init; }
    public string Abi { get; init; } = "";
    public string MagiskVersion { get; init; } = "";
    public string MagiskSha256 { get; init; } = "";
    public string RootAvdCommit { get; init; } = "";
    public string RootAvdSha256 { get; init; } = "";
    public string StockSha256 { get; init; } = "";
    public string PatchedSha256 { get; init; } = "";
    public List<RootCheck> Checks { get; init; } = new();
}

/// <summary>
/// The `magisk` folder inside an AVD: its own patched ramdisk and the receipt. The SDK's system image,
/// which other AVDs share, is never changed.
/// </summary>
public static class AvdRoot
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string FolderOf(string avdDir) => Path.Combine(avdDir, "magisk");
    public static string RamdiskOf(string avdDir) => Path.Combine(FolderOf(avdDir), "ramdisk.img");
    private static string ReceiptOf(string avdDir) => Path.Combine(FolderOf(avdDir), "receipt.json");

    public static RootReceipt? Load(string avdDir)
    {
        try { return File.Exists(ReceiptOf(avdDir)) ? JsonSerializer.Deserialize<RootReceipt>(File.ReadAllText(ReceiptOf(avdDir))) : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>Changes the receipt. The change gets null when there's none yet, and answers null to leave it alone.</summary>
    public static void Update(string avdDir, Func<RootReceipt?, RootReceipt?> change)
    {
        // The Root page checks `su` on its own while a root run writes here.
        lock (Json)
        {
            if (change(Load(avdDir)) is not { } receipt) return;
            Directory.CreateDirectory(FolderOf(avdDir));
            var fresh = ReceiptOf(avdDir) + ".new";
            File.WriteAllText(fresh, JsonSerializer.Serialize(receipt, Json));
            File.Move(fresh, ReceiptOf(avdDir), overwrite: true);
        }
    }

    /// <summary>The ramdisk of the system image this AVD uses, in the SDK. Null when the image isn't installed.</summary>
    public static string? StockRamdisk(string? sdkRoot, string avdDir)
    {
        var image = AvdService.ParseIni(Path.Combine(avdDir, "config.ini")).GetValueOrDefault("image.sysdir.1");
        if (sdkRoot is null || string.IsNullOrWhiteSpace(image)) return null;
        var path = Path.Combine(sdkRoot, image.Replace('/', Path.DirectorySeparatorChar), "ramdisk.img");
        return File.Exists(path) ? path : null;
    }

    public static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>True when Magisk is in this ramdisk. Magisk writes its settings there, and no stock image has them.</summary>
    public static bool IsPatched(byte[] ramdisk)
    {
        if (IsGzip(ramdisk))
        {
            using var plain = new MemoryStream();
            try { using var gzip = new GZipStream(new MemoryStream(ramdisk), CompressionMode.Decompress); gzip.CopyTo(plain); }
            catch (InvalidDataException) { return false; }
            ramdisk = plain.ToArray();
        }
        // LZ4 keeps the first copy of any text readable, so newer images need no unpacking.
        return ramdisk.AsSpan().IndexOf("KEEPVERITY="u8) >= 0;
    }

    /// <summary>False when the file is cut off or isn't packed the way the emulator's kernels expect (gzip or LZ4 legacy).</summary>
    public static bool IsWhole(byte[] ramdisk)
    {
        if (IsGzip(ramdisk)) return IsWholeGzip(ramdisk);
        const uint lz4 = 0x184C2102;
        if (ramdisk.Length < 8 || BitConverter.ToUInt32(ramdisk) != lz4) return false;
        long at = 4;
        while (at + 4 <= ramdisk.Length)
        {
            var size = BitConverter.ToUInt32(ramdisk, (int)at);
            at += size == lz4 ? 4 : 4L + size;
        }
        return at == ramdisk.Length;
    }

    /// <summary>
    /// .NET doesn't complain about a gzip file that just ends, so its length record is compared. Android 11's ramdisks are
    /// two gzip files joined together, and each has a record of its own.
    /// </summary>
    private static bool IsWholeGzip(byte[] file)
    {
        for (int start = 0, end = 0; end < file.Length;)
        {
            // The next file starts with the same three bytes. Packed data can hold them by chance too, so then look further.
            var next = file.AsSpan(end + 3).IndexOf<byte>([0x1F, 0x8B, 0x08]);
            end = next < 0 ? file.Length : end + 3 + next;
            if (IsOne(start, end)) start = end;
            else if (end == file.Length) return false;
        }
        return true;

        bool IsOne(int start, int end)
        {
            if (end - start <= 18) return false;
            using var plain = new MemoryStream();
            try { using var gzip = new GZipStream(new MemoryStream(file, start, end - start), CompressionMode.Decompress); gzip.CopyTo(plain); }
            catch (InvalidDataException) { return false; }
            return BitConverter.ToUInt32(file, end - 4) == (uint)plain.Length;
        }
    }

    public static bool IsGzip(byte[] ramdisk) => ramdisk.Length > 2 && ramdisk[0] == 0x1F && ramdisk[1] == 0x8B;

    /// <summary>What a launch needs so this AVD starts the way it was last rooted or un-rooted.</summary>
    /// <param name="Ramdisk">The AVD's own ramdisk, or null for the system image's.</param>
    /// <param name="ColdBoot">The quick boot snapshot was saved with another ramdisk, so loading it would undo the change.</param>
    /// <param name="Outdated">The AVD was rooted, but its ramdisk is gone or damaged, or its system image has changed since.</param>
    public sealed record LaunchNeeds(string? Ramdisk, bool ColdBoot, bool Outdated);

    public static LaunchNeeds ForLaunch(string? sdkRoot, string avdDir)
    {
        var own = RamdiskOf(avdDir);
        var receipt = Load(avdDir);
        var wasRooted = File.Exists(own) || receipt is { PatchedSha256.Length: > 0 };
        var current = File.Exists(own) && receipt is not null && StockRamdisk(sdkRoot, avdDir) is { } stock
            && Sha256(File.ReadAllBytes(stock)) == receipt.StockSha256 && Sha256(File.ReadAllBytes(own)) == receipt.PatchedSha256;
        return new(current ? own : null, HasOtherSnapshot(avdDir, rooted: current), wasRooted && !current);
    }

    /// <summary>True when the quick boot snapshot was saved with another ramdisk than this start uses.</summary>
    private static bool HasOtherSnapshot(string avdDir, bool rooted)
    {
        var snapshot = Path.Combine(avdDir, "snapshots", "default_boot", "snapshot.pb");
        if (!File.Exists(snapshot)) return false;
        // When it can't be told, an AVD that was never rooted keeps its quick boot.
        if (RamdiskIn(snapshot) is not { } saved) return Directory.Exists(FolderOf(avdDir));
        if (string.Equals(Path.GetFullPath(saved.Path), Path.GetFullPath(RamdiskOf(avdDir)), StringComparison.OrdinalIgnoreCase) != rooted) return true;
        var now = new FileInfo(saved.Path);
        return now.Exists && (now.Length != saved.Size || new DateTimeOffset(now.LastWriteTimeUtc).ToUnixTimeSeconds() != saved.Modified);
    }

    /// <summary>
    /// The ramdisk a snapshot was saved with. The emulator lists the images in snapshot.pb, a protobuf file: field 3 is an
    /// image, with its type (7 is the ramdisk), path, size and time in fields 1, 2, 4 and 5.
    /// </summary>
    private static (string Path, long Size, long Modified)? RamdiskIn(string snapshot)
    {
        try
        {
            foreach (var entry in ReadProtobuf(File.ReadAllBytes(snapshot)).Where(f => f.Field == 3))
            {
                var image = ReadProtobuf(entry.Bytes).ToLookup(f => f.Field);
                if (image[1].FirstOrDefault().Number != 7) continue;
                var path = Encoding.UTF8.GetString(image[2].FirstOrDefault().Bytes ?? []);
                if (path.Length == 0 || path.Contains('\0')) return null;
                return (path, image[4].FirstOrDefault().Number, image[5].FirstOrDefault().Number);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static IEnumerable<(int Field, long Number, byte[] Bytes)> ReadProtobuf(byte[] data)
    {
        var at = 0;
        while (at < data.Length)
        {
            var key = ReadNumber();
            var field = (int)(key >> 3);
            switch (key & 7)
            {
                case 0: yield return (field, ReadNumber(), []); break;
                case 1: at += 8; break;
                case 2:
                    var length = ReadNumber();
                    if (length < 0 || length > data.Length - at) throw new InvalidDataException();
                    yield return (field, 0, data[at..(at + (int)length)]);
                    at += (int)length;
                    break;
                case 5: at += 4; break;
                default: throw new InvalidDataException();
            }
        }

        long ReadNumber()
        {
            long number = 0;
            for (var shift = 0; shift < 64 && at < data.Length; shift += 7)
            {
                var part = data[at++];
                number |= (long)(part & 127) << shift;
                if (part < 128) return number;
            }
            throw new InvalidDataException();
        }
    }
}
