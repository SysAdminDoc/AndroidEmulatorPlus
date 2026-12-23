using System.Collections.Concurrent;
using System.Diagnostics;
using AndroidEmulatorPlus.Helpers;

namespace AndroidEmulatorPlus.Services;

public class EmulatorService
{
    /// <summary>An emulator that stops this soon after its launch never started.</summary>
    public static readonly TimeSpan FailedLaunchWindow = TimeSpan.FromSeconds(10);

    private readonly SdkLocator _sdk;
    private readonly LogService _log;

    /// <summary>
    /// AVD name → emulator child Process. Multiple AVDs can be running concurrently;
    /// previous single-_current field meant a second launch orphaned the first.
    /// </summary>
    private readonly ConcurrentDictionary<string, Process> _children = new(StringComparer.OrdinalIgnoreCase);

    public EmulatorService(SdkLocator sdk, LogService log)
    {
        _sdk = sdk;
        _log = log;
    }

    public IReadOnlyCollection<string> RunningAvdNames => _children.Keys.ToArray();

    public sealed record LaunchOptions(
        bool ColdBoot = false,
        bool WipeData = false,
        bool NoWindow = false,
        bool NoAudio = false,
        bool MultiDisplay = false,
        string? HttpProxy = null,
        string? DnsServer = null,
        string? FrontCamera = null,
        string? BackCamera = null,
        string? GpuMode = null,
        string? Ramdisk = null);

    public Process Launch(string avdName, bool coldBoot = false, bool wipeData = false)
        => Launch(avdName, new LaunchOptions(ColdBoot: coldBoot, WipeData: wipeData));

    /// <summary>The emulator's command line for these options.</summary>
    public static List<string> BuildArguments(string avdName, LaunchOptions opt)
    {
        var args = new List<string> { "-avd", avdName };
        if (opt.ColdBoot) args.Add("-no-snapshot-load");
        if (opt.WipeData) args.Add("-wipe-data");
        if (opt.NoWindow) args.Add("-no-window");
        if (opt.NoAudio) args.Add("-no-audio");
        // Display number, width, height, dpi and flag of the second screen.
        if (opt.MultiDisplay) { args.Add("-multidisplay"); args.Add("1,1200,800,240,0"); }
        if (!string.IsNullOrWhiteSpace(opt.HttpProxy)) { args.Add("-http-proxy"); args.Add(opt.HttpProxy!); }
        if (!string.IsNullOrWhiteSpace(opt.DnsServer)) { args.Add("-dns-server"); args.Add(opt.DnsServer!); }
        if (!string.IsNullOrWhiteSpace(opt.FrontCamera)) { args.Add("-camera-front"); args.Add(opt.FrontCamera!); }
        if (!string.IsNullOrWhiteSpace(opt.BackCamera)) { args.Add("-camera-back"); args.Add(opt.BackCamera!); }
        if (!string.IsNullOrWhiteSpace(opt.GpuMode)) { args.Add("-gpu"); args.Add(opt.GpuMode!); }
        if (!string.IsNullOrWhiteSpace(opt.Ramdisk)) { args.Add("-ramdisk"); args.Add(opt.Ramdisk!); }
        return args;
    }

