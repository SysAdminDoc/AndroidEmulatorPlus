using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using AndroidEmulatorPlus.Helpers;
using AndroidEmulatorPlus.Models;
using AndroidEmulatorPlus.Services;
using AndroidEmulatorPlus.ViewModels;
using Xunit;

namespace AndroidEmulatorPlus.Tests;

/// <summary>An AVD's files stay as they are while an emulator has it, or may have it.</summary>
public sealed class AvdUseTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aep-use-").FullName;
    private readonly ConcurrentQueue<string> _problems = new();
    private readonly LogService _log = new();
    private readonly SdkLocator _sdk;
    private readonly FakeAdb _adb = new();
    private readonly StandInEmulator _emulators;
    private readonly AvdService _avds;
    private readonly AvdUseService _use;
    private readonly AppLifetime _lifetime;

    public AvdUseTests()
    {
        _log.EntryAdded += e => { if (e.Level is LogLevel.Warning or LogLevel.Error) _problems.Enqueue(e.Text); };
        Directory.CreateDirectory(Path.Combine(_dir, "platform-tools"));
        File.WriteAllText(Path.Combine(_dir, "platform-tools", "adb.exe"), "");
        foreach (var avd in new[] { "Pixel", "Tablet" })
        {
            Directory.CreateDirectory(Folder(avd));
            File.WriteAllText(Path.Combine(_dir, avd + ".ini"), $"path={Folder(avd)}\n");
            File.WriteAllText(Path.Combine(Folder(avd), "config.ini"), "disk.dataPartition.size=6G\n");
        }
        _sdk = new SdkLocator(_dir, _dir);
        _emulators = new StandInEmulator(_sdk, _log);
        _avds = new AvdService(_sdk, _log);
        _use = new AvdUseService(_emulators, _adb, _avds, _sdk, _log);
        _lifetime = new AppLifetime(_log);
    }

    public void Dispose()
    {
        foreach (var avd in _emulators.RunningAvdNames) _emulators.TryKill(avd);
        Directory.Delete(_dir, true);
    }

    private string Folder(string avd) => Path.Combine(_dir, avd + ".avd");
    private string Config(string avd) => File.ReadAllText(Path.Combine(Folder(avd), "config.ini"));

    private AvdViewModel AvdPage(DeviceMonitor? monitor = null)
        => new(_avds, _emulators, _adb, monitor ?? new DeviceMonitor(_adb, _log, _sdk), new ActiveDeviceContext(), _log, _sdk,
            null!, null!, null!, null!, null!, _use, _lifetime);

    /// <summary>Presses one of the four buttons that change an AVD's files. Those with a question would fail here if they got that far.</summary>
    private async Task ChangeAsync(string action, string avd)
    {
        if (action == "resize")
        {
            var config = new ConfigViewModel(_avds, new ConfigService(_log, new QemuImgService(_sdk, _log)), _adb, null!, null!, _log, _use, _lifetime);
            config.RefreshCommand.Execute(null);
            config.Selected = config.Avds.Single(a => a.Name == avd);
            config.DiskGb = 9;
            await config.ResizeDiskCommand.ExecuteAsync("grow");
            return;
        }
        var page = AvdPage();
        await page.RefreshCommand.ExecuteAsync(null);
        var card = page.Avds.Single(a => a.Name == avd);
        await (action switch
        {
            "delete" => page.DeleteCommand,
            "rename" => page.RenameCommand,
            _ => page.DuplicateCommand,
        }).ExecuteAsync(card);
    }

    private void AssertRefused(string reason)
    {
        Assert.Contains(reason, Assert.Single(_problems));
        Assert.Equal("disk.dataPartition.size=6G\n", Config("Pixel"));
        Assert.Equal(2, Directory.GetDirectories(_dir, "*.avd").Length);
        // A refusal doesn't keep the AVD reserved.
        if (!_emulators.IsStarted("Pixel")) _emulators.Hold("Pixel")!.Dispose();
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("rename")]
    [InlineData("duplicate")]
    [InlineData("resize")]
    public async Task An_avd_that_is_starting_is_left_alone(string action)
    {
        _emulators.Launch("Pixel");

        await ChangeAsync(action, "Pixel");

        AssertRefused("'Pixel' is starting or running");
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("rename")]
    [InlineData("duplicate")]
    [InlineData("resize")]
    public async Task An_avd_whose_emulator_is_offline_is_left_alone(string action)
    {
        _adb.Add("emulator-5554", "offline", console: "Pixel\r\nOK\r\n");

        await ChangeAsync(action, "Pixel");

        AssertRefused("'Pixel' is running as emulator-5554");
    }

    [Theory]
    [InlineData("delete", "")]
    [InlineData("rename", "KO: unknown command, try 'help'\r\n")]
    [InlineData("duplicate", "Pixel\r\n")]
    [InlineData("resize", "")]
    public async Task No_avd_is_changed_while_an_emulator_does_not_say_which_one_it_runs(string action, string console)
    {
        _adb.Add("emulator-5554", "device", android: "Tablet");
        _adb.Add("emulator-5556", "offline", console: console);

        await ChangeAsync(action, "Pixel");

        AssertRefused("emulator-5556 doesn't say which AVD it runs");
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("rename")]
    [InlineData("duplicate")]
    [InlineData("resize")]
    public async Task An_avd_whose_disk_is_open_is_left_alone(string action)
    {
        // Another program started it, and adb doesn't list that emulator.
        using var disk = new FileStream(Path.Combine(Folder("Pixel"), "userdata-qemu.img.qcow2"), FileMode.Create, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete);

        await ChangeAsync(action, "Pixel");

        AssertRefused("userdata-qemu.img.qcow2 of 'Pixel' open");
    }

    [Fact]
    public async Task A_stopped_avd_can_be_changed_while_others_run()
    {
        _adb.Add("emulator-5554", "device", android: "Tablet");
        _adb.Add("RFCR12345", "unauthorized");

        await ChangeAsync("resize", "Pixel");

        Assert.Empty(_problems);
        Assert.Contains("disk.dataPartition.size=9G", Config("Pixel"));
    }

    [Fact]
    public async Task An_adb_that_does_not_answer_refuses_the_change_instead_of_blocking_it()
    {
        _adb.Hangs = true;
        var use = new AvdUseService(_emulators, _adb, _avds, _sdk, _log) { Limit = TimeSpan.FromMilliseconds(300) };

        Assert.Null(await use.HoldAsync("Pixel", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));

        AssertRefused("adb didn't say in time");
    }

    [Fact]
    public async Task An_avd_does_not_start_while_it_is_being_changed()
    {
        var page = AvdPage();
        await page.RefreshCommand.ExecuteAsync(null);
        var card = page.Avds.Single(a => a.Name == "Pixel");
        var hold = await _use.HoldAsync("Pixel", CancellationToken.None);
        Assert.NotNull(hold);

        page.LaunchCommand.Execute(card);
        Assert.Contains("'Pixel' didn't start", Assert.Single(_problems));
        Assert.Null(await _use.HoldAsync("pixel", CancellationToken.None));
        Assert.Contains("already being changed", _problems.Last());
        Assert.Equal(0, _emulators.Starts);

        hold.Dispose();
        page.LaunchCommand.Execute(card);
        hold.Dispose(); // Too late to matter.
        Assert.True(card.IsStarted);
        Assert.Equal(1, _emulators.Starts);
        Assert.Equal(2, _problems.Count);
    }

    [Fact]
    public void A_second_launch_keeps_the_emulator_that_is_already_there()
    {
        var first = _emulators.Launch("Pixel");

        Assert.Same(first, _emulators.Launch("pixel", coldBoot: true));

        Assert.Equal(1, _emulators.Starts);
        Assert.Contains("already starting or running", Assert.Single(_problems));
        Assert.True(_emulators.IsStarted("Pixel"));
    }

    [Fact]
    public async Task The_card_says_starting_then_running_until_the_emulator_exits()
    {
        var monitor = new DeviceMonitor(_adb, _log, _sdk);
        var page = AvdPage(monitor);
        await page.RefreshCommand.ExecuteAsync(null);
        var card = page.Avds.Single(a => a.Name == "Pixel");
        Assert.False(card.IsRunning);
        var changed = new ConcurrentQueue<string?>();
        card.PropertyChanged += (_, e) => changed.Enqueue(e.PropertyName);

        page.LaunchCommand.Execute(card);
        Assert.Equal((true, "Starting"), (card.IsRunning, card.StateText));
        Assert.Contains(nameof(Avd.IsRunning), changed);

        changed.Clear();
        _adb.Add("emulator-5554", "offline", console: "Pixel\r\nOK\r\n");
        using var stop = new CancellationTokenSource();
        var polling = monitor.RunAsync(stop.Token);
        await WaitUntil(() => card.RunningSerial is not null);
        Assert.Equal((true, "Running"), (card.IsRunning, card.StateText));
        Assert.Contains(nameof(Avd.StateText), changed);

        // adb still lists it when it exits, but nothing answers there anymore.
        _adb.Add("emulator-5554", "offline");
        _emulators.Exit("Pixel");
        await WaitUntil(() => !card.IsRunning && !card.IsStarted);
        stop.Cancel();
        await polling;
        Assert.False(page.Avds.Single(a => a.Name == "Tablet").IsRunning);
    }

    [Fact]
    public async Task Stop_ends_an_emulator_that_adb_does_not_list_yet()
    {
        var page = AvdPage();
        await page.RefreshCommand.ExecuteAsync(null);
        var card = page.Avds.Single(a => a.Name == "Pixel");
        page.LaunchCommand.Execute(card);

        await page.StopCommand.ExecuteAsync(card);

        Assert.False(card.IsRunning);
        Assert.Empty(_emulators.RunningAvdNames);
        Assert.Empty(_problems);
    }

    [Fact]
    public async Task Stop_asks_an_emulator_from_another_program_by_its_serial()
    {
        var card = _avds.List().Single(a => a.Name == "Pixel");
        card.RunningSerial = "emulator-5554";
        _adb.Add("emulator-5554", "device", android: "Pixel");

        await AvdPage().StopCommand.ExecuteAsync(card);

        Assert.Equal(["emulator-5554 sync", "emulator-5554 emu kill"], _adb.Calls);
        Assert.Empty(_problems);
    }

    [Fact]
    public async Task An_emulator_that_is_saving_its_state_is_not_cut_off_by_a_second_stop()
    {
        _emulators.Launch("Pixel");
        var asks = 0;
        async Task<bool> Ask()
        {
            Interlocked.Increment(ref asks);
            await Task.Delay(100);
            return true;
        }
        // The second time, the emulator would refuse because it's busy saving.
        Task<bool> AskAgain() { Interlocked.Increment(ref asks); return Task.FromResult(false); }

        var first = _emulators.StopAsync("Pixel", Ask, TimeSpan.FromSeconds(60));
        var second = _emulators.StopAsync("Pixel", AskAgain, TimeSpan.FromSeconds(60));
        await Task.Delay(500);
        Assert.True(_emulators.IsStarted("Pixel"));
        _emulators.Exit("Pixel");
        await Task.WhenAll(first, second);

        Assert.Equal(1, asks);
        Assert.Empty(_problems);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 600 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition());
    }

    private sealed class StandInEmulator(SdkLocator sdk, LogService log) : EmulatorService(sdk, log)
    {
        private readonly ConcurrentDictionary<string, int> _pids = new();
        public int Starts;

        protected override Process Start(IReadOnlyList<string> args)
        {
            Interlocked.Increment(ref Starts);
            var process = ProcessRunner.StartDetached("cmd.exe", ["/c", "ping -n 120 127.0.0.1 >nul"]);
            _pids[args[1]] = process.Id;
            return process;
        }

        public void Exit(string avd)
        {
            using var process = Process.GetProcessById(_pids[avd]);
            process.Kill(entireProcessTree: true);
        }
    }

    private sealed class FakeAdb() : AdbService(new SdkLocator("", ""), new LogService())
    {
        private readonly ConcurrentDictionary<string, (string State, string Android, string Console)> _devices = new();
        public ConcurrentQueue<string> Calls { get; } = new();
        public bool Hangs { get; set; }

        /// <summary>A device with the AVD name Android gives, and what the emulator's console answers to "avd name".</summary>
        public void Add(string serial, string state, string android = "", string console = "") => _devices[serial] = (state, android, console);

        public override async Task<List<Device>> ListDevicesAsync(CancellationToken ct = default)
        {
            if (Hangs) await Task.Delay(Timeout.Infinite, ct);
            return [.. _devices.OrderBy(d => d.Key).Select(d => new Device(d.Key, d.Value.State, "", "", d.Key.StartsWith("emulator-")))];
        }

        public override Task<ProcessResult> ShellAsync(string serial, string command, CancellationToken ct = default)
        {
            var (state, android, _) = _devices[serial];
            if (state != "device") return Answer(1, "", $"error: device {state}");
            if (command.StartsWith("getprop ")) return Answer(0, android + "\n");
            Calls.Enqueue($"{serial} {command}");
            return Answer(0, "");
        }

        public override Task<ProcessResult> EmuAsync(string serial, IReadOnlyList<string> command, CancellationToken ct = default)
        {
            Assert.StartsWith("emulator-", serial);
            Assert.Equal(["avd", "name"], command);
            return Answer(0, _devices[serial].Console);
        }

        public override Task<ProcessResult> EmuKillAsync(string serial, CancellationToken ct = default)
        {
            Calls.Enqueue($"{serial} emu kill");
            return Answer(0, "OK: killing emulator, bye bye\r\n");
        }

        private static Task<ProcessResult> Answer(int exit, string text, string error = "") => Task.FromResult(new ProcessResult(exit, text, error));
    }
}
