using System.IO;
using System.IO.Compression;
using AndroidEmulatorPlus.Helpers;
using AndroidEmulatorPlus.Models;

namespace AndroidEmulatorPlus.Services;

/// <summary>
/// Roots one AVD with Magisk. rootAVD patches a copy of the system image's ramdisk, the copy is kept in the
/// AVD's folder, and every launch from the app starts the AVD with it (see <see cref="AvdRoot"/>).
/// </summary>
public class RootService
{
    // rootAVD.sh is fetched at this commit and only runs when its hash matches. Try a new one by hand before changing these.
    public const string RootAvdPinnedRef = "613caa44371f85e1a461bc030e07ddc2d71afe32";
    public const string RootAvdSha256 = "f69e5524b3fab04abd9ad8a1a6a9053e3b4244228b4194379069ed0b7c9df036";
    private const string RootAvdUrl = "https://gitlab.com/newbit/rootAVD/-/raw/" + RootAvdPinnedRef + "/rootAVD.sh";

    /// <summary>The Magisk release this app was tested with. Its hash is in known-hashes.json.</summary>
    public const string TestedMagisk = "v30.7";

    private static readonly TimeSpan PatchTimeout = TimeSpan.FromMinutes(10);

    private readonly SdkLocator _sdk;
    private readonly AdbService _adb;
    private readonly DownloadService _dl;
    private readonly LogService _log;
    private readonly EmulatorService _emu;
    private readonly HashVerificationService _hash;

    public RootService(SdkLocator sdk, AdbService adb, DownloadService dl, LogService log, EmulatorService emu, HashVerificationService hash)
    {
        _sdk = sdk;
        _adb = adb;
        _dl = dl;
        _log = log;
        _emu = emu;
        _hash = hash;
    }

    public string CacheRoot { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AndroidEmulatorPlus", "cache");
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>How long the emulator gets to shut down after the patch, and again after it's asked to stop.</summary>
    public TimeSpan ShutdownLimit { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>What a root run works with, checked before anything is downloaded or changed.</summary>
    public sealed record RootPlan(string Avd, string AvdDir, string Serial, string Ramdisk, string? Revision, string? ApiLevel, string Abi, string StockSha256)
    {
        public string Image => Path.GetDirectoryName(Ramdisk)!;
    }

    public sealed record MagiskApk(string Path, string Version, string Sha256);

    /// <summary>
    /// Starts the AVD if needed, patches its ramdisk, restarts it and asks for `su`. True when `su` answered as root.
    /// False means the AVD is patched and running, but Magisk hasn't let the shell in yet. Throws when it wasn't rooted.
    /// </summary>
    public async Task<bool> RootAsync(string avdName, DownloadService.MagiskAsset? newerMagisk, IProgress<string>? status,
        Action<string>? onOutput, IProgress<(long received, long? total)>? download, CancellationToken ct)
    {
        var bash = FindBash() ?? throw new InvalidOperationException("rootAVD needs Git Bash. Install Git for Windows, then try again.");
        await BootAsync(avdName, status, ct);
        await PlanAsync(avdName, ct);
        status?.Report("Getting rootAVD and Magisk…");
        var script = await RootAvdScriptAsync(ct);
        var magisk = await MagiskAsync(newerMagisk, download, ct);

        // Checked again, because by the end of a download another emulator can have this one's serial.
        var plan = await PlanAsync(avdName, ct);
        await PatchAsync(plan, bash, script, magisk, status, onOutput, ct);
        _log.Success($"'{avdName}' has its own ramdisk with Magisk {magisk.Version}. The system image wasn't changed.");

        await WaitForShutdownAsync(plan, status, ct);
        var emulator = await BootAsync(avdName, status, ct);
        status?.Report("Asking for root… If the emulator shows a request, choose Grant.");
        return await CheckRootAsync(emulator.Serial, attempts: 3, ct);
    }

    /// <summary>Works out what rooting this AVD would use. Throws, with the reason, when it can't be rooted as it is.</summary>
    public async Task<RootPlan> PlanAsync(string avdName, CancellationToken ct)
    {
        var dir = AvdDir(avdName);
        var ramdisk = AvdRoot.StockRamdisk(_sdk.SdkRoot, dir)
            ?? throw new InvalidOperationException($"The system image of '{avdName}' isn't installed, or has no ramdisk.img.");
        var stock = File.ReadAllBytes(ramdisk);
        if (AvdRoot.IsPatched(stock))
            throw new InvalidOperationException($"The system image of '{avdName}' already has Magisk in it, from an earlier version of this app or another tool, "
                + "so every AVD that uses it is rooted. Un-root it first. After that, only this AVD gets rooted.");

        var emulator = await _adb.EmulatorForAvdAsync(avdName, ct)
            ?? throw new InvalidOperationException($"'{avdName}' isn't running, and rootAVD patches through the running emulator. Start it first.");
        var props = AvdService.ParseIni(Path.Combine(Path.GetDirectoryName(ramdisk)!, "source.properties"));
        var api = props.GetValueOrDefault("AndroidVersion.ApiLevel");
        var abi = props.GetValueOrDefault("SystemImage.Abi");
        var answer = await _adb.ShellAsync(emulator.Serial, "getprop ro.build.version.sdk; getprop ro.product.cpu.abi", ct);
        if (answer.StdOut.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) is not [var runningApi, var runningAbi])
            throw new InvalidOperationException($"{emulator.Serial} didn't say which Android version it runs. Wait until it has started, then try again.");
        if ((api is not null && api.Split('.')[0] != runningApi) || (abi is not null && abi != runningAbi))
            throw new InvalidOperationException($"{emulator.Serial} runs API {runningApi} on {runningAbi}, but the installed system image of '{avdName}' is API {api} on {abi}. "
                + "Cold boot the AVD, then try again.");
        return new RootPlan(avdName, dir, emulator.Serial, ramdisk, props.GetValueOrDefault("Pkg.Revision"), api ?? runningApi, runningAbi, AvdRoot.Sha256(stock));
    }

    private async Task PatchAsync(RootPlan plan, string bash, string script, MagiskApk magisk, IProgress<string>? status, Action<string>? onOutput, CancellationToken ct)
    {
        using (var apk = ZipFile.OpenRead(magisk.Path))
            if (!apk.Entries.Any(e => e.FullName.StartsWith($"lib/{plan.Abi}/", StringComparison.Ordinal)))
                throw new InvalidOperationException($"Magisk {magisk.Version} doesn't run on {plan.Abi}, which '{plan.Avd}' uses.");

        // rootAVD runs in a folder of its own that stands in for the SDK. It overwrites the ramdisk it's given, installs
        // everything in Apps and runs what lies next to it, so it only gets these files.
        var stage = Path.Combine(CacheRoot, "root-" + Guid.NewGuid().ToString("N"));
        var ramdisk = Path.Combine(stage, "system-images", "ramdisk.img");
        var used = Path.Combine(stage, "Apps", "Magisk.apk");
        var tail = new Queue<string>();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ramdisk)!);
            Directory.CreateDirectory(Path.Combine(stage, "Apps"));
            File.Copy(plan.Ramdisk, ramdisk);
            File.Copy(script, Path.Combine(stage, "rootAVD.sh"));
            File.Copy(magisk.Path, Path.Combine(stage, "Magisk.zip"));

