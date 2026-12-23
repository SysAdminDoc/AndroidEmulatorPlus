using System.Formats.Tar;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using AndroidEmulatorPlus.Helpers;
using AndroidEmulatorPlus.Models;
using AndroidEmulatorPlus.Services;
using Xunit;

namespace AndroidEmulatorPlus.Tests;

/// <summary>What a migration's receipt says after a run that failed, stopped or was retried.</summary>
public sealed class MigrationRunnerTests
{
    private const string A = "com.example.runner.a", B = "com.example.runner.b";
    private static readonly string[] AllLegs = ["apk", "internal", "external", "obb"];

    private readonly ScriptedAdb _adb = new();
    private readonly List<MigrationReceipt> _saved = [];

    private Task<MigrationReceipt> RunAsync(MigrationPlan plan, CancellationToken ct = default)
        => new MigrationRunner(new MigrationService(_adb, new LogService()) { MissingRetryDelay = TimeSpan.Zero }, new LogService())
            .RunAsync(plan, null, _saved.Add, ct);

    private static MigrationPlan Plan(params (string Package, string[] Legs)[] items)
        => new("phone", "emulator-5554", items.Select(i => new MigrationItem(i.Package, i.Legs)).ToList());

    private static string Statuses(MigrationReceipt receipt, string package)
        => string.Join(" ", receipt.Packages.Single(p => p.Package == package).Legs.Select(l => $"{l.Leg}={l.Status}"));

    [Fact]
    public async Task A_full_run_copies_every_part_in_order()
    {
        var receipt = await RunAsync(Plan((A, ["obb", "external", "internal", "apk"])));

        Assert.Equal("apk=success internal=success external=success obb=success", Statuses(receipt, A));
        Assert.Equal(("completed", 1, 0), (receipt.Status, receipt.SuccessCount, receipt.FailCount));
        Assert.Equal(AllLegs, receipt.Scopes);
        Assert.All(receipt.Packages[0].Legs, l => Assert.Null(l.RetryCommand));
        Assert.Same(receipt, _saved[^1]);
    }

    [Fact]
    public async Task Data_held_back_by_a_failed_APK_is_listed_and_retried()
    {
        _adb.Install = _ => new ProcessResult(1, "", "Failure [INSTALL_FAILED_OLDER_SDK]");

        var receipt = await RunAsync(Plan((A, AllLegs)));

        Assert.Equal("apk=failed internal=not-attempted external=success obb=success", Statuses(receipt, A));
        Assert.Equal(1, receipt.FailCount);
        var again = Assert.Single(MigrationRunner.Unfinished(receipt));
        Assert.Equal(["apk", "internal"], again.Legs);
        Assert.All(receipt.Packages[0].Legs.Where(l => !l.Success), l => Assert.Contains($"--leg {l.Leg}", l.RetryCommand));
    }

    [Fact]
    public async Task A_canceled_run_keeps_what_finished_and_lists_the_rest()
    {
        using var cts = new CancellationTokenSource();
        _adb.OnPull = remote =>
        {
            if (!remote.EndsWith("_ext.tar")) return;
            cts.Cancel();
            throw new OperationCanceledException();
        };

        var receipt = await RunAsync(Plan((A, AllLegs), (B, ["apk"])), cts.Token);

        Assert.True(receipt.Cancelled);
        Assert.Equal("cancelled", receipt.Status);
        Assert.Equal("apk=success internal=success external=interrupted obb=not-attempted", Statuses(receipt, A));
        Assert.Equal("apk=not-attempted", Statuses(receipt, B));
        Assert.Equal([A, B], MigrationRunner.Unfinished(receipt).Select(i => i.Package));
        Assert.Same(receipt, _saved[^1]);
    }

