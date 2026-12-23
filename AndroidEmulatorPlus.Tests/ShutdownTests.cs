using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using AndroidEmulatorPlus.Helpers;
using AndroidEmulatorPlus.Models;
using AndroidEmulatorPlus.Services;
using Xunit;

namespace AndroidEmulatorPlus.Tests;

/// <summary>What happens between closing the window and the end of the app.</summary>
public sealed class ShutdownTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aep-shutdown-").FullName;
    private readonly ConcurrentQueue<string> _problems = new();
    private readonly LogService _log = new();
    private readonly AppLifetime _lifetime;
    private readonly FakeAdb _adb = new();
    private readonly StandInEmulator _emulators;
    private readonly StandInRecorder _record;
    private readonly SettingsService _settings;

    public ShutdownTests()
    {
        _log.EntryAdded += e => { if (e.Level is LogLevel.Warning or LogLevel.Error) _problems.Enqueue(e.Text); };
        _lifetime = new AppLifetime(_log);
        _emulators = new StandInEmulator(_log);
        Directory.CreateDirectory(Path.Combine(_dir, "platform-tools"));
        File.WriteAllText(Path.Combine(_dir, "platform-tools", "adb.exe"), "");
        _record = new StandInRecorder(new SdkLocator(_dir, _dir), _log, _adb);
        _settings = new SettingsService(_log);
        _settings.Current.MediaDir = Path.Combine(_dir, "media");
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private ShutdownService Shutdown(double workSeconds = 30, double emulatorSeconds = 30)
        => new TestShutdown(_lifetime, _record, new LogcatService(new SdkLocator(_dir, _dir), _log), _emulators, _adb, _settings, _log)
        {
            WorkLimit = TimeSpan.FromSeconds(workSeconds),
            EmulatorLimit = TimeSpan.FromSeconds(emulatorSeconds),
            OnStopProcesses = () => _adb.Calls.Enqueue("tools ended"),
        };

    [Fact]
    public async Task Work_is_canceled_and_its_cleanup_is_waited_for()
    {
        var cleaned = 0;
        async Task Work(CancellationToken ct)
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { await Task.Delay(300, CancellationToken.None); Interlocked.Increment(ref cleaned); }
        }
        _lifetime.Track(Work(_lifetime.Stopping));

        await Shutdown().StopAsync([Work(_lifetime.Link().Token)]);

        Assert.Equal(2, cleaned);
        Assert.Empty(_problems);
    }

    [Fact]
    public async Task Work_that_starts_while_other_work_ends_is_waited_for_too()
    {
        var finished = false;
        async Task Late() { await Task.Delay(300); finished = true; }
        async Task Work()
        {
            try { await Task.Delay(Timeout.Infinite, _lifetime.Stopping); }
            catch (OperationCanceledException) { _lifetime.Track(Late()); }
        }
        _lifetime.Track(Work());

        await Shutdown().StopAsync([]);

        Assert.True(finished);
    }

    [Fact]
    public async Task Work_that_never_ends_does_not_keep_the_app_open()
    {
        _lifetime.Track(new TaskCompletionSource().Task);

        await Shutdown(workSeconds: 0.5).StopAsync([]).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Contains("didn't stop", Assert.Single(_problems));
    }

    [Fact]
    public async Task A_background_failure_is_logged_and_never_left_unobserved()
    {
        _lifetime.Track(Task.FromException(new IOException("the disk is gone")));
        _lifetime.Track(Task.FromCanceled(new CancellationToken(true)));

        await Shutdown().StopAsync([]);

        Assert.Contains("the disk is gone", Assert.Single(_problems));
    }

    [Fact]
    public async Task No_device_change_is_reported_after_the_stop()
    {
        var monitor = new DeviceMonitor(_adb, _log, new SdkLocator(_dir, _dir));
        var changes = 0;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.Changed += _ => { Interlocked.Increment(ref changes); first.TrySetResult(); };
        _adb.Devices = [new Device("emulator-5554", "device", "", "", true)];
        _lifetime.Track(monitor.RunAsync(_lifetime.Stopping));
        await first.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // The next poll is held up until the app is closing, and then finds another device.
        _adb.HoldDevices = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _adb.Holding.Task.WaitAsync(TimeSpan.FromSeconds(30));
        _adb.Devices = [];
        var stop = Shutdown().StopAsync([]);
        _adb.HoldDevices.SetResult();
        await stop;

        Assert.Equal(1, changes);
        Assert.Empty(_problems);
    }

    [Fact]
    public async Task Emulators_are_asked_to_shut_down_after_the_work_and_only_once()
    {
        _emulators.Launch("Pixel");
        _emulators.Launch("Tablet");
        _adb.Avds["emulator-5554"] = "Pixel";
        _adb.Avds["emulator-5556"] = "Tablet";
        _adb.OnEmuKill = serial => _emulators.Exit(_adb.Avds[serial]);
        _lifetime.Track(Task.Run(async () =>
        {
            try { await Task.Delay(Timeout.Infinite, _lifetime.Stopping); }
            catch (OperationCanceledException) { }
            await Task.Delay(300);
            _adb.Calls.Enqueue("cleanup done");
        }));

        var shutdown = Shutdown();
        await Task.WhenAll(shutdown.StopAsync([]), shutdown.StopAsync([]));

        Assert.Equal("cleanup done", _adb.Calls.First());
        Assert.Equal("tools ended", _adb.Calls.Last());
        foreach (var serial in _adb.Avds.Keys)
            Assert.Equal([$"{serial} sync", $"{serial} emu kill"], _adb.Calls.Where(c => c.StartsWith(serial)));
        Assert.Empty(_emulators.RunningAvdNames);
        Assert.Empty(_problems);
    }

    [Fact]
    public async Task A_frozen_emulator_holds_up_neither_the_app_nor_the_other_emulators()
    {
        _emulators.Launch("Tablet");
        _emulators.Launch("Pixel");
        _adb.Avds["emulator-5554"] = "Tablet";
        _adb.Avds["emulator-5556"] = "Pixel";
        _adb.OnEmuKill = _ => _emulators.Exit("Pixel");
        Assert.NotNull(_record.Start("emulator-5554"));
        _adb.Frozen = "emulator-5554";

        await Shutdown(workSeconds: 3).StopAsync([]).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Contains("emulator-5556 emu kill", _adb.Calls);
        Assert.Empty(_emulators.RunningAvdNames);
        Assert.DoesNotContain(_problems, p => p.Contains("Pixel"));
        Assert.Equal("tools ended", _adb.Calls.Last());
    }

    [Fact]
    public async Task An_emulator_adb_does_not_see_yet_is_ended()
    {
        var pid = _emulators.Launch("Pixel").Id;

        await Shutdown().StopAsync([]).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Empty(_emulators.RunningAvdNames);
        for (var i = 0; i < 200 && Process.GetProcesses().Any(p => p.Id == pid); i++) await Task.Delay(50);
        Assert.DoesNotContain(Process.GetProcesses(), p => p.Id == pid);
        Assert.Empty(_problems);
    }

    [Fact]
    public async Task A_running_recording_is_saved_before_its_emulator_stops()
    {
        _emulators.Launch("Pixel");
        _adb.Avds["emulator-5554"] = "Pixel";
        _adb.OnEmuKill = _ => _emulators.Exit("Pixel");
        Assert.NotNull(_record.Start("emulator-5554"));

        await Shutdown().StopAsync([]);

        Assert.False(_record.IsRecording);
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "media"), "aep-rec-*.mp4"));
        var calls = _adb.Calls.ToList();
        Assert.True(calls.FindIndex(c => c.Contains(" pull ")) is var pull and >= 0 && pull < calls.FindIndex(c => c.EndsWith("emu kill")));
        Assert.Contains(calls, c => c.Contains("rm -f '/sdcard/aep-rec-"));
        Assert.Empty(_problems);
    }

    private sealed class TestShutdown(AppLifetime lifetime, ScreenRecordService record, LogcatService logcat, EmulatorService emulators,
        AdbService adb, SettingsService settings, LogService log) : ShutdownService(lifetime, record, logcat, emulators, adb, settings, log)
    {
        public Action? OnStopProcesses { get; init; }

        // Other tests run tools in this process.
        protected override void StopProcesses() => OnStopProcesses?.Invoke();
    }

    private sealed class StandInEmulator(LogService log) : EmulatorService(new SdkLocator(), log)
    {
        private readonly ConcurrentDictionary<string, int> _pids = new();

        protected override Process Start(IReadOnlyList<string> args)
        {
            var process = ProcessRunner.StartDetached("cmd.exe", ["/c", "ping -n 60 127.0.0.1 >nul"]);
            _pids[args[1]] = process.Id;
            return process;
        }

        public void Exit(string avd)
        {
            using var process = Process.GetProcessById(_pids[avd]);
            process.Kill(entireProcessTree: true);
        }
    }

    private sealed class StandInRecorder(SdkLocator sdk, LogService log, AdbService adb) : ScreenRecordService(sdk, log, adb)
    {
        protected override ProcessRunner.RunningProcess StartRecorder(string adb, string serial, string remote)
            => ProcessRunner.StartStreaming("cmd.exe", ["/c", "ping -n 60 127.0.0.1 >nul"]);
    }

    private sealed class FakeAdb() : AdbService(new SdkLocator(), new LogService())
    {
        public ConcurrentQueue<string> Calls { get; } = new();
        public ConcurrentDictionary<string, string> Avds { get; } = new();
        public List<Device> Devices { get; set; } = [];
        public TaskCompletionSource? HoldDevices { get; set; }
        public TaskCompletionSource Holding { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action<string>? OnEmuKill { get; set; }
        /// <summary>This one takes every call and never answers.</summary>
        public string? Frozen { get; set; }

        public override async Task<List<Device>> ListDevicesAsync(CancellationToken ct = default)
        {
            if (HoldDevices is { } hold) { Holding.TrySetResult(); await hold.Task; }
            return [.. Devices, .. Avds.Keys.Order().Select(s => new Device(s, "device", "", "", true))];
        }

        public override Task<ProcessResult> ShellAsync(string serial, string command, CancellationToken ct = default)
        {
            if (serial == Frozen) return Hang(ct);
            if (command.StartsWith("getprop")) return Answer(0, Avds.GetValueOrDefault(serial, ""));
            Calls.Enqueue($"{serial} {command}");
            return command == "sync" || command.StartsWith("rm -f ") ? Answer(0, "") : Answer(1, $"unexpected: {command}");
        }

        // The emulator's console says nothing here. The real one would be asked otherwise.
        public override Task<ProcessResult> EmuAsync(string serial, IReadOnlyList<string> command, CancellationToken ct = default)
            => serial == Frozen ? Hang(ct) : Task.FromResult(new ProcessResult(1, "", "no console"));

        public override Task<ProcessResult> EmuKillAsync(string serial, CancellationToken ct = default)
        {
            if (serial == Frozen) return Hang(ct);
            Calls.Enqueue($"{serial} emu kill");
            OnEmuKill?.Invoke(serial);
            return Answer(0, "OK");
        }

        public override Task<ProcessResult> PullAsync(string serial, string remote, string local, CancellationToken ct = default)
        {
            if (serial == Frozen) return Hang(ct);
            Calls.Enqueue($"{serial} pull {remote}");
            File.WriteAllText(local, "video");
            return Answer(0, "");
        }

        private static Task<ProcessResult> Answer(int exit, string text) => Task.FromResult(new ProcessResult(exit, text, ""));

        private static async Task<ProcessResult> Hang(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }
}

/// <summary>Ends every tool in the test process, so nothing else may run next to it.</summary>
[CollectionDefinition("Alone", DisableParallelization = true)]
public sealed class AloneCollection;

[Collection("Alone")]
public sealed class StopAllToolsTests
{
    [Fact]
    public async Task Tools_that_are_still_running_are_ended_but_detached_programs_are_not()
    {
        using var detached = ProcessRunner.StartDetached("cmd.exe", ["/c", "ping -n 60 127.0.0.1 >nul"]);
        var awaited = ProcessRunner.RunAsync("cmd.exe", ["/c", "ping -n 60 127.0.0.1 >nul"]);
        await using var streaming = ProcessRunner.StartStreaming("cmd.exe", ["/c", "ping -n 60 127.0.0.1 >nul"]);
        try
        {
            ProcessRunner.StopAll();

            Assert.NotEqual(0, (await awaited.WaitAsync(TimeSpan.FromSeconds(20))).ExitCode);
            await streaming.Completion.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(detached.HasExited);
        }
        finally { detached.Kill(entireProcessTree: true); }
    }
}