            status?.Report($"Patching with Magisk {magisk.Version} through {plan.Serial}…");
            int exit;
            try
            {
                exit = await ProcessRunner.StreamAsync(bash, new[] { "rootAVD.sh", "system-images/ramdisk.img" },
                    onLine: line =>
                    {
                        lock (tail) { tail.Enqueue(line); if (tail.Count > 8) tail.Dequeue(); }
                        onOutput?.Invoke(line);
                    },
                    workingDir: stage, extraEnv: RootAvdEnv(plan.Serial, stage), timeout: PatchTimeout, ct: ct);
            }
            catch (TimeoutException) { throw Failed($"rootAVD didn't finish within {PatchTimeout.TotalMinutes:0} minutes"); }

            // rootAVD exits with 0 after most failures, so the file it leaves behind decides.
            var patched = File.ReadAllBytes(ramdisk);
            if (exit != 0) throw Failed($"rootAVD stopped with exit code {exit}");
            if (!AvdRoot.IsPatched(patched)) throw Failed("rootAVD finished, but Magisk isn't in the ramdisk");
            // With internet in the emulator, rootAVD can fetch another Magisk, and it checks nothing.
            if (!File.Exists(used) || HashVerificationService.ComputeSha256(used) != magisk.Sha256)
                throw Failed($"rootAVD didn't use the Magisk {magisk.Version} that was checked");
            if (!AvdRoot.IsWhole(patched) || AvdRoot.IsGzip(patched) != AvdRoot.IsGzip(File.ReadAllBytes(plan.Ramdisk)))
                throw Failed("the patched ramdisk is damaged");

