using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Threading;
using AndroidEmulatorPlus.Helpers;
using AndroidEmulatorPlus.Models;
using AndroidEmulatorPlus.Services;
using AndroidEmulatorPlus.ViewModels;
using Xunit;

namespace AndroidEmulatorPlus.Tests;

/// <summary>What the user chose and checked has to survive other devices coming and going.</summary>
public sealed class DeviceChoiceTests : IDisposable
{
    private const string One = "com.example.one", Two = "com.example.two", Three = "com.example.three", New = "com.example.new";

    private static readonly Device PhoneA = new("AAAA", "device", "Pixel_9", "", false);
    private static readonly Device PhoneB = new("BBBB", "device", "Galaxy", "", false);
    private static readonly Device First = new("emulator-5554", "device", "", "", true);
    private static readonly Device Second = new("emulator-5556", "device", "", "", true);
    private static readonly Device Third = new("emulator-5558", "device", "", "", true);

    private readonly string _dir = Directory.CreateTempSubdirectory("aep-choice-").FullName;
    private readonly LogService _log = new();
    private readonly FakeAdb _adb = new();
    private readonly ActiveDeviceContext _context = new();
    private readonly DeviceMonitor _monitor;
    private readonly AppLifetime _lifetime;

    public DeviceChoiceTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "platform-tools"));
        File.WriteAllText(Path.Combine(_dir, "platform-tools", "adb.exe"), "");
        _monitor = new DeviceMonitor(_adb, _log, new SdkLocator(_dir, _dir));
        _lifetime = new AppLifetime(_log);
        foreach (var device in new[] { PhoneA, PhoneB, First, Second, Third }) _adb.Packages[device.Serial] = [One, Two, Three];
    }

    public void Dispose() => Directory.Delete(_dir, true);

    /// <summary>adb lists these devices from now on, and the app has seen it.</summary>
    private async Task ConnectAsync(params Device[] devices)
    {
        _adb.Devices = devices;
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void See(IReadOnlyList<Device> list)
        {
            try
            {
                _context.Update(list);
                seen.TrySetResult();
            }
            catch (Exception ex) { seen.TrySetException(ex); }
        }
        _monitor.Changed += See;
        using var stop = new CancellationTokenSource();
        var polling = _monitor.RunAsync(stop.Token);
        try { await seen.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
        finally
        {
            stop.Cancel();
            await polling;
            _monitor.Changed -= See;
        }
    }

    [Fact]
    public void The_top_bar_keeps_the_choice_until_that_device_disconnects() => OnWindowThread(() =>
    {
        var settings = new SettingsService(_log);
        settings.Current.AutoScrcpy = false;
        var vm = new MainViewModel(_log, null!, null!, null!, null!, null!, null!, null!, null!,
            new SdkLocator(_dir, _dir), _monitor, _context, _adb, null!, settings, null!, null!, _lifetime);
        // The same bindings as in the main window. Such a box writes back an empty choice when its list is refilled.
        var phones = Box(vm, nameof(vm.AvailablePhones), nameof(vm.SelectedPhone));
        var emulators = Box(vm, nameof(vm.AvailableEmulators), nameof(vm.SelectedEmulator));
        IReadOnlyList<Device> connected = [];
        void Connect(params Device[] devices) => vm.UpdateDevices(connected = devices);
        void AssertChosen(Device? phone, Device? emulator)
        {
            Assert.Equal(phone, phones.SelectedItem);
            Assert.Equal(emulator, emulators.SelectedItem);
            Assert.Equal(phone, vm.SelectedPhone);
            Assert.Equal(emulator, vm.SelectedEmulator);
            Assert.Equal(phone, _context.ResolvePhone(connected));
            Assert.Equal(emulator, _context.ResolveEmulator(connected));
        }

        // One of each needs no choice.
        Connect(First);
        AssertChosen(null, First);
        Connect(PhoneA, First);
        AssertChosen(PhoneA, First);
        Assert.False(vm.CanChoosePhone);
        Assert.False(vm.CanChooseEmulator);

        // The user picks the second emulator. Others come and go around it, and it's offline for a moment.
        Connect(PhoneA, First, Second);
        AssertChosen(PhoneA, First);
        Assert.True(vm.CanChooseEmulator);
        emulators.SelectedItem = Second;
        AssertChosen(PhoneA, Second);
        Assert.StartsWith(Second.Serial, vm.EmulatorStatusText);
        Connect(PhoneA, PhoneB, Third, First, Second);
        AssertChosen(PhoneA, Second);
        Connect(PhoneA, PhoneB, Second);
        AssertChosen(PhoneA, Second);
        phones.SelectedItem = PhoneB;
        AssertChosen(PhoneB, Second);
        Assert.StartsWith(PhoneB.Display, vm.PhoneStatusText);
        var offline = Second with { State = "offline" };
        Connect(PhoneA, PhoneB, offline);
        AssertChosen(PhoneB, offline);
        Assert.False(vm.HasEmulatorAttached);
        Connect(PhoneA, PhoneB, First, Second);
        AssertChosen(PhoneB, Second);
        Assert.True(vm.HasEmulatorAttached);

        // It disconnects. Nothing takes its place, not even an emulator that gets the same serial.
        Connect(PhoneA, PhoneB, First);
        AssertChosen(PhoneB, null);
        Assert.True(vm.CanChooseEmulator);
        Assert.False(vm.HasEmulatorAttached);
        Assert.Equal("choose an emulator", vm.EmulatorStatusText);
        // A recording on the one that's gone can still be stopped.
        Assert.False(vm.CanRecord);
        vm.IsRecording = true;
        Assert.True(vm.CanRecord);
        vm.IsRecording = false;
        Assert.Equal("emulator-5556 has disconnected. Choose the emulator to use in the top bar.", vm.EmulatorDetailText);
        Connect(PhoneA, PhoneB, First, Second);
        AssertChosen(PhoneB, null);
        emulators.SelectedItem = First;
        AssertChosen(PhoneB, First);
        Connect(PhoneA, First);
        AssertChosen(null, First);
        Assert.Equal("choose a phone", vm.PhoneStatusText);

        // Once none are left, one that's alone needs no choice again.
        Connect();
        AssertChosen(null, null);
        Assert.Equal("no phone", vm.PhoneStatusText);
        Assert.Equal("no emulator", vm.EmulatorStatusText);
        Connect(PhoneA, Third);
        AssertChosen(PhoneA, Third);
    });

    private MigrateViewModel Migrate() => new(_adb, new MigrationService(_adb, _log) { ReceiptDirectory = Path.Combine(_dir, "receipts") },
        _monitor, _context, _log, new CacheDiagnosticsService(_log), new NoToast(), _lifetime);

    private static string[] Checked(IEnumerable<AndroidApp> apps) => apps.Where(a => a.IsSelected).Select(a => a.Package).Order().ToArray();
    private static string[] Listed(IEnumerable<AndroidApp> apps) => apps.Select(a => a.Package).Order().ToArray();

    [Fact]
    public async Task Migrate_keeps_what_was_set_for_each_package_of_the_same_phone()
    {
        var vm = Migrate();
        await ConnectAsync(PhoneA, First);
        Assert.Equal([One, Three, Two], Listed(vm.Packages));
        Assert.Empty(Checked(vm.Packages));

        vm.Packages.Single(p => p.Package == One).IsSelected = true;
        vm.Packages.Single(p => p.Package == Two).MigrateObb = false;
        void AssertKept(params string[] listed)
        {
            Assert.Equal(listed, Listed(vm.Packages));
            Assert.Equal([One], Checked(vm.Packages));
            Assert.Equal([Two], vm.Packages.Where(p => !p.MigrateObb).Select(p => p.Package));
        }

        // One app is gone and another one is new. That one isn't checked either.
        _adb.Packages[PhoneA.Serial] = [New, Two, One];
        await vm.RefreshCommand.ExecuteAsync(null);
        AssertKept(New, One, Two);
        await ConnectAsync(PhoneA, First, Second);
        await ConnectAsync(PhoneA, Second);
        AssertKept(New, One, Two);
        Assert.Equal("emulator-5554 has disconnected. Choose the emulator to use in the top bar.", vm.EmuStatus);

        // The cable drops out for a moment.
        await ConnectAsync(Second);
        Assert.Empty(vm.Packages);
        Assert.Equal("No phone is connected.", vm.PhoneStatus);
        await ConnectAsync(PhoneA, Second);
        AssertKept(New, One, Two);

        // Another phone has its own apps.
        await ConnectAsync(PhoneA, PhoneB, Second);
        _context.SelectPhone(PhoneB);
        Assert.Equal([One, Three, Two], Listed(vm.Packages));
        Assert.Empty(Checked(vm.Packages));
        Assert.All(vm.Packages, p => Assert.True(p.MigrateObb));
    }

    [Fact]
    public async Task Select_all_leaves_hidden_packages_alone()
    {
        var vm = Migrate();
        await ConnectAsync(PhoneA, First);
        vm.Filter = "example.t";
        vm.SelectAllCommand.Execute(null);
        vm.Filter = "";
        Assert.Equal([Three, Two], Checked(vm.Packages));
        vm.SelectNoneCommand.Execute(null);
        Assert.Empty(Checked(vm.Packages));
    }

    [Fact]
    public async Task Migrate_shows_a_disconnect_once_the_running_operation_ends()
    {
        var vm = Migrate();
        await ConnectAsync(PhoneA, PhoneB, First);
        _context.SelectPhone(PhoneA);
        vm.Packages[0].IsSelected = true;
        _adb.Hold = command => command.StartsWith("getprop");
        var running = vm.MigrateCommand.ExecuteAsync(null);
        Assert.True(vm.IsBusy);

        await ConnectAsync(PhoneB, First);
        Assert.Equal(3, vm.Packages.Count);
        vm.CancelCommand.Execute(null);
        await running.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Empty(vm.Packages);
        Assert.Equal("Pixel_9 (AAAA) has disconnected. Choose the phone to use in the top bar.", vm.PhoneStatus);
    }

    [Fact]
    public async Task Apps_keeps_its_check_marks_for_the_same_emulator_only()
    {
        var vm = new AppsViewModel(new AppService(_adb, _log), _adb, _monitor, _context, _log, new PresetService(_log),
            new CacheDiagnosticsService(_log), null!, _lifetime);
        await ConnectAsync(First);
        Assert.Equal([One, Three, Two], Listed(vm.Apps));
        Assert.Empty(Checked(vm.Apps));
        vm.Apps.Single(a => a.Package == Two).IsSelected = true;

        _adb.Packages[First.Serial] = [New, Two, One];
        await vm.RefreshCommand.ExecuteAsync(null);
        await ConnectAsync(First, Second);
        Assert.Equal([New, One, Two], Listed(vm.Apps));
        Assert.Equal([Two], Checked(vm.Apps));

        // The other emulator has an app with that name too, and nobody checked it there.
        _adb.Hold = command => command.StartsWith("pm list packages");
        _context.SelectEmulator(Second);
        Assert.True(vm.IsBusy);
        Assert.Empty(vm.Apps);
        _adb.Hold = null;
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal([One, Three, Two], Listed(vm.Apps));
        Assert.Empty(Checked(vm.Apps));
        Assert.False(vm.IsBusy);

        // It disconnects while its list is loading.
        _adb.Hold = command => command.StartsWith("pm list packages");
        var loading = vm.RefreshCommand.ExecuteAsync(null);
        await ConnectAsync(First);
        await loading.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Empty(vm.Apps);
        Assert.False(vm.IsBusy);
    }

    private static ComboBox Box(MainViewModel vm, string items, string selected)
    {
        var box = new ComboBox();
        box.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(items) { Source = vm });
        box.SetBinding(Selector.SelectedItemProperty, new Binding(selected) { Source = vm });
        return box;
    }

    private static void OnWindowThread(Action test)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromMinutes(2)), "The test's window thread is stuck.");
        failure?.Throw();
    }

    private sealed class NoToast : ToastService
    {
        public override void Show(string title, string body) { }
    }

    /// <summary>Each device has its own packages. A held command answers only by being canceled.</summary>
    private sealed class FakeAdb() : AdbService(new SdkLocator("", ""), new LogService())
    {
        public IReadOnlyList<Device> Devices { get; set; } = [];
        public Dictionary<string, string[]> Packages { get; } = [];
        public Func<string, bool>? Hold { get; set; }

        public override Task<List<Device>> ListDevicesAsync(CancellationToken ct = default) => Task.FromResult(Devices.ToList());

        public override Task<string?> PlatformToolsVersionAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);

        public override async Task<ProcessResult> ShellAsync(string serial, string command, CancellationToken ct = default)
        {
            if (Hold?.Invoke(command) == true) await Task.Delay(Timeout.Infinite, ct);
            var answer = command switch
            {
                "pm list packages -3" => string.Join('\n', Packages[serial].Select(p => "package:" + p)),
                "id" => "uid=0(root)",
                _ => "",
            };
            return new ProcessResult(0, answer, "");
        }

        public override Task<ProcessResult> RootShellAsync(string serial, string command, CancellationToken ct = default)
            => ShellAsync(serial, command, ct);

        public override Task<ProcessResult> EmuAsync(string serial, IReadOnlyList<string> command, CancellationToken ct = default)
            => Task.FromResult(new ProcessResult(1, "", ""));
    }
}