    [Theory]
    [InlineData("phone")]
    [InlineData("emulator-5554")]
    public async Task A_device_that_disconnects_ends_the_run(string lost)
    {
        _adb.OnPull = remote =>
        {
            if (!remote.EndsWith("_ext.tar")) return;
            _adb.Devices.RemoveAll(d => d.Serial == lost);
            throw new IOException("device not found");
        };

        var receipt = await RunAsync(Plan((A, AllLegs), (B, ["apk"])));

        Assert.Equal(("stopped", false), (receipt.Status, receipt.Cancelled));
        Assert.Equal("apk=success internal=success external=interrupted obb=not-attempted", Statuses(receipt, A));
        Assert.Equal($"{lost} disconnected", receipt.Packages[0].Legs[2].Error);
        Assert.Equal("apk=not-attempted", Statuses(receipt, B));
        Assert.DoesNotContain(_adb.Commands, c => c.Contains(B));
        Assert.Same(receipt, _saved[^1]);
    }

    [Fact]
    public async Task A_device_that_goes_offline_between_apps_ends_the_run()
    {
        _adb.OnPull = _ => _adb.Devices[0] = _adb.Devices[0] with { State = "offline" };
        var receipt = await RunAsync(Plan((A, ["obb"]), (B, ["obb"])));
        Assert.Equal(("stopped", "obb=success", "obb=not-attempted"), (receipt.Status, Statuses(receipt, A), Statuses(receipt, B)));
    }

    [Fact]
    public async Task One_part_that_throws_does_not_stop_the_others()
    {
        _adb.OnPull = remote => { if (remote.EndsWith($"{A}.tar")) throw new IOException("disk went away"); };

        var receipt = await RunAsync(Plan((A, ["internal", "obb"]), (B, ["internal"])));

        Assert.Equal("internal=failed obb=success", Statuses(receipt, A));
        Assert.Equal("disk went away", receipt.Packages[0].Legs[0].Error);
        Assert.Equal("internal=success", Statuses(receipt, B));
    }

    [Fact]
    public async Task The_receipt_on_disk_is_current_before_and_after_each_part()
    {
        await RunAsync(Plan((A, ["apk", "obb"]), (B, ["apk"])));

        Assert.Equal(
            ["apk=not-attempted obb=not-attempted", "apk=interrupted obb=not-attempted", "apk=success obb=not-attempted",
             "apk=success obb=interrupted", "apk=success obb=success"],
            _saved.Take(5).Select(r => Statuses(r, A)));
        Assert.Equal("apk=not-attempted", Statuses(_saved[4], B));
        Assert.All(_saved.SkipLast(1), r => Assert.Equal("in_progress", r.Status));
        Assert.Single(_saved.Select(r => r.ReceiptId).Distinct());
    }

    [Theory]
    [InlineData("flags=[ HAS_CODE ]", false, "skipped", true)]
    [InlineData("flags=[ HAS_CODE ]", true, "success", true)]
    [InlineData("nothing readable", false, "failed", false)]
    [InlineData("nothing readable", true, "success", true)]
    public async Task Backup_policy_decides_about_internal_data(string dump, bool force, string status, bool ok)
    {
        _adb.Dump = dump;
        var receipt = await RunAsync(Plan((A, ["internal"])) with { CopyNoBackupData = force });
        Assert.Equal($"internal={status}", Statuses(receipt, A));
        Assert.Equal(ok, receipt.Packages[0].Success);
    }

    [Fact]
    public async Task A_retry_changes_only_what_it_copies_again()
    {
        _adb.Install = apks => apks.Any(p => p.Contains(B)) ? new ProcessResult(1, "", "Failure") : new ProcessResult(0, "Success", "");
        var first = await RunAsync(Plan((A, ["apk", "obb"]), (B, ["apk", "obb"])) with { TargetAvd = "Pixel" });
        MigrationService.AddValidation(first,
        [
            new MigrationService.PostRestoreCheck(A, true, 1, true, ""),
            new MigrationService.PostRestoreCheck(B, true, 1, false, ""),
        ]);
        _adb.Install = _ => new ProcessResult(0, "Success", "");
        _adb.Commands.Clear();

        var second = await RunAsync(new MigrationPlan("phone", "emulator-5554", MigrationRunner.Unfinished(first)) { Prior = first });

        Assert.Equal((first.ReceiptId, "Pixel", 2, 0), (second.ReceiptId, second.TargetAvd, second.SuccessCount, second.FailCount));
        Assert.Equal("apk=success obb=success", Statuses(second, B));
        Assert.Equal([A], second.Validation.Select(v => v.Package));
        Assert.Equal(first.ValidationTimestamp, second.ValidationTimestamp);
        Assert.DoesNotContain(_adb.Commands, c => c.Contains(A) || c.Contains("tar -cf"));
    }

