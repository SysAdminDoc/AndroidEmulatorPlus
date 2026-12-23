using System.IO;
using AndroidEmulatorPlus.Models;

namespace AndroidEmulatorPlus.Services;

/// <summary>
/// Tells whether an emulator has an AVD, or may have it, so its files aren't deleted, moved, copied or resized meanwhile.
/// </summary>
public sealed class AvdUseService
{
    private readonly EmulatorService _emulators;
    private readonly AdbService _adb;
    private readonly AvdService _avds;
    private readonly SdkLocator _sdk;
    private readonly LogService _log;

    public AvdUseService(EmulatorService emulators, AdbService adb, AvdService avds, SdkLocator sdk, LogService log)
    {
        _emulators = emulators;
        _adb = adb;
        _avds = avds;
        _sdk = sdk;
        _log = log;
    }

    /// <summary>How long adb gets to list the emulators and name their AVDs.</summary>
    public TimeSpan Limit { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Reserves an AVD for a change to its files. The app doesn't start it until the result is disposed. Null, with the
    /// reason in the log, when it's in use or that can't be ruled out.
    /// </summary>
    public async Task<IDisposable?> HoldAsync(string avdName, CancellationToken ct)
    {
        if (_emulators.Hold(avdName) is not { } hold)
        {
            _log.Warning(_emulators.IsStarted(avdName)
                ? $"'{avdName}' is starting or running. Stop it first."
                : $"'{avdName}' is already being changed. Wait until that's done.");
            return null;
        }
        if (!await IsInUseAsync(avdName, ct)) return hold;
        hold.Dispose();
        return null;
    }

    /// <summary>
    /// Looks for an emulator that has the AVD, whoever started it. True, with the reason in the log, when there's one or
    /// that can't be ruled out.
    /// </summary>
    public async Task<bool> IsInUseAsync(string avdName, CancellationToken ct)
    {
        string? reason;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Limit);
            reason = await FindReasonAsync(avdName, limit.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return true; }
        catch (OperationCanceledException) { reason = $"adb didn't say in time which AVDs are running, so '{avdName}' may be in use. Try again in a moment."; }
        catch (Exception ex) { reason = $"Couldn't tell whether '{avdName}' is in use: {ex.Message}"; }

        if (reason is null) return false;
        _log.Warning(reason);
        return true;
    }

    private async Task<string?> FindReasonAsync(string avdName, CancellationToken ct)
    {
        List<Device> devices = _sdk.AdbExe is null ? [] : await _adb.ListDevicesAsync(ct);
        string? unnamed = null;
        // An emulator counts in any state. adb lists it as offline while it starts.
        foreach (var emulator in devices.Where(d => d.IsEmulator))
        {
            var name = await _adb.AvdNameForSerialAsync(emulator.Serial, ct);
            if (string.IsNullOrEmpty(name)) unnamed ??= emulator.Serial;
            else if (name.Equals(avdName, StringComparison.OrdinalIgnoreCase))
                return $"'{avdName}' is running as {emulator.Serial}. Stop it first.";
        }
        // This also finds an emulator that isn't in adb's list yet, or anymore.
        if (_avds.FolderFor(avdName) is { } folder && Directory.EnumerateFiles(folder, "*.img*").FirstOrDefault(ConfigService.IsInUse) is { } disk)
            return $"Another program has {Path.GetFileName(disk)} of '{avdName}' open. Close its emulator first.";
        return unnamed is null ? null
            : $"{unnamed} doesn't say which AVD it runs, so it may be '{avdName}'. Wait until it has started, or stop it, then try again.";
    }
}
