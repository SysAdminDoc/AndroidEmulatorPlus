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

    /// <summary>The emulators this app launched that haven't exited, by AVD name.</summary>
    private readonly ConcurrentDictionary<string, Process> _children = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The AVDs whose files are being changed. They can't start meanwhile.</summary>
    private readonly HashSet<string> _held = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Taken to launch or hold an AVD, so only one of the two happens.</summary>
    private readonly object _gate = new();

    /// <summary>The emulators the app has asked to shut down. Their exit isn't a failed launch.</summary>
    private readonly ConcurrentDictionary<Process, byte> _asked = new();

    public EmulatorService(SdkLocator sdk, LogService log)
    {
        _sdk = sdk;
        _log = log;
    }

    /// <summary>An emulator the app launched has started or exited. Raised on any thread.</summary>
    public event Action? Changed;

    public IReadOnlyCollection<string> RunningAvdNames => _children.Keys.ToArray();

    /// <summary>True from the launch until that emulator exits, whether or not adb lists it.</summary>
    public bool IsStarted(string avdName) => _children.ContainsKey(avdName);

    /// <summary>
    /// Keeps an AVD from being launched until the result is disposed. Null when the app has already started it, or
    /// something else holds it. <see cref="AvdUseService"/> also looks for emulators the app didn't start.
    /// </summary>
    public IDisposable? Hold(string avdName)
    {
        lock (_gate) return !IsStarted(avdName) && _held.Add(avdName) ? new HeldAvd(this, avdName) : null;
    }

    private sealed class HeldAvd(EmulatorService owner, string avdName) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (!_released) owner._held.Remove(avdName);
                _released = true;
            }
        }
    }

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

    /// <summary>Starts an AVD. When the app has already started it, that emulator is returned and nothing new starts.</summary>
    public Process Launch(string avdName, LaunchOptions opt)
    {
        if (!AvdService.IsSafeAvdName(avdName))
            throw new InvalidOperationException("Invalid AVD name.");
        Process proc;
        lock (_gate)
        {
            if (_held.Contains(avdName))
                throw new InvalidOperationException($"'{avdName}' can't start while its files are being changed.");
            if (_children.TryGetValue(avdName, out var running) && IsAlive(running))
            {
                _log.Warning($"'{avdName}' is already starting or running.");
                return running;
            }
            proc = StartTracked(avdName, opt);
        }
        Changed?.Invoke();
        return proc;
    }

    private static bool IsAlive(Process process)
    {
        try { return !process.HasExited; }
        catch (InvalidOperationException) { return false; } // It exited, and was disposed because of that.
    }

    private Process StartTracked(string avdName, LaunchOptions opt)
    {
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
            var asked = _asked.TryRemove(proc, out _);
            // Not in the list means the app stopped it, or a newer launch of the same AVD took its place.
            if (!_children.TryRemove(new KeyValuePair<string, Process>(avdName, proc))) return;
            if (elapsed < FailedLaunchWindow && !asked)
                _log.Error($"Emulator '{avdName}' failed to start. It stopped after {elapsed.TotalSeconds:0.0} s with exit code {proc.ExitCode}. "
                    + $"To see its own message, run emulator.exe -avd {avdName} in a terminal.");
            try { proc.Dispose(); } catch { }
            Changed?.Invoke();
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

    /// <summary>
    /// Stops an emulator this app launched. <paramref name="ask"/> asks it to shut down, which saves its state, and
    /// returns false when it couldn't. The process is ended when it wasn't asked or takes longer than the limit.
    /// </summary>
    public async Task StopAsync(string avdName, Func<Task<bool>> ask, TimeSpan limit)
    {
        if (!_children.TryGetValue(avdName, out var proc)) return;
        var deadline = DateTime.UtcNow + limit;
        // Someone else may have asked already. Then this only waits, because asking again could cut the save short.
        var asked = !_asked.TryAdd(proc, 0);
        if (!asked)
        {
            try { asked = await ask(); }
            catch (Exception ex) { _log.Detail($"Asking '{avdName}' to shut down failed: {ex.Message}"); }
        }

        while (_children.TryGetValue(avdName, out var now) && ReferenceEquals(now, proc))
        {
            if (!asked || DateTime.UtcNow > deadline)
            {
                if (asked) _log.Warning($"'{avdName}' didn't shut down within {limit.TotalSeconds:0} seconds, so it was ended.");
                TryKill(avdName);
                return;
            }
            await Task.Delay(100);
        }
    }

    public void TryKill(string avdName)
    {
        if (_children.TryRemove(avdName, out var p))
        {
            _asked.TryRemove(p, out _);
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            try { p.Dispose(); } catch { }
            Changed?.Invoke();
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
