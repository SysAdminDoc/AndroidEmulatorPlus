using System.Windows;
using AndroidEmulatorPlus.Models;

namespace AndroidEmulatorPlus.Services;

/// <summary>Polls `adb devices` every few seconds and exposes the current snapshot.</summary>
public sealed class DeviceMonitor
{
    private readonly AdbService _adb;
    private readonly LogService _log;
    private readonly SdkLocator _sdk;

    public event Action<IReadOnlyList<Device>>? Changed;
    public IReadOnlyList<Device> Current { get; private set; } = Array.Empty<Device>();

    public DeviceMonitor(AdbService adb, LogService log, SdkLocator sdk)
    {
        _adb = adb;
        _log = log;
        _sdk = sdk;
    }

    /// <summary>Polls until the token is canceled. No device change is reported after that.</summary>
    public Task RunAsync(CancellationToken ct) => Task.Run(() => LoopAsync(ct), CancellationToken.None);

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_sdk.AdbExe is null)
                {
                    await Task.Delay(5000, ct);
                    continue;
                }
                var devs = await _adb.ListDevicesAsync(ct);
                var changed = !devs.SequenceEqual(Current);
                if (changed && !ct.IsCancellationRequested)
                {
                    Current = devs;
                    if (Application.Current?.Dispatcher is { } d)
                        _ = d.BeginInvoke(() => { if (!ct.IsCancellationRequested) Changed?.Invoke(Current); });
                    else
                        Changed?.Invoke(Current);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _log.Detail($"Device poll: {ex.Message}"); }
            try { await Task.Delay(3000, ct); } catch { }
        }
    }
}