    [Theory]
    [InlineData("external", "ext")]
    [InlineData("obb", "obb")]
    public async Task Shared_storage_counts_as_empty_only_when_the_phone_says_so(string leg, string name)
    {
        var svc = new MigrationService(_adb, new LogService());
        Task<TransferResult> Run() => svc.TransferLegAsync("phone", "emulator-5554", A, leg, CancellationToken.None);

        _adb.On = c => c.StartsWith("if [ -d") ? new ProcessResult(0, "no\n", "") : null;
        Assert.Equal((true, $"no {name} dir"), ((await Run()).Success, (await Run()).Detail));

        // A phone that restarted and hasn't been unlocked yet has no shared storage to look in.
        _adb.On = c => c.StartsWith("if [ -d") ? new ProcessResult(0, "locked\n", "") : null;
        var locked = await Run();
        Assert.False(locked.Success);
        Assert.Contains("unlock the phone", locked.Detail);

        _adb.On = c => c.StartsWith("if [ -d") ? new ProcessResult(127, "", "su: inaccessible or not found\nmore") : null;
        var noRoot = await Run();
        Assert.False(noRoot.Success);
        Assert.EndsWith("su: inaccessible or not found", noRoot.Detail);

        _adb.On = c => c.StartsWith("stat -c %s") ? new ProcessResult(1, "", "stat: gone") : null;
        Assert.False((await Run()).Success);

        _adb.On = c => c.Contains("tar -xf") ? new ProcessResult(0, "ROLLED_BACK\n", "TOKEN") : null;
        Assert.False((await Run()).Success);
    }

    [Fact]
    public async Task A_phone_that_did_not_answer_about_tar_is_asked_again()
    {
        var svc = new MigrationService(_adb, new LogService());
        Task<TransferResult> Run() => svc.TransferLegAsync("phone", "emulator-5554", A, "internal", CancellationToken.None);

        _adb.On = c => c.StartsWith("tar --help") ? new ProcessResult(1, "", "error: device offline") : null;
        Assert.False((await Run()).Success);
        Assert.DoesNotContain(_adb.Commands, c => c.Contains("tar -cf"));

        _adb.On = null;
        Assert.True((await Run()).Success);
        Assert.Contains(_adb.Commands, c => c.Contains("tar --exclude="));
    }

    [Fact]
    public async Task An_old_tar_leaves_out_only_the_apps_own_cache_folders()
    {
        _adb.On = c => c.StartsWith("tar --help") ? new ProcessResult(0, "NO\n", "") : null;

        Assert.True((await new MigrationService(_adb, new LogService())
            .TransferLegAsync("phone", "emulator-5554", A, "internal", CancellationToken.None)).Success);

        var tar = Assert.Single(_adb.Commands, c => c.Contains("tar -cf"));
        Assert.Contains($"-path '{A}/cache'", tar);
        Assert.DoesNotContain("-name", tar);
    }

    [Fact]
    public async Task A_TAR_that_stays_on_the_phone_is_reported()
    {
        var log = new LogService();
        var warnings = new List<string>();
        log.EntryAdded += e => { if (e.Level == LogLevel.Warning) warnings.Add(e.Text); };
        _adb.On = c => c.StartsWith("rm -f") ? new ProcessResult(1, "", "rm: Read-only file system") : null;

        Assert.True((await new MigrationService(_adb, log)
            .TransferLegAsync("phone", "emulator-5554", A, "internal", CancellationToken.None)).Success);

        Assert.Contains(warnings, w => w.Contains($"/sdcard/{A}.tar on phone") && w.Contains("Read-only file system"));
    }

