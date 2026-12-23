using System.IO;
using AndroidEmulatorPlus.Models;
using AndroidEmulatorPlus.Services;
using AndroidEmulatorPlus.ViewModels;
using CommunityToolkit.Mvvm.Input;
using Xunit;

namespace AndroidEmulatorPlus.Tests;

/// <summary>The Migrate tab's buttons, with a phone and an emulator that aren't real.</summary>
public sealed class MigrateViewModelTests : IDisposable
{
    private const string A = "com.example.vm.a", B = "com.example.vm.b";

    private readonly string _dir = Directory.CreateTempSubdirectory("aep-migrate-").FullName;
    private readonly ScriptedAdb _adb = new() { Avd = "Pixel" };
    private readonly LogService _log = new();
    private readonly MigrationService _mig;

    public MigrateViewModelTests()
    {
        _mig = new MigrationService(_adb, _log) { ReceiptDirectory = Path.Combine(_dir, "receipts") };
        Directory.CreateDirectory(Path.Combine(_dir, "platform-tools"));
        File.WriteAllText(Path.Combine(_dir, "platform-tools", "adb.exe"), "");
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private async Task<MigrateViewModel> CreateAsync()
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

        var vm = new MigrateViewModel(_adb, _mig, monitor, new ActiveDeviceContext(), _log, new CacheDiagnosticsService(_log), new NoToast(), new AppLifetime(_log));
        vm.Packages.Add(new AndroidApp { Package = A, IsSelected = true });
        vm.Packages.Add(new AndroidApp { Package = B, IsSelected = false });
        return vm;
    }

    /// <summary>A finished APK and an unfinished OBB, as left behind by an earlier session.</summary>
    private void WriteReceipt(bool obbDone, string avd = "Pixel")
        => _mig.WriteReceipt(MigrationService.BuildReceipt("phone", "emulator-5554", ["apk", "obb"],
        [
            new MigrationPackageReceipt { Package = B, Success = true, Legs = [new MigrationLegReceipt { Leg = "apk", Success = true, Status = "success" }] },
            new MigrationPackageReceipt
            {
                Package = A,
                Success = obbDone,
                Legs =
                [
                    new MigrationLegReceipt { Leg = "apk", Success = true, Status = "success" },
                    new MigrationLegReceipt { Leg = "obb", Success = obbDone, Status = obbDone ? "success" : "interrupted" },
                ],
            },
        ], cancelled: false, targetAvd: avd));

    private static IAsyncRelayCommand Command(MigrateViewModel vm, string name) => name switch
    {
        "migrate" => vm.MigrateCommand,
        "retry" => vm.RetryFailedCommand,
        "validate" => vm.ValidateRestoredCommand,
        _ => vm.DryRunCommand,
    };

    [Theory]
    [InlineData("migrate")]
    [InlineData("retry")]
    [InlineData("validate")]
    public async Task Only_one_operation_runs_and_it_can_be_canceled_from_the_start(string first)
    {
        WriteReceipt(obbDone: false);
        var vm = await CreateAsync();
        _adb.Commands.Clear();
        // Each of these asks for the AVD's name before anything else.
        _adb.Before = (command, ct) => command.StartsWith("getprop") ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;

        var running = Command(vm, first).ExecuteAsync(null);
        Assert.True(vm.IsBusy);
        foreach (var other in new[] { "migrate", "retry", "validate", "dry run" }.Where(n => n != first))
            await Command(vm, other).ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(vm.IsBusy);

        vm.CancelCommand.Execute(null);
        await running.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(vm.IsBusy);
        Assert.StartsWith("getprop", Assert.Single(_adb.Commands));

        _adb.Before = null;
        await vm.RetryFailedCommand.ExecuteAsync(null);
        Assert.False(vm.HasFailedReceipt);
    }

    [Fact]
    public async Task Unfinished_parts_are_offered_after_a_restart_and_then_copied()
    {
        WriteReceipt(obbDone: false);
        var vm = await CreateAsync();
        Assert.True(vm.HasFailedReceipt);
        Assert.StartsWith("1 package(s)", vm.FailedReceiptText);

        await vm.RetryFailedCommand.ExecuteAsync(null);

        Assert.False(vm.HasFailedReceipt);
        Assert.Equal([$"pull /sdcard/{A}_obb.tar"], _adb.Commands.Where(c => c.StartsWith("pull")));
        Assert.Equal((2, 0), (_mig.ReadLatestReceipt()!.SuccessCount, _mig.ReadLatestReceipt()!.FailCount));
    }

    [Fact]
    public async Task Nothing_is_offered_when_the_last_migration_finished()
    {
        WriteReceipt(obbDone: true);
        var vm = await CreateAsync();
        Assert.False(vm.HasFailedReceipt);
        await vm.RetryFailedCommand.ExecuteAsync(null);
        Assert.DoesNotContain(_adb.Commands, c => c.StartsWith("pull"));
    }

    [Theory]
    [InlineData("Tablet")]
    [InlineData("")] // it doesn't say which AVD it is
    public async Task A_retry_leaves_another_AVD_on_the_same_serial_alone(string running)
    {
        WriteReceipt(obbDone: false);
        var vm = await CreateAsync();
        _adb.Avd = running;

        await vm.RetryFailedCommand.ExecuteAsync(null);

        Assert.DoesNotContain(_adb.Commands, c => c.StartsWith("pull"));
        Assert.True(vm.HasFailedReceipt);
    }

    [Fact]
    public async Task Only_checked_apps_and_parts_are_copied()
    {
        var vm = await CreateAsync();
        vm.DoExternal = false;
        vm.DoObb = true;
        vm.Packages[0].MigrateApk = false;

        await vm.MigrateCommand.ExecuteAsync(null);

        var receipt = _mig.ReadLatestReceipt()!;
        Assert.Equal(("Pixel", "completed"), (receipt.TargetAvd, receipt.Status));
        Assert.Equal(["internal", "obb"], Assert.Single(receipt.Packages).Legs.Select(l => l.Leg));
        Assert.Equal(A, receipt.Packages[0].Package);
        Assert.False(vm.IsBusy);
    }

    private sealed class NoToast : ToastService
    {
        public override void Show(string title, string body) { }
    }
}
