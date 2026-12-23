using System.IO;
using System.Text.RegularExpressions;
using AndroidEmulatorPlus.Helpers;
using AndroidEmulatorPlus.Models;

namespace AndroidEmulatorPlus.Services;

/// <summary>List, parse, edit AVDs on disk; create/delete via avdmanager.</summary>
public class AvdService
{
    private readonly SdkLocator _sdk;
    private readonly LogService _log;

    public AvdService(SdkLocator sdk, LogService log)
    {
        _sdk = sdk;
        _log = log;
    }

    public static bool IsSafeAvdName(string value)
        => !string.IsNullOrWhiteSpace(value)
           && value.Length <= 128
           && Regex.IsMatch(value, @"^[A-Za-z0-9._-]+$");

    /// <summary>True when an AVD, or a leftover AVD folder, already uses this name.</summary>
    public bool IsNameTaken(string name)
        => IsSafeAvdName(name) && _sdk.AvdHome is { } home
           && (File.Exists(Path.Combine(home, name + ".ini")) || Directory.Exists(Path.Combine(home, name + ".avd")));

    public List<Avd> List()
    {
        var list = new List<Avd>();
        if (_sdk.AvdHome is null || !Directory.Exists(_sdk.AvdHome)) return list;

        foreach (var ini in Directory.GetFiles(_sdk.AvdHome, "*.ini"))
        {
            var name = Path.GetFileNameWithoutExtension(ini);
            if (!IsSafeAvdName(name)) continue;
            var avdDir = Path.Combine(_sdk.AvdHome, name + ".avd");
            var configPath = Path.Combine(avdDir, "config.ini");
            if (!File.Exists(configPath)) continue;
            list.Add(new Avd
            {
                Name = name,
                IniPath = ini,
                ConfigPath = configPath,
                Config = ParseIni(configPath),
            });
        }
        return list.OrderBy(a => a.Name).ToList();
    }

    public static Dictionary<string, string> ParseIni(string path)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return dict;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            dict[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return dict;
    }

    public static void WriteIni(string path, IDictionary<string, string> updates)
    {
        var normalizedUpdates = new Dictionary<string, string>(updates, StringComparer.OrdinalIgnoreCase);
        var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < lines.Count; i++)
        {
            var t = lines[i].Trim();
            if (t.Length == 0 || t.StartsWith('#') || t.StartsWith(';')) continue;
            var eq = t.IndexOf('=');
            if (eq <= 0) continue;
            var key = t[..eq].Trim();
            if (normalizedUpdates.TryGetValue(key, out var v))
            {
                lines[i] = $"{key}={v}";
                seen.Add(key);
            }
        }
        foreach (var kv in normalizedUpdates)
            if (!seen.Contains(kv.Key))
                lines.Add($"{kv.Key}={kv.Value}");