    [Theory]
    [InlineData("apk")]
    [InlineData("internal")]
    [InlineData("external")]
    [InlineData("obb")]
    public async Task Nothing_stays_on_the_PC_after_a_canceled_part(string leg)
    {
        using var cts = new CancellationTokenSource();
        string? folder = null;
        _adb.OnPullTo = local =>
        {
            folder = Path.GetDirectoryName(local);
            cts.Cancel();
            throw new OperationCanceledException();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new MigrationService(_adb, new LogService())
            .TransferLegAsync("phone", "emulator-5554", A, leg, cts.Token));

        Assert.NotNull(folder);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void A_receipt_that_cannot_be_written_leaves_the_last_one_whole()
    {
        var dir = Directory.CreateTempSubdirectory("aep-receipt-").FullName;
        try
        {
            var svc = new MigrationService(_adb, new LogService()) { ReceiptDirectory = dir };
            var receipt = MigrationService.BuildReceipt("p", "e", ["apk"], [], cancelled: false);
            var path = svc.WriteReceipt(receipt);

            var newer = MigrationService.BuildReceipt("p", "changed", ["apk"], [], cancelled: false, receiptId: receipt.ReceiptId);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.ThrowsAny<Exception>(() => svc.WriteReceipt(newer));

            Assert.Equal("e", svc.ReadLatestReceipt()?.TargetSerial);
            Assert.Equal([path], Directory.GetFiles(dir));

            svc.WriteReceipt(newer);
            Assert.Equal("changed", svc.ReadLatestReceipt()?.TargetSerial);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("4096\t/data/data/x\n", 4096L)]
    [InlineData("3k\t/data/data/x\n", 3072L)]
    [InlineData("0\n", 0L)]
    [InlineData("", null)]
    public async Task Folder_sizes_say_when_they_are_unknown(string answer, long? expected)
    {
        _adb.On = c => c.Contains("du -sb") ? new ProcessResult(0, answer, "") : null;
        Assert.Equal(expected, await _adb.DirectorySizeAsync("phone", "/data/data", A));
        Assert.Equal(expected ?? 0, await _adb.DataSizeAsync("phone", A));
    }

    [Theory]
    [InlineData("apk")]
    [InlineData("internal")]
    [InlineData("external")]
    [InlineData("obb")]
    public async Task Two_runs_of_the_same_app_do_not_share_files(string leg)
    {
        TransferResult? other = null;
        _adb.OnPull = _ => other = new MigrationService(new ScriptedAdb(), new LogService())
            .TransferLegAsync("phone 2", "emulator-5556", A, leg, CancellationToken.None).GetAwaiter().GetResult();

        var first = await new MigrationService(_adb, new LogService())
            .TransferLegAsync("phone", "emulator-5554", A, leg, CancellationToken.None);

        Assert.Equal((true, true), (first.Success, other?.Success));
    }

    [Fact]
    public void Validation_leaves_the_runs_own_status_alone()
    {
        var receipt = MigrationService.BuildReceipt("p", "e", ["apk"], [], cancelled: true);
        MigrationService.AddValidation(receipt, [new MigrationService.PostRestoreCheck(A, true, 1, true, "")]);
        Assert.Equal("cancelled", receipt.Status);
        Assert.NotNull(receipt.ValidationTimestamp);
    }

    [Theory]
    [InlineData("E/AndroidRuntime( 1): Process: com.example.runner.a, PID: 7", true)]
    [InlineData("E/AndroidRuntime( 1): Process: com.example.runner.a:sync, PID: 7", true)]
    [InlineData("E/ActivityManager( 1): ANR in com.example.runner.a (com.example.runner.a/.Main)", true)]
    [InlineData("F/DEBUG   ( 1): pid: 7, tid: 7, name: runner.a  >>> com.example.runner.a <<<", true)]
    [InlineData("F/DEBUG   ( 1): pid: 7, tid: 9, name: Render  >>> com.example.runner.a:gpu <<<", true)]
    [InlineData("F/DEBUG   ( 1): pid: 7, tid: 7, name: other  >>> com.example.runner.a.other <<<", false)]
    [InlineData("E/AndroidRuntime( 1): Process: com.example.runner.a.other, PID: 7", false)]
    [InlineData("E/AndroidRuntime( 1): Process: com.example.runner.app, PID: 7", false)]
    [InlineData("E/ActivityManager( 1): Unable to start service com.example.runner.a", false)]
    public void Only_the_apps_own_crashes_count(string line, bool crashed)
        => Assert.Equal(crashed, MigrationService.CrashedIn("--------- beginning of crash\n" + line, A));

    [Fact]
    public async Task Validation_reports_a_crash_and_stops_when_canceled()
    {
        var svc = new MigrationService(_adb, new LogService());
        _adb.On = c => c.StartsWith("logcat -d") ? new ProcessResult(0, $"E/AndroidRuntime( 1): Process: {A}, PID: 7\n", "") : null;
        Assert.False((await svc.ValidateRestoredPackagesAsync("emulator-5554", [A], CancellationToken.None))[0].LaunchedOk);

        _adb.On = null;
        Assert.True((await svc.ValidateRestoredPackagesAsync("emulator-5554", [A], CancellationToken.None))[0].LaunchedOk);

        // The emulator goes down after the launch, or never launched anything.
        _adb.On = c => c.StartsWith("logcat -d") ? new ProcessResult(1, "", "adb: device offline") : null;
        var down = (await svc.ValidateRestoredPackagesAsync("emulator-5554", [A], CancellationToken.None))[0];
        Assert.False(down.LaunchedOk);
        Assert.Contains("device offline", down.LogcatErrors);
        _adb.On = c => c.StartsWith("monkey") ? new ProcessResult(0, "", "") : null;
        Assert.False((await svc.ValidateRestoredPackagesAsync("emulator-5554", [A], CancellationToken.None))[0].LaunchedOk);

        _adb.On = c => c.StartsWith("monkey") ? throw new OperationCanceledException() : null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => svc.ValidateRestoredPackagesAsync("emulator-5554", [A], CancellationToken.None));
    }

    [Fact]
    public async Task Dry_run_counts_only_the_chosen_parts_and_owns_up_to_unknown_sizes()
    {
        var svc = new MigrationService(_adb, new LogService());
        _adb.On = c => c.Contains("du -sb") && c.Contains(B) ? new ProcessResult(1, "", "su: denied")
            : c.Contains("du -sb") ? new ProcessResult(0, "3k\t/data\n", "") : null;

        var result = await svc.DryRunAsync("phone", "emulator-5554",
            [new MigrationItem(A, ["internal"]), new MigrationItem(B, ["obb"])], false, CancellationToken.None);

        Assert.Equal((3072L, 0L, 0L, 0L), (result.InternalBytes, result.ApkBytes, result.ExternalBytes, result.ObbBytes));
        Assert.Equal(1, result.UnknownSizeCount);
        Assert.Contains("1 size(s) couldn't be read", result.Summary);
        Assert.Equal(["internal", "obb"], result.Scopes);
    }

    [Fact]
    public async Task Dry_run_blocks_when_the_phone_has_no_room_for_the_archive()
    {
        _adb.On = c => c.Contains("du -sb") ? new ProcessResult(0, "9000000\t/data\n", "") : null;
        _adb.FreeKb = serial => serial == "phone" ? 1000 : 1000000;

        var result = await new MigrationService(_adb, new LogService()).DryRunAsync("phone", "emulator-5554",
            [new MigrationItem(A, ["internal"])], false, CancellationToken.None);

        Assert.Contains("phone's free space", Assert.Single(result.Blockers));
    }

    [Fact]
    public async Task Receipt_hashes_can_be_checked_with_sha256sum()
    {
        var dir = Directory.CreateTempSubdirectory("aep-hash-").FullName;
        try
        {
            string one = Path.Combine(dir, "base.apk"), two = Path.Combine(dir, "split.apk");
            File.WriteAllText(one, "abc");
            File.WriteAllText(two, "");
            const string abc = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
            const string empty = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

            Assert.Equal(abc, await MigrationService.Sha256Async([one]));
            var listing = Encoding.UTF8.GetBytes($"{abc}  base.apk\n{empty}  split.apk\n");
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(listing)), await MigrationService.Sha256Async([two, one]));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Retry_commands_quote_serials()
        => Assert.EndsWith("--phone \"adb-1 (2)._adb-tls-connect._tcp\" --emulator \"emulator-5554\" --package com.x --leg apk",
            MigrationService.BuildRetryCommand("adb-1 (2)._adb-tls-connect._tcp", "emulator-5554", "com.x", "apk"));

    [Theory]
    [InlineData("--headless", "--migrate")]
    [InlineData("--headless", "--migrate", "--phone", "x", "--emulator", "y", "--package", "com.x")]
    [InlineData("--headless", "--migrate", "--phone", "x", "--emulator", "y", "--package", "com.x", "--leg", "everything")]
    [InlineData("--headless", "--migrate", "--phone", "x", "--emulator", "y", "--package", "a;b", "--leg", "apk")]
    public async Task Headless_migrate_with_a_missing_or_wrong_option_exits_2(params string[] args)
        => Assert.Equal(2, await HeadlessRunner.RunAsync(args));

    [Fact]
    public async Task Headless_migrate_exits_with_the_result()
    {
        await WithReceipts(async mig =>
        {
            Assert.Equal(0, await Headless(mig, "obb"));
            Assert.Null(mig.ReadLatestReceipt());
            _adb.On = c => c.Contains("tar -cf") ? new ProcessResult(1, "", "tar: no space") : null;
            Assert.Equal(1, await Headless(mig, "obb"));
            _adb.On = null;
            _adb.OnPull = _ => throw new IOException("disk went away");
            Assert.Equal(1, await Headless(mig, "obb"));
        });
    }

    [Fact]
    public Task Headless_migrate_asks_before_it_copies_data_an_app_keeps_out_of_backups() => WithReceipts(async mig =>
    {
        _adb.Dump = "flags=[ HAS_CODE ]";
        Assert.Equal(1, await Headless(mig, "internal"));
        Assert.DoesNotContain(_adb.Commands, c => c.Contains(" -cf "));
        Assert.Equal(0, await Headless(mig, "internal", force: true));
        Assert.Contains(_adb.Commands, c => c.Contains(" -cf "));

        Assert.EndsWith("--leg internal --force-no-backup", MigrationService.BuildRetryCommand("p", "e", A, "internal", copyNoBackupData: true));
        Assert.EndsWith("--leg obb", MigrationService.BuildRetryCommand("p", "e", A, "obb", copyNoBackupData: true));
    });

    [Theory]
    [InlineData("Pixel", true)]
    [InlineData("Tablet", false)] // another AVD has the serial now
    public Task Headless_migrate_marks_the_part_as_done_in_its_receipt(string running, bool recorded) => WithReceipts(async mig =>
    {
        _adb.Install = _ => new ProcessResult(1, "", "Failure");
        mig.WriteReceipt(await RunAsync(Plan((A, ["apk", "obb"]), (B, ["apk"])) with { TargetAvd = "Pixel" }));
        _adb.Install = _ => new ProcessResult(0, "Success", "");
        _adb.Avd = running;

        Assert.Equal(0, await Headless(mig, "apk"));

        var receipt = mig.ReadLatestReceipt()!;
        Assert.Equal(recorded ? "apk=success obb=success" : "apk=failed obb=success", Statuses(receipt, A));
        Assert.Equal("apk=failed", Statuses(receipt, B));
    });

    private Task<int> Headless(MigrationService mig, string leg, bool force = false)
        => HeadlessRunner.RunMigrateLegAsync(mig, _adb, new LogService(), "phone", "emulator-5554", A, leg, force);

    private async Task WithReceipts(Func<MigrationService, Task> test)
    {
        var dir = Directory.CreateTempSubdirectory("aep-receipts-").FullName;
        try { await test(new MigrationService(_adb, new LogService()) { ReceiptDirectory = dir }); }
        finally { Directory.Delete(dir, true); }
    }
}

/// <summary>A phone and an emulator that answer every command well unless told otherwise.</summary>
internal sealed class ScriptedAdb : AdbService
{
    public ScriptedAdb() : base(new SdkLocator(), new LogService()) { }