    public Process Launch(string avdName, LaunchOptions opt)
    {
        if (!AvdService.IsSafeAvdName(avdName))
            throw new InvalidOperationException("Invalid AVD name.");
        if (!opt.WipeData && _sdk.AvdHome is { } home) KeepUsedDisk(avdName, System.IO.Path.Combine(home, avdName + ".avd"));
        if (_sdk.AvdHome is { } avds)
        {
            var root = AvdRoot.ForLaunch(_sdk.SdkRoot, System.IO.Path.Combine(avds, avdName + ".avd"));
            if (root.Outdated)
                _log.Warning($"'{avdName}' starts without root. Its system image has changed since it was rooted, or its patched ramdisk is missing or damaged. Root it again on the Root page.");
            opt = opt with { Ramdisk = root.Ramdisk, ColdBoot = opt.ColdBoot || root.ColdBoot };
        }
        var args = BuildArguments(avdName, opt);
        var flagSummary = string.Join(" ", args.Skip(2));
        _log.Info($"Launching emulator '{avdName}' {flagSummary}".TrimEnd());
        var proc = Start(args);
        var sinceLaunch = Stopwatch.StartNew();
        if (_children.TryRemove(avdName, out var old))
        {
            try { old.Dispose(); } catch { }
        }
        _children[avdName] = proc;
        var handled = 0;
        void OnExit()
        {
            if (Interlocked.Exchange(ref handled, 1) != 0) return;
            var elapsed = sinceLaunch.Elapsed;
            // Not in the list means the app stopped it, or a newer launch of the same AVD took its place.
            if (!_children.TryRemove(new KeyValuePair<string, Process>(avdName, proc))) return;
            if (elapsed < FailedLaunchWindow)
                _log.Error($"Emulator '{avdName}' failed to start. It stopped after {elapsed.TotalSeconds:0.0} s with exit code {proc.ExitCode}. "
                    + $"To see its own message, run emulator.exe -avd {avdName} in a terminal.");
            try { proc.Dispose(); } catch { }
        }
        proc.Exited += (_, _) => OnExit();
        // It may have stopped before the line above ran. Then nobody raises the event.
        try { if (proc.HasExited) OnExit(); }
        catch (InvalidOperationException) { /* OnExit already ran and disposed it */ }
        return proc;
    }

    private void KeepUsedDisk(string avdName, string avdDir)
    {
        try
        {
            if (ConfigService.KeepUsedDisk(avdDir))
                _log.Warning($"config.ini of '{avdName}' asked for a bigger disk than it has. The emulator would have deleted its data because of that, so the old size is back.");
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"'{avdName}' wasn't started. Its config.ini asks for a bigger disk than it has, "
                + $"which makes the emulator delete its data, and the old size couldn't be put back: {ex.Message}");
        }
    }

    /// <summary>Starts emulator.exe. Tests put a stand-in here.</summary>
    protected virtual Process Start(IReadOnlyList<string> args)
        => ProcessRunner.StartDetached(_sdk.EmulatorRequired, args,
            workingDir: System.IO.Path.GetDirectoryName(_sdk.EmulatorRequired));

    /// <summary>Kills every emulator child this session launched. Called on app exit.</summary>
    public void KillAll()
    {
        // TryKill takes each one off the list first, so its exit isn't reported as a failed launch.
        foreach (var name in _children.Keys.ToArray()) TryKill(name);
    }

    public void TryKill(string avdName)
    {
        if (_children.TryRemove(avdName, out var p))
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            try { p.Dispose(); } catch { }
        }
    }

    public sealed record AccelStatus(bool Ok, string Summary, string Detail);

    /// <summary>Runs `emulator -accel-check` and parses the verdict.</summary>
    public async Task<AccelStatus> AccelCheckAsync(CancellationToken ct = default)
    {
        if (_sdk.EmulatorExe is null) return new AccelStatus(false, "emulator.exe not found", "");
        var r = await ProcessRunner.RunAsync(_sdk.EmulatorExe, new[] { "-accel-check" },
            timeout: TimeSpan.FromSeconds(30), ct: ct);
        var combined = r.Combined.Trim();
        // First non-empty line that is not the literal "accel:" / "accel" prelude is usually
        // a human-readable verdict (e.g. "Hyper-V is enabled" or "HAXM is not installed").
        var summary = combined
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.Length > 0 && !l.Equals("accel:", StringComparison.OrdinalIgnoreCase) && !l.Equals("accel", StringComparison.OrdinalIgnoreCase))
            ?? "no output";
        return new AccelStatus(r.ExitCode == 0, summary, combined);
    }
}