        // Written next to the file and moved over it in one step, so a crash can't leave it empty or missing.
        var fresh = path + ".new";
        var old = path + ".old";
        try
        {
            using (var stream = new FileStream(fresh, FileMode.Create, FileAccess.Write))
            using (var writer = new StreamWriter(stream))
            {
                foreach (var line in lines) writer.WriteLine(line);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(path)) File.WriteAllBytes(old, File.ReadAllBytes(path));
            File.Move(fresh, path, overwrite: true);
            // The save is done, so a backup that can't be written doesn't turn it into a failure.
            try { if (File.Exists(old)) File.Move(old, path + ".bak", overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        finally
        {
            foreach (var left in new[] { fresh, old })
            {
                try { File.Delete(left); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public async Task<List<string>> ListSystemImagesAsync(CancellationToken ct = default)
    {
        var list = new List<string>();
        if (_sdk.SdkRoot is null) return list;
        var sysImgRoot = Path.Combine(_sdk.SdkRoot, "system-images");
        if (!Directory.Exists(sysImgRoot)) return list;

        foreach (var api in Directory.GetDirectories(sysImgRoot))
            foreach (var variant in Directory.GetDirectories(api))
                foreach (var abi in Directory.GetDirectories(variant))
                    list.Add($"system-images;{Path.GetFileName(api)};{Path.GetFileName(variant)};{Path.GetFileName(abi)}");
        await Task.CompletedTask;
        return list;
    }

    private static readonly TimeSpan CreateAvdTimeout = TimeSpan.FromMinutes(5);

    public async Task<ProcessResult> CreateAsync(string name, string sysImagePkg, string device = "pixel_7", CancellationToken ct = default)
    {
        if (!IsSafeAvdName(name)) return new ProcessResult(-1, "", "invalid AVD name");
        if (IsNameTaken(name)) return new ProcessResult(-1, "", $"the name '{name}' is already in use in {_sdk.AvdHome}. Pick another name, or delete that AVD first");
        if (_sdk.AvdManagerBat is null)
            throw new InvalidOperationException("avdmanager.bat not found. Install cmdline-tools first.");
        var args = new List<string>
        {
            "/c", _sdk.AvdManagerBat,
            // Never add --force: it erases an existing AVD of the same name.
            "create", "avd",
            "-n", name,
            "-k", sysImagePkg,
            "-d", device,
        };
        _log.Info($"Creating AVD '{name}' with image {sysImagePkg}…");
        // avdmanager.bat prompts for hardware-profile override; pipe "no" once.
        try
        {
            return await ProcessRunner.RunWithStdinAsync("cmd.exe", args, new[] { "no" },
                timeout: CreateAvdTimeout, ct: ct);
        }
        catch (TimeoutException)
        {
            _log.Error($"avdmanager create exceeded {CreateAvdTimeout.TotalMinutes:0} min — killed.");
            return new ProcessResult(-1, "", "avdmanager create timed out");
        }
    }

    public Task<ProcessResult> DeleteAsync(string name, CancellationToken ct = default)
    {
        if (!IsSafeAvdName(name)) return Task.FromResult(new ProcessResult(-1, "", "invalid AVD name"));
        if (_sdk.AvdManagerBat is null)
            throw new InvalidOperationException("avdmanager.bat not found.");
        return ProcessRunner.RunAsync("cmd.exe",
            new[] { "/c", _sdk.AvdManagerBat, "delete", "avd", "-n", name }, ct: ct);
    }

    public Task<ProcessResult> RenameAsync(string oldName, string newName, CancellationToken ct = default)
    {
        if (!IsSafeAvdName(oldName) || !IsSafeAvdName(newName))
            return Task.FromResult(new ProcessResult(-1, "", "invalid AVD name"));
        if (_sdk.AvdManagerBat is null)
            throw new InvalidOperationException("avdmanager.bat not found.");
        _log.Info($"Renaming AVD '{oldName}' → '{newName}'…");
        return ProcessRunner.RunAsync("cmd.exe",
            new[] { "/c", _sdk.AvdManagerBat, "move", "avd", "-n", oldName, "-r", newName }, ct: ct);
    }

    /// <summary>
    /// Copies <c>&lt;sourceName&gt;.avd/</c> and rewrites <c>&lt;sourceName&gt;.ini</c> to
    /// produce a fresh AVD under <paramref name="newName"/>. avdmanager has no
    /// 'duplicate' verb, so this is a file-level copy + ini rewrite. The new AVD
    /// inherits the source's snapshots and userdata.
    /// </summary>
    public void Duplicate(string sourceName, string newName, CancellationToken ct = default)
    {
        if (!IsSafeAvdName(sourceName) || !IsSafeAvdName(newName))
            throw new InvalidOperationException("Invalid AVD name.");
        if (_sdk.AvdHome is null) throw new InvalidOperationException("AVD home unknown.");
        var srcDir = Path.Combine(_sdk.AvdHome, sourceName + ".avd");
        var srcIni = Path.Combine(_sdk.AvdHome, sourceName + ".ini");
        var dstDir = Path.Combine(_sdk.AvdHome, newName + ".avd");
        var dstIni = Path.Combine(_sdk.AvdHome, newName + ".ini");
        if (!Directory.Exists(srcDir) || !File.Exists(srcIni))
            throw new FileNotFoundException($"Source AVD not found: {sourceName}");
        if (IsNameTaken(newName))
            throw new InvalidOperationException($"An AVD named '{newName}' already exists.");

        var needed = new DirectoryInfo(srcDir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        if (FreeSpace(_sdk.AvdHome) is { } free && free < needed)
            throw new IOException($"'{sourceName}' takes {Gigabytes(needed)} and only {Gigabytes(free)} is free in {_sdk.AvdHome}.");

        _log.Info($"Duplicating AVD '{sourceName}' → '{newName}' (this may take a few seconds for large userdata)…");
        try { CopyAvd(sourceName, srcDir, srcIni, newName, dstDir, dstIni, ct); }
        catch
        {
            // A half-made copy would keep its name taken and its space in use.
            try
            {
                File.Delete(dstIni);
                if (Directory.Exists(dstDir)) Directory.Delete(dstDir, true);
            }
            catch (Exception ex) { _log.Warning($"The unfinished copy couldn't be deleted ({ex.Message}). Delete it by hand: {dstDir}"); }
            throw;
        }
        _log.Success($"Duplicated → '{newName}'.");
    }

    /// <summary>Free space on the drive that holds this folder, or null when Windows can't say.</summary>
    protected virtual long? FreeSpace(string folder) => SafeArchive.GetFreeSpace(folder);

    internal static string Gigabytes(long bytes) => $"{bytes / 1024d / 1024 / 1024:0.#} GB";

    private static void CopyAvd(string sourceName, string srcDir, string srcIni, string newName, string dstDir, string dstIni, CancellationToken ct)
    {
        CopyDirectory(srcDir, dstDir, ct);

        // The top-level .ini lists `path=` and `path.rel=` pointing at the AVD dir.
        var iniLines = File.ReadAllLines(srcIni)
            .Select(l => RewriteIniPath(l, sourceName, newName))
            .ToArray();
        File.WriteAllLines(dstIni, iniLines);

        // The inner config.ini owns AvdId / avd.ini.displayname / hw.ini.* references that
        // a few emulator versions read. Rewrite them so the duplicate is self-consistent.
        var dstConfig = Path.Combine(dstDir, "config.ini");
        if (File.Exists(dstConfig))
        {
            var lines = File.ReadAllLines(dstConfig)
                .Select(l =>
                {
                    if (l.StartsWith("AvdId=", StringComparison.OrdinalIgnoreCase)) return "AvdId=" + newName;
                    if (l.StartsWith("avd.ini.displayname=", StringComparison.OrdinalIgnoreCase)) return "avd.ini.displayname=" + newName;
                    return l;
                })
                .ToArray();
            File.WriteAllLines(dstConfig, lines);
        }

        // hardware-qemu.ini / multiinstance.lock may reference the old AVD path; drop them
        // so the emulator re-creates them on first launch.
        foreach (var transient in new[] { "hardware-qemu.ini", "multiinstance.lock", "running.lock", "tmpAdbCmds.bin" })
        {
            try { File.Delete(Path.Combine(dstDir, transient)); } catch { }
        }
    }

    private static string RewriteIniPath(string line, string oldName, string newName)
    {
        // `path=...\<old>.avd` and `path.rel=avd/<old>.avd` are the two we care about; the
        // simple substring replace is safe because AVD names cannot contain backslashes.
        if (line.StartsWith("path=", StringComparison.OrdinalIgnoreCase)
         || line.StartsWith("path.rel=", StringComparison.OrdinalIgnoreCase))
        {
            return line.Replace($"{oldName}.avd", $"{newName}.avd");
        }
        return line;
    }

    internal static void CopyDirectory(string src, string dst, CancellationToken ct = default)
    {
        Directory.CreateDirectory(dst);
        foreach (var dir in Directory.EnumerateDirectories(src, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(dst, Path.GetRelativePath(src, dir)));
        foreach (var f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
            CopyFile(f, Path.Combine(dst, Path.GetRelativePath(src, f)), ct);
    }

    /// <summary>Disk images can take minutes, so those are copied in pieces that a cancel can stop.</summary>
    private static void CopyFile(string from, string to, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (new FileInfo(from).Length < 64 << 20)
        {
            File.Copy(from, to, overwrite: true);
            return;
        }
        using (var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan))
        using (var target = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None, 1))
        {
            var buffer = new byte[4 << 20];
            for (int read; (read = source.Read(buffer)) > 0;)
            {
                ct.ThrowIfCancellationRequested();
                target.Write(buffer, 0, read);
            }
        }
        File.SetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(from));
    }

    public string? FolderFor(string avdName)
    {
        if (!IsSafeAvdName(avdName)) return null;
        if (_sdk.AvdHome is null) return null;
        var dir = Path.Combine(_sdk.AvdHome, avdName + ".avd");
        return Directory.Exists(dir) ? dir : null;
    }

    /// <summary>
    /// The shortcut starts the AVD through this app, which knows the ramdisk a rooted AVD needs and when it has to cold boot.
    /// </summary>
    public static string ShortcutScript(string appExe, string avdName)
        => "@echo off\r\n" +
           $":: Starts AVD '{avdName}'. Made by AndroidEmulatorPlus.\r\n" +
           "chcp 65001 >nul\r\n" +
           $"\"{appExe.Replace("%", "%%")}\" --headless --launch \"{avdName}\"\r\n" +
           "if errorlevel 1 pause\r\n";

    /// <summary>Writes a .cmd launcher to the user's Desktop. .lnk would need COM/Shell32 interop.</summary>
    public string CreateDesktopShortcut(string avdName)
    {
        if (!IsSafeAvdName(avdName)) throw new InvalidOperationException("Invalid AVD name.");
        if (_sdk.EmulatorExe is null) throw new InvalidOperationException("emulator.exe not found.");
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        var safeName = string.Concat(avdName.Where(c => !Path.GetInvalidFileNameChars().Contains(c)));
        var path = Path.Combine(desktop, $"Emulator - {safeName}.cmd");
        File.WriteAllText(path, ShortcutScript(Environment.ProcessPath!, avdName));
        _log.Success($"Desktop shortcut created: {Path.GetFileName(path)}");
        return path;
    }
}