            Directory.CreateDirectory(AvdRoot.FolderOf(plan.AvdDir));
            // The emulator looks for the SIM and modem files next to the ramdisk it starts with.
            var modem = Path.Combine("data", "misc", "modem_simulator");
            if (Directory.Exists(Path.Combine(plan.Image, modem)))
                AvdService.CopyDirectory(Path.Combine(plan.Image, modem), Path.Combine(AvdRoot.FolderOf(plan.AvdDir), modem));
            var own = AvdRoot.RamdiskOf(plan.AvdDir);
            File.WriteAllBytes(own + ".new", patched);
            File.Move(own + ".new", own, overwrite: true);
            AvdRoot.Update(plan.AvdDir, _ => new RootReceipt
            {
                ChangedUtc = DateTime.UtcNow,
                Image = plan.Image,
                ImageRevision = plan.Revision,
                ApiLevel = plan.ApiLevel,
                Abi = plan.Abi,
                MagiskVersion = magisk.Version,
                MagiskSha256 = magisk.Sha256,
                RootAvdCommit = RootAvdPinnedRef,
                RootAvdSha256 = HashVerificationService.ComputeSha256(script),
                StockSha256 = plan.StockSha256,
                PatchedSha256 = AvdRoot.Sha256(patched),
            });
        }
        finally
        {
            try { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.Warning($"Couldn't delete the work folder {stage}: {ex.Message}"); }
        }

        InvalidOperationException Failed(string why)
        {
            // rootAVD installs the app it has in Apps, and that can be one it downloaded itself.
            var app = !File.Exists(used) ? ""
                : HashVerificationService.ComputeSha256(used) == magisk.Sha256 ? " The Magisk app may be installed in it now."
                : " rootAVD may have installed a Magisk app in it that wasn't checked, so remove that app in the emulator.";
            lock (tail) return new($"'{plan.Avd}' wasn't rooted: {why}. It still starts the way it did before.{app} The last lines of rootAVD:\n{string.Join("\n", tail)}");
        }
    }

    private Dictionary<string, string?> RootAvdEnv(string serial, string stage) => new()
    {
        ["ANDROID_HOME"] = stage.Replace('\\', '/'),
        ["ANDROID_SDK_ROOT"] = stage.Replace('\\', '/'),
        ["ANDROID_SERIAL"] = serial,
        ["MSYS_NO_PATHCONV"] = "1",
        ["MSYS2_ARG_CONV_EXCL"] = "*",
        ["PATH"] = Path.GetDirectoryName(_sdk.AdbExe) + ";" + Environment.GetEnvironmentVariable("PATH"),
    };

    /// <summary>The emulator that runs this AVD, started if it isn't running yet, once Android has booted.</summary>
    public async Task<Device> BootAsync(string avdName, IProgress<string>? status, CancellationToken ct)
    {
        var emulator = await _adb.EmulatorForAvdAsync(avdName, ct);
        if (emulator is null)
        {
            status?.Report($"Starting '{avdName}'…");
            if (!IsStarted(avdName)) _emu.Launch(avdName);
            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(3);
            while (emulator is null)
            {
                if (!IsStarted(avdName)) throw new InvalidOperationException($"The emulator for '{avdName}' stopped before Android was up.");
                if (DateTime.UtcNow > deadline) throw new InvalidOperationException($"'{avdName}' didn't show up in adb within 3 minutes.");
                await Task.Delay(Poll, ct);
                emulator = await _adb.EmulatorForAvdAsync(avdName, ct);
            }
        }
        status?.Report($"Waiting for '{avdName}' to finish booting…");
        if (!await _adb.WaitForBootAsync(emulator.Serial, TimeSpan.FromMinutes(3), ct))
            throw new InvalidOperationException($"'{avdName}' didn't finish booting within 3 minutes.");
        return emulator;
    }

    private bool IsStarted(string avdName) => _emu.RunningAvdNames.Contains(avdName, StringComparer.OrdinalIgnoreCase);

    /// <summary>rootAVD asks Android to shut down. A new launch only works once that emulator is really gone.</summary>
    private async Task WaitForShutdownAsync(RootPlan plan, IProgress<string>? status, CancellationToken ct)
    {
        status?.Report("Waiting for the emulator to shut down…");
        if (!await GoneWithinAsync(ShutdownLimit))
        {
            // Only ever this AVD's emulator. When it doesn't say its name, it's ended only if the app started it.
            if (await NameAsync() is { Length: > 0 }) await _adb.EmuKillAsync(plan.Serial, ct);
            else _emu.TryKill(plan.Avd);
            if (!await GoneWithinAsync(ShutdownLimit))
                throw new InvalidOperationException($"'{plan.Avd}' is patched, but its emulator won't shut down. Stop it yourself, start it again, then choose Verify.");
        }
        // An emulator that was killed leaves this behind for good, so it's only given a moment.
        var held = Path.Combine(plan.AvdDir, "hardware-qemu.ini.lock");
        for (var i = 0; i < 5 && Directory.Exists(held); i++) await Task.Delay(Poll, ct);

        async Task<bool> GoneWithinAsync(TimeSpan limit)
        {
            var deadline = DateTime.UtcNow + limit;
            while (IsStarted(plan.Avd) || await NameAsync() is not null)
            {
                if (DateTime.UtcNow > deadline) return false;
                await Task.Delay(Poll, ct);
            }
            return true;
        }

        // The AVD's name while its emulator has the serial, "" when whatever has it doesn't say, null once it's gone.
        async Task<string?> NameAsync()
        {
            if ((await _adb.ListDevicesAsync(ct)).All(d => d.Serial != plan.Serial)) return null;
            var name = await _adb.AvdNameForSerialAsync(plan.Serial, ct) ?? "";
            return name == "" || name.Equals(plan.Avd, StringComparison.OrdinalIgnoreCase) ? name : null;
        }
    }

    /// <summary>Asks `su` for root and notes the answer, with the boot it came from, in the AVD's receipt.</summary>
    public async Task<bool> CheckRootAsync(string serial, int attempts, CancellationToken ct)
    {
        ProcessResult r;
        bool rooted;
        for (var i = 1; ; i++)
        {
            r = await _adb.RootShellAsync(serial, "id", ct);
            rooted = r.Success && r.StdOut.Contains("uid=0");
            if (rooted || i >= attempts) break;
            await Task.Delay(Poll, ct);
        }

        if (await _adb.AvdNameForSerialAsync(serial, ct) is { } avd && AvdService.IsSafeAvdName(avd) && _sdk.AvdHome is not null)
        {
            var boot = (await _adb.ShellAsync(serial, "cat /proc/sys/kernel/random/boot_id", ct)).StdOut.Trim();
            var answer = r.Combined.Trim() is { Length: > 0 } text ? text[..Math.Min(text.Length, 300)] : $"no answer (exit code {r.ExitCode})";
            AvdRoot.Update(AvdDir(avd), receipt => receipt is null ? null : receipt with
            {
                Checks = receipt.Checks.Where(c => c.BootId != boot).TakeLast(9).Append(new RootCheck(DateTime.UtcNow, boot, rooted, answer)).ToList(),
            });
        }
        return rooted;
    }

    public string? MagiskVersionOf(string? avdName)
        => avdName is not null && AvdService.IsSafeAvdName(avdName) && _sdk.AvdHome is not null ? AvdRoot.Load(AvdDir(avdName))?.MagiskVersion : null;

    /// <summary>The newest Magisk release when it's newer than the tested one, otherwise null.</summary>
    public async Task<DownloadService.MagiskAsset?> FindNewerMagiskAsync(CancellationToken ct)
        => await _dl.LatestMagiskAsync(ct) is { } latest && MagiskNumber(latest.Tag) > MagiskNumber(TestedMagisk) ? latest : null;

    /// <summary>What's left to do in the emulator when `su` doesn't answer yet.</summary>
    public static string NextStep(string magiskVersion)
        => "Open the Magisk app in the emulator and let it finish its setup. If that closes the emulator, start it again. Then "
            + (MagiskNumber(magiskVersion) >= new Version(31, 1)
                ? "allow Shell on the app's Superuser tab and choose Verify. This Magisk version doesn't ask by itself."
                : "choose Verify, and Grant when Magisk asks.");

    private static Version MagiskNumber(string tag) => Version.TryParse(tag.TrimStart('v'), out var v) ? v : new Version(0, 0);

    /// <summary>Tells Magisk to always allow shell (uid 2000), so future adb calls don't trigger the dialog. False when it didn't take.</summary>
    public async Task<bool> PersistShellPolicyAsync(string serial, CancellationToken ct)
    {
        var r = await _adb.RootShellAsync(serial,
            "magisk --sqlite \"REPLACE INTO policies (uid, policy, until, logging, notification) VALUES (2000, 2, 0, 1, 1)\"",
            ct);
        if (!r.Success) _log.Warning("Magisk didn't save that the shell is always allowed, so it can ask again: " + r.Combined.Trim());
        return r.Success;
    }

    /// <summary>Removes the AVD's own patched ramdisk. False when it has none.</summary>
    public async Task<bool> UnrootAsync(string avdName, CancellationToken ct)
    {
        var dir = AvdDir(avdName);
        if (!File.Exists(AvdRoot.RamdiskOf(dir)) && AvdRoot.Load(dir) is not { PatchedSha256.Length: > 0 }) return false;
        if (IsStarted(avdName) || await _adb.EmulatorForAvdAsync(avdName, ct) is not null)
            throw new InvalidOperationException($"Stop '{avdName}' first. While it runs it stays rooted, and it would save that state for its next start.");
        File.Delete(AvdRoot.RamdiskOf(dir));
        AvdRoot.Update(dir, r => (r ?? new RootReceipt()) with { ChangedUtc = DateTime.UtcNow, PatchedSha256 = "", Checks = new() });
        return true;
    }

    /// <summary>
    /// A system image that an earlier version of this app (or rootAVD itself) patched in place, and the untouched copy to
    /// put back. Null when the image is stock. The backup is null when there's none that's stock.
    /// </summary>
    public (string Ramdisk, string? Backup)? PatchedSystemImage(string avdName)
    {
        if (AvdRoot.StockRamdisk(_sdk.SdkRoot, AvdDir(avdName)) is not { } ramdisk || !AvdRoot.IsPatched(File.ReadAllBytes(ramdisk))) return null;
        var backup = new[] { ramdisk + ".original", ramdisk + ".backup" }
            .FirstOrDefault(p => File.Exists(p) && File.ReadAllBytes(p) is var bytes && AvdRoot.IsWhole(bytes) && !AvdRoot.IsPatched(bytes));
        return (ramdisk, backup);
    }

    public void RestoreSystemImage(string ramdisk, string backup)
    {
        File.Copy(backup, ramdisk + ".new", overwrite: true);
        File.Move(ramdisk + ".new", ramdisk, overwrite: true);
        _log.Info($"Restored stock ramdisk from {Path.GetFileName(backup)}.");
    }

    private string AvdDir(string avdName)
    {
        if (!AvdService.IsSafeAvdName(avdName)) throw new InvalidOperationException("Invalid AVD name.");
        return Path.Combine(_sdk.AvdHome ?? throw new InvalidOperationException("The AVD folder wasn't found."), avdName + ".avd");
    }

    /// <summary>rootAVD.sh at the pinned commit.</summary>
    protected virtual async Task<string> RootAvdScriptAsync(CancellationToken ct)
    {
        var path = Path.Combine(CacheRoot, $"rootAVD-{RootAvdPinnedRef[..7]}.sh");
        await FetchAsync(RootAvdUrl, path, RootAvdSha256, null, ct);
        return path;
    }

    /// <summary>The tested Magisk, or the newer one the user picked.</summary>
    protected virtual async Task<MagiskApk> MagiskAsync(DownloadService.MagiskAsset? newer, IProgress<(long received, long? total)>? download, CancellationToken ct)
    {
        var version = newer?.Tag ?? TestedMagisk;
        var url = newer?.Url ?? $"https://github.com/topjohnwu/Magisk/releases/download/{version}/Magisk-{version}.apk";
        var name = Path.GetFileName(new Uri(url).LocalPath);
        var sha = _hash.ExpectedMagisk(name) ?? newer?.GitHubDigestSha256
            ?? throw new InvalidOperationException($"GitHub lists no SHA-256 for {name}, so the download couldn't be checked. Use {TestedMagisk}.");
        var path = Path.Combine(CacheRoot, name);
        await FetchAsync(url, path, sha, download, ct);
        return new MagiskApk(path, version, sha);
    }

    /// <summary>Downloads a file unless the cached copy has the right hash. A file with a wrong hash never stays.</summary>
    protected async Task FetchAsync(string url, string path, string sha256, IProgress<(long received, long? total)>? progress, CancellationToken ct)
    {
        if (File.Exists(path) && HashVerificationService.ComputeSha256(path) == sha256) return;
        await DownloadAsync(url, path, progress, ct);
        var actual = HashVerificationService.ComputeSha256(path);
        if (actual == sha256) return;
        File.Delete(path);
        throw new InvalidOperationException($"{Path.GetFileName(path)} was deleted because it isn't the expected file (SHA-256 {actual}, expected {sha256}). Nothing was run.");
    }

    protected virtual Task DownloadAsync(string url, string path, IProgress<(long received, long? total)>? progress, CancellationToken ct)
        => _dl.DownloadAsync(url, path, progress, ct);

    protected virtual string? FindBash()
    {
        var candidates = new[]
        {
            @"C:\Program Files\Git\bin\bash.exe",
            @"C:\Program Files (x86)\Git\bin\bash.exe",
            @"C:\Program Files\Git\usr\bin\bash.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Git\bin\bash.exe"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }
}
