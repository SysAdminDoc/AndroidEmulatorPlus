using AndroidEmulatorPlus.Models;
using AndroidEmulatorPlus.Services;
using Xunit;

namespace AndroidEmulatorPlus.Tests;

public sealed class ActiveDeviceContextTests
{
    [Fact]
    public void Single_device_is_safe_default()
    {
        var context = new ActiveDeviceContext();
        var emulator = Device("emulator-5554", isEmulator: true);

        Assert.Equal(emulator, context.ResolveOnlineEmulator(new[] { emulator }));
    }

    [Fact]
    public void Multiple_devices_require_explicit_selection()
    {
        var context = new ActiveDeviceContext();
        var first = Device("emulator-5554", isEmulator: true);
        var second = Device("emulator-5556", isEmulator: true);

        Assert.Null(context.ResolveOnlineEmulator(new[] { first, second }));

        context.SelectEmulator(second);

        Assert.Equal(second, context.ResolveOnlineEmulator(new[] { first, second }));
        Assert.Equal("emulator-5556", context.SelectedEmulatorSerial);
    }

    [Fact]
    public void Disconnected_selection_does_not_fall_back_to_another_device()
    {
        var context = new ActiveDeviceContext();
        var selected = Device("emulator-5554", isEmulator: true);
        var replacement = Device("emulator-5556", isEmulator: true);
        context.SelectEmulator(selected);

        var current = new[] { replacement };

        Assert.Null(context.ResolveOnlineEmulator(current));
    }

    [Fact]
    public void Phone_and_emulator_selections_are_independent()
    {
        var context = new ActiveDeviceContext();
        var phone = Device("phone", isEmulator: false);
        var emulator = Device("emulator-5554", isEmulator: true);
        context.SelectPhone(phone);
        context.SelectEmulator(emulator);

        var current = new[] { phone, emulator };

        Assert.Equal(phone, context.ResolveOnlinePhone(current));
        Assert.Equal(emulator, context.ResolveOnlineEmulator(current));
    }

    [Fact]
    public void A_change_is_reported_only_for_the_kind_it_concerns()
    {
        var context = new ActiveDeviceContext();
        var phone = Device("phone", isEmulator: false);
        var first = Device("emulator-5554", isEmulator: true);
        var second = Device("emulator-5556", isEmulator: true);
        var changes = new List<string>();
        context.PhoneChanged += () => changes.Add("phone");
        context.EmulatorChanged += () => changes.Add("emulator");
        void AssertChanges(Action action, params string[] expected)
        {
            changes.Clear();
            action();
            Assert.Equal(expected, changes);
        }

        AssertChanges(() => context.Update([phone]), "phone");
        AssertChanges(() => context.Update([phone, first]), "emulator");
        AssertChanges(() => context.Update([phone, first, second]));
        AssertChanges(() => context.SelectEmulator(second), "emulator");
        AssertChanges(() => context.SelectEmulator(second));
        AssertChanges(() => context.Update([phone, second]));
        AssertChanges(() => context.Update([phone, second with { State = "offline" }]), "emulator");
        AssertChanges(() => context.Update([first]), "phone", "emulator");
        AssertChanges(() => context.Update([]), "emulator");
    }

    [Theory]
    [InlineData("offline", "phone isn't ready yet. adb says it's 'offline'.")]
    [InlineData("unauthorized", "phone hasn't allowed USB debugging from this PC yet. Accept the prompt on its screen.")]
    public void The_reason_names_what_is_wrong_with_the_device(string state, string reason)
    {
        var context = new ActiveDeviceContext();
        Device[] devices = [Device("phone", isEmulator: false) with { State = state }];
        context.Update(devices);

        Assert.Null(context.ResolveOnlinePhone(devices));
        Assert.Equal(reason, context.ExplainPhoneSelection(devices));
        Assert.Equal("No emulator is connected.", context.ExplainEmulatorSelection(devices));
    }

    [Fact]
    public void Several_devices_at_once_need_a_choice()
    {
        var context = new ActiveDeviceContext();
        Device[] devices = [Device("emulator-5554", isEmulator: true), Device("emulator-5556", isEmulator: true)];
        context.Update(devices);

        Assert.Null(context.SelectedEmulatorSerial);
        Assert.Equal("Several emulators are connected. Choose the emulator to use in the top bar.", context.ExplainEmulatorSelection(devices));
    }

    private static Device Device(string serial, bool isEmulator)
        => new(serial, "device", "", "", isEmulator);
}
