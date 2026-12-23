using System.IO;
using AndroidEmulatorPlus.Helpers;
using AndroidEmulatorPlus.Models;
using AndroidEmulatorPlus.Services;
using AndroidEmulatorPlus.ViewModels;
using Xunit;

namespace AndroidEmulatorPlus.Tests;

/// <summary>`adb emu` exits with 0 whatever the emulator's console says, so what it says has to count.</summary>
public sealed class ConsoleReplyTests : IDisposable
{
    private const string Serial = "emulator-5554";
    private const string NoReason = "The emulator didn't confirm this and gave no reason.";

    private readonly string _dir = Directory.CreateTempSubdirectory("aep-console-").FullName;
    private readonly LogService _log = new();
    private readonly List<string> _logged = [];
    private readonly FakeAdb _adb = new();
    private readonly ConsoleService _console;
    private readonly SnapshotService _snapshots;
    private readonly string _saved;

    public ConsoleReplyTests()
    {
        _log.EntryAdded += e => { lock (_logged) _logged.Add($"{e.Level}: {e.Text}"); };
        _console = new ConsoleService(_adb);
        _snapshots = new SnapshotService(new SdkLocator(_dir, _dir), _console, _log);
        _saved = Path.Combine(_dir, "Pixel.avd", "snapshots");
        Directory.CreateDirectory(_saved);
        Directory.CreateDirectory(Path.Combine(_dir, "platform-tools"));
        File.WriteAllText(Path.Combine(_dir, "platform-tools", "adb.exe"), "");
    }

    public void Dispose() => Directory.Delete(_dir, true);

    // On Windows adb turns the console's \r\n into \r\r\n.
    [Theory]
    [InlineData("OK\r\r\n", true, "OK")]
    [InlineData("OK\n", true, "OK")]
    [InlineData("OK: killing emulator, bye bye\r\r\n", true, "OK: killing emulator, bye bye")]
    [InlineData("Pixel\r\r\nOK\r\r\n", true, "Pixel\nOK")]
    [InlineData("KO: unknown command, try 'help'\r\r\n", false, "KO: unknown command, try 'help'")]
    [InlineData("message must be utf8\r\r\nKO: badly formatted text\r\r\n", false, "message must be utf8\nKO: badly formatted text")]
    [InlineData("KO: the disk is full\nOK\r\r\n", false, "KO: the disk is full\nOK")]
    [InlineData("KO", false, "KO")]
    [InlineData("OKAY\r\r\n", false, "OKAY")]
    [InlineData("", false, NoReason)]
    [InlineData("\r\r\n", false, NoReason)]
    public async Task Only_an_OK_counts(string reply, bool ok, string shown)
    {
        _adb.Reply = _ => new ProcessResult(0, reply, "");

        var result = await _console.SendAsync(Serial, ["geo", "fix", "1", "2"]);

        Assert.Equal(ok, result.Success);
        Assert.Equal(shown, result.Combined.Trim());
        Assert.Equal(["geo fix 1 2"], _adb.Sent);
    }

    [Fact]
    public async Task Adb_that_does_not_reach_the_console_is_a_failure()
    {
        _adb.Reply = _ => new ProcessResult(1, "OK", "error: could not connect to TCP port 5554");
        var result = await _console.SendAsync(Serial, ["ping"]);
        Assert.False(result.Success);
        Assert.Contains("could not connect", result.Combined);
    }

    [Theory]
    [InlineData("Hello\nkill", "Remove the line break.", "sms", "send", "555")]
    [InlineData("Hello\rkill", "Remove the line break.", "sms", "send", "555")]
    [InlineData("Hello", "'555 1234' can't contain a space.", "sms", "send", "555 1234")]
    [InlineData("Hello", "A part of the command is empty.", "sms", "send", "")]
    public async Task What_would_arrive_as_another_command_is_not_sent(string text, string reason, params string[] first)
    {
        var result = await _console.SendAsync(Serial, [.. first, text]);
        Assert.False(result.Success);
        Assert.EndsWith(reason, result.Combined.Trim());
        Assert.Empty(_adb.Sent);

        Assert.True((await _console.SmsSendAsync(Serial, "555", "Hello, world")).Success);
        Assert.Equal(["sms send 555 Hello, world"], _adb.Sent);
    }