    public Func<string, ProcessResult?>? On { get; set; }
    public Func<string[], ProcessResult> Install { get; set; } = _ => new ProcessResult(0, "Success", "");
    public Action<string>? OnPull { get; set; }
    public Action<string>? OnPullTo { get; set; }
    public Func<string, long> FreeKb { get; set; } = _ => 100_000_000;
    public string Dump { get; set; } = "flags=[ ALLOW_BACKUP ]";
    /// <summary>Runs before a command answers, for example to hold it up.</summary>
    public Func<string, CancellationToken, Task>? Before { get; set; }
    public string Avd { get; set; } = "";
    public List<Device> Devices { get; } = [new("phone", "device", "", "", false), new("emulator-5554", "device", "", "", true)];
    public System.Collections.Concurrent.ConcurrentQueue<string> Commands { get; } = [];

    public override Task<List<Device>> ListDevicesAsync(CancellationToken ct = default) => Task.FromResult(Devices.ToList());

    public override async Task<ProcessResult> ShellAsync(string serial, string command, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Commands.Enqueue(command);
        if (Before is { } before) await before(command, ct);
        if (On?.Invoke(command) is { } scripted) return scripted;
        var answer = command switch
        {
            _ when command.Contains("tar -xf") => "OK",
            _ when command.Contains("du -sb") => "4096\t/data",
            _ when command.StartsWith("if [ -d") => "yes",
            _ when command.StartsWith("stat -c %u") => "10001",
            _ when command.StartsWith("stat -c %s") => "2048",
            _ when command.StartsWith("pm dump") => Dump,
            _ when command.StartsWith("pm path") => $"package:/data/app/{command.Split('\'')[1]}/base.apk",
            _ when command.StartsWith("df ") => FreeKb(serial).ToString(),
            _ when command.StartsWith("tar --help") => "--exclude",
            _ when command.StartsWith("getprop") => Avd,
            _ when command.StartsWith("monkey") => "Events injected: 1",
            "id" => "uid=0(root)",
            _ => "",
        };
        return new ProcessResult(0, answer + "\n", "");
    }

