using AndroidEmulatorPlus.Helpers;

namespace AndroidEmulatorPlus.Services;

/// <summary>
/// Ends everything the app started before its window really closes: the work in progress, a screen recording, the
/// emulators, and any tool that's left. All of it fits in the 60 seconds the updater waits for the app to exit.
/// </summary>
public class ShutdownService
{
    private readonly AppLifetime _lifetime;
    private readonly ScreenRecordService _record;
    private readonly LogcatService _logcat;
    private readonly EmulatorService _emulators;
    private readonly AdbService _adb;
    private readonly SettingsService _settings;
    private readonly LogService _log;
    private readonly object _gate = new();
    private Task? _stop;

    public ShutdownService(AppLifetime lifetime, ScreenRecordService record, LogcatService logcat, EmulatorService emulators,
        AdbService adb, SettingsService settings, LogService log)
    {
        _lifetime = lifetime;
        _record = record;
        _logcat = logcat;
        _emulators = emulators;
        _adb = adb;
        _settings = settings;
        _log = log;
    }

    /// <summary>How long canceled work gets to clean up, and a recording to be saved.</summary>
    public TimeSpan WorkLimit { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>How long an emulator gets to save its state.</summary>
    public TimeSpan EmulatorLimit { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Stops everything once. A second call waits for the first.</summary>
    /// <param name="commands">The commands that are running in the app's pages.</param>
    public Task StopAsync(IEnumerable<Task> commands)
    {
        lock (_gate) return _stop ??= RunAsync(commands.ToList());
    }

    private async Task RunAsync(IReadOnlyList<Task> commands)
    {
        // The recording has to be fetched from an emulator, and canceled work cleans up on it, so emulators go last.
        var recording = StepAsync("saving the recording", SaveRecordingAsync);
        var work = StepAsync("stopping the work in progress", async () =>
        {
            if (!await _lifetime.StopAsync(commands, WorkLimit))
                _log.Warning($"Some work didn't stop within {WorkLimit.TotalSeconds:0} seconds, so it was cut off.");
        });
        var logcat = StepAsync("stopping logcat", () => _logcat.StopAsync());
        await Task.WhenAll(recording, work, logcat);
        await Task.WhenAll(_emulators.RunningAvdNames.Select(avd => StepAsync($"stopping '{avd}'", () => StopEmulatorAsync(avd))));
        StopProcesses();
    }

    private async Task SaveRecordingAsync()
    {
        if (!_record.IsRecording) return;
        using var limit = new CancellationTokenSource(WorkLimit);
        await _record.StopAsync(_settings.MediaFolder, limit.Token);
    }

    private Task StopEmulatorAsync(string avd) => _emulators.StopAsync(avd, async () =>
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        if (await _adb.EmulatorForAvdAsync(avd, limit.Token) is not { } device) return false;
        // Without a snapshot to save, the emulator drops what Android hasn't written to its disk yet.
        try { await _adb.ShellAsync(device.Serial, "sync", limit.Token); }
        catch (OperationCanceledException) { }
        return (await _adb.EmuKillAsync(device.Serial)).Success;
    }, EmulatorLimit);

    /// <summary>Ends the tools that are still running. Tests that share the process with others leave them alone.</summary>
    protected virtual void StopProcesses() => ProcessRunner.StopAll();

    private async Task StepAsync(string what, Func<Task> step)
    {
        try { await step(); }
        catch (Exception ex) { _log.Warning($"Closing: {what} failed: {ex.Message}"); }
    }
}
