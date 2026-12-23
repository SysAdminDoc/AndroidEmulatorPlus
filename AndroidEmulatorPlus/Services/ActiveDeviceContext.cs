using AndroidEmulatorPlus.Models;

namespace AndroidEmulatorPlus.Services;

/// <summary>
/// Owns the phone and the emulator that every device-facing workflow uses. A device that's alone is chosen by itself.
/// With more than one, the user chooses in the top bar, and that choice only changes when the user changes it or the
/// device disconnects. Then nothing is chosen, so an operation can't end up on another device.
/// </summary>
public sealed class ActiveDeviceContext
{
    private readonly Choice _phone = new("phone");
    private readonly Choice _emulator = new("emulator");

    /// <summary>Another phone is chosen, or none, or its state changed.</summary>
    public event Action? PhoneChanged;

    /// <summary>Another emulator is chosen, or none, or its state changed.</summary>
    public event Action? EmulatorChanged;

    public string? SelectedPhoneSerial => _phone.Device?.Serial;
    public string? SelectedEmulatorSerial => _emulator.Device?.Serial;

    /// <summary>Takes over a new device list from adb.</summary>
    public void Update(IReadOnlyList<Device> devices)
    {
        if (_phone.Update(devices.Where(static d => !d.IsEmulator).ToList())) PhoneChanged?.Invoke();
        if (_emulator.Update(devices.Where(static d => d.IsEmulator).ToList())) EmulatorChanged?.Invoke();
    }

    /// <summary>The chosen phone, or the only one. Null when the user has to choose first.</summary>
    public Device? ResolvePhone(IEnumerable<Device> devices)
        => _phone.Resolve(devices.Where(static d => !d.IsEmulator).ToList());

    /// <summary>The chosen emulator, or the only one. Null when the user has to choose first.</summary>
    public Device? ResolveEmulator(IEnumerable<Device> devices)
        => _emulator.Resolve(devices.Where(static d => d.IsEmulator).ToList());

    public Device? ResolveOnlinePhone(IEnumerable<Device> devices)
    {
        var phone = ResolvePhone(devices);
        return phone?.IsOnline == true ? phone : null;
    }

    public Device? ResolveOnlineEmulator(IEnumerable<Device> devices)
    {
        var emulator = ResolveEmulator(devices);
        return emulator?.IsOnline == true ? emulator : null;
    }

    /// <summary>Why there's no phone to work with.</summary>
    public string ExplainPhoneSelection(IEnumerable<Device> devices)
        => _phone.Explain(devices.Where(static d => !d.IsEmulator).ToList());

    /// <summary>Why there's no emulator to work with.</summary>
    public string ExplainEmulatorSelection(IEnumerable<Device> devices)
        => _emulator.Explain(devices.Where(static d => d.IsEmulator).ToList());

    public void SelectPhone(Device? device)
    {
        if (_phone.Select(device)) PhoneChanged?.Invoke();
    }

    public void SelectEmulator(Device? device)
    {
        if (_emulator.Select(device)) EmulatorChanged?.Invoke();
    }

    private sealed class Choice(string kind)
    {
        public Device? Device { get; private set; }

        /// <summary>The chosen device that disconnected, until the user chooses again or none are left.</summary>
        private string? _lost;
        private bool _several;

        /// <summary>True when the device to work with, or the reason why there's none, is different now.</summary>
        public bool Update(List<Device> devices)
        {
            var before = (Device, _lost, _several);
            if (Device is { } chosen)
            {
                Device = devices.Find(d => d.Serial == chosen.Serial);
                if (Device is null) _lost = chosen.Display;
            }
            if (devices.Count == 0) _lost = null;
            // After a disconnect even the only one left waits for the user. An emulator that starts next can get the
            // same serial, so the same goes for a serial that comes back.
            if (Device is null && _lost is null && devices.Count == 1) Device = devices[0];
            _several = Device is null && devices.Count > 1;
            return before != (Device, _lost, _several);
        }

        public bool Select(Device? device)
        {
            var before = (Device?.Serial, _lost);
            Device = device;
            _lost = null;
            return before != (Device?.Serial, _lost);
        }

        public Device? Resolve(List<Device> devices)
        {
            if (Device is { } chosen) return devices.Find(d => d.Serial == chosen.Serial);
            return _lost is null && devices.Count == 1 ? devices[0] : null;
        }

        public string Explain(List<Device> devices)
        {
            if (devices.Count == 0) return $"No {kind} is connected.";
            if (Resolve(devices) is { } device)
                return device.State == "unauthorized"
                    ? $"{device.Display} hasn't allowed USB debugging from this PC yet. Accept the prompt on its screen."
                    : $"{device.Display} isn't ready yet. adb says it's '{device.State}'.";
            return (_lost ?? Device?.Display) is { } lost
                ? $"{lost} has disconnected. Choose the {kind} to use in the top bar."
                : $"Several {kind}s are connected. Choose the {kind} to use in the top bar.";
        }
    }
}