    // The emulator's console says nothing here. The real one would be asked otherwise.
    public override Task<ProcessResult> EmuAsync(string serial, IReadOnlyList<string> command, CancellationToken ct = default)
        => Task.FromResult(new ProcessResult(1, "", "no console"));

    public override Task<ProcessResult> RootShellAsync(string serial, string command, CancellationToken ct = default)
        => ShellAsync(serial, command, ct);

    public override Task<ProcessResult> InstallAsync(string serial, IEnumerable<string> apkPaths, CancellationToken ct = default)
        => Task.FromResult(Install(apkPaths.ToArray()));

    public override Task<ProcessResult> PullAsync(string serial, string remote, string local, CancellationToken ct = default)
    {
        Commands.Enqueue("pull " + remote);
        WritePulledFile(remote, local);
        OnPull?.Invoke(remote);
        OnPullTo?.Invoke(local);
        return Task.FromResult(new ProcessResult(0, "", ""));
    }

    private static void WritePulledFile(string remote, string local)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        if (!remote.EndsWith(".tar"))
        {
            File.WriteAllText(local, "apk");
            return;
        }
        var package = Path.GetFileNameWithoutExtension(remote).Replace("_ext", "").Replace("_obb", "");
        using var writer = new TarWriter(File.Create(local), TarEntryFormat.Pax);
        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"{package}/file") { DataStream = new MemoryStream([1]) });
    }

    public override Task<ProcessResult> PushAsync(string serial, string local, string remote, CancellationToken ct = default)
        => Task.FromResult(new ProcessResult(0, "", ""));
}