    [Fact]
    public async Task A_snapshot_is_saved_only_when_it_is_in_the_folder()
    {
        void Write(string name) => File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_saved, name)).FullName, "snapshot.pb"), "state");

        _adb.Reply = _ => { Write("clean"); return new ProcessResult(0, "OK\r\r\n", ""); };
        Assert.Null(await _snapshots.SaveAsync("Pixel", Serial, "clean"));
        Assert.Equal(["avd snapshot save clean"], _adb.Sent);
        Assert.Equal(["Success: Snapshot 'clean' saved."], _logged);

        // It says OK, but only the one from before is there.
        File.SetLastWriteTimeUtc(Path.Combine(_saved, "clean", "snapshot.pb"), DateTime.UtcNow.AddMinutes(-5));
        _adb.Reply = _ => new ProcessResult(0, "OK\r\r\n", "");
        Assert.Contains("isn't in the AVD's folder", await _snapshots.SaveAsync("Pixel", Serial, "clean"));
        Assert.Contains("isn't in the AVD's folder", await _snapshots.SaveAsync("Pixel", Serial, "other"));

        _adb.Reply = _ => { Write("full"); return new ProcessResult(0, "KO: no space left\r\r\n", ""); };
        Assert.Equal("KO: no space left", await _snapshots.SaveAsync("Pixel", Serial, "full"));
        Assert.Equal("Error: Couldn't save the snapshot 'full': KO: no space left", _logged[^1]);

        _adb.Sent.Clear();
        Assert.NotNull(await _snapshots.SaveAsync("Pixel", Serial, ".."));
        Assert.Empty(_adb.Sent);
    }

    [Theory]
    [InlineData("OK\r\r\n", null)]
    [InlineData("KO: Snapshot 'clean' does not exist\r\r\n", "KO: Snapshot 'clean' does not exist")]
    [InlineData("", NoReason)]
    public async Task Loading_a_snapshot_reports_what_the_console_said(string reply, string? problem)
    {
        _adb.Reply = _ => new ProcessResult(0, reply, "");
        Assert.Equal(problem, await _snapshots.LoadAsync(Serial, "clean"));
        Assert.Equal(problem is null ? "Success: Snapshot 'clean' loaded." : $"Error: Couldn't load the snapshot 'clean': {problem}", Assert.Single(_logged));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("other")]
    [InlineData("")]
    public void Deleting_takes_only_a_snapshot_that_is_listed(string name)
    {
        Directory.CreateDirectory(Path.Combine(_saved, "clean"));
        File.WriteAllText(Path.Combine(_dir, "Pixel.avd", "config.ini"), "");
        Assert.False(_snapshots.Delete("Pixel", name));
        Assert.True(File.Exists(Path.Combine(_dir, "Pixel.avd", "config.ini")));
        Assert.True(_snapshots.Delete("Pixel", "clean"));
        Assert.Empty(Directory.GetDirectories(_saved));
    }

    [Theory]
    [InlineData("snap\n")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("snap.")]
    [InlineData(" snap")]
    [InlineData("snap ")]
    public void A_name_that_makes_another_folder_is_refused(string name) => Assert.False(SnapshotService.IsSafeSnapshotName(name));

    [Theory]
    [InlineData("OK: killing emulator, bye bye\r\r\n", true)]
    [InlineData("", true)] // The emulator can be gone before its answer arrives.
    [InlineData("KO: authentication token does not match\r\r\n", false)]
    public async Task An_emulator_that_refuses_to_stop_was_not_told(string reply, bool told)
    {
        _adb.Reply = _ => new ProcessResult(0, reply, "");
        Assert.Equal(told, await _adb.ShutDownEmulatorAsync(Serial));
    }

    [Fact]
    public async Task A_recipe_step_fails_when_the_console_refuses_it()
    {
        var recipes = new RecipeService(_adb, null!, null!, _console, _log);
        var recipe = new Recipe
        {
            Steps =
            [
                new RecipeStep { Action = "console", Args = new() { ["command"] = "power capacity 200" } },
                new RecipeStep { Action = "console", Args = new() { ["command"] = "power capacity 50" } },
            ],
        };
        _adb.Reply = command => new ProcessResult(0, command.EndsWith("200") ? "KO: invalid percentage\r\r\n" : "OK\r\r\n", "");

        var result = await recipes.RunAsync(recipe, Serial);

        Assert.Equal((1, 1), (result.Completed, result.Failed));
        Assert.Contains("Warning: KO: invalid percentage", _logged);
    }

    [Fact]
    public async Task The_Console_page_stops_at_a_refusal_and_shows_it()
    {
        var monitor = new DeviceMonitor(_adb, _log, new SdkLocator(_dir, _dir));
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.Changed += _ => seen.TrySetResult();
        using (var stop = new CancellationTokenSource())
        {
            var polling = monitor.RunAsync(stop.Token);
            await seen.Task.WaitAsync(TimeSpan.FromSeconds(30));
            stop.Cancel();
            await polling;
        }
        var vm = new ConsoleViewModel(_console, _adb, monitor, new ActiveDeviceContext(), new NetworkProfileService(_log), _log, new AppLifetime(_log))
        {
            BatteryPercent = 40, PowerStatus = "charging", AccelX = 1.5, AccelY = 9.8, AccelZ = 0,
        };

        await vm.SetBatteryCommand.ExecuteAsync(null);
        Assert.Equal(["power capacity 40", "power status charging"], _adb.Sent);
        Assert.Equal("OK\nOK", vm.LastResult);
        Assert.Equal("Info: power capacity 40, status charging", _logged[^1]);

        _adb.Sent.Clear();
        _adb.Reply = _ => new ProcessResult(0, "KO: no battery\r\r\n", "");
        await vm.SetBatteryCommand.ExecuteAsync(null);
        Assert.Equal(["power capacity 40"], _adb.Sent);
        Assert.Equal("KO: no battery", vm.LastResult);
        Assert.Equal("Error: power capacity 40, status charging: KO: no battery", _logged[^1]);

        _adb.Sent.Clear();
        var culture = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            await vm.SetAccelerometerCommand.ExecuteAsync(null);
        }
        finally { Thread.CurrentThread.CurrentCulture = culture; }
        Assert.Equal(["sensor set acceleration 1.50:9.80:0.00"], _adb.Sent);
    }

    private sealed class FakeAdb() : AdbService(new SdkLocator("", ""), new LogService())
    {
        public List<string> Sent { get; } = [];
        public Func<string, ProcessResult> Reply { get; set; } = _ => new ProcessResult(0, "OK\r\r\n", "");

        public override Task<List<Device>> ListDevicesAsync(CancellationToken ct = default)
            => Task.FromResult(new List<Device> { new(Serial, "device", "", "", true) });

        public override Task<ProcessResult> ShellAsync(string serial, string command, CancellationToken ct = default)
            => Task.FromResult(new ProcessResult(0, "", ""));

        public override Task<ProcessResult> EmuKillAsync(string serial, CancellationToken ct = default) => Task.FromResult(Reply("kill"));

        public override Task<ProcessResult> EmuAsync(string serial, IReadOnlyList<string> command, CancellationToken ct = default)
        {
            Sent.Add(string.Join(' ', command));
            return Task.FromResult(Reply(Sent[^1]));
        }
    }
}
