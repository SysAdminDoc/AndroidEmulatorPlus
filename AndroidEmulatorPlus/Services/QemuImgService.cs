using System.IO;
using System.Text.Json;
using AndroidEmulatorPlus.Helpers;

namespace AndroidEmulatorPlus.Services;

public class QemuImgService
{
    private readonly SdkLocator _sdk;
    private readonly LogService _log;

    public QemuImgService(SdkLocator sdk, LogService log)
    {
        _sdk = sdk;
        _log = log;
    }

    public virtual Task<ProcessResult> ResizeAsync(string image, string size, CancellationToken ct = default)
    {
        _log.Info($"Resizing {Path.GetFileName(image)} → {size}");
        return RunAsync(new[] { "resize", image, size }, ct);
    }

    /// <summary>The disk size Android would see in this image, in bytes. Null, with the reason logged, when qemu-img can't tell.</summary>
    public virtual async Task<long?> VirtualSizeAsync(string image, CancellationToken ct = default)
    {
        var r = await RunAsync(new[] { "info", "--output=json", image }, ct);
        try
        {
            if (r.Success) return JsonDocument.Parse(r.StdOut).RootElement.GetProperty("virtual-size").GetInt64();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { }
        _log.Error($"qemu-img couldn't read {Path.GetFileName(image)}: {r.Combined.Trim()}");
        return null;
    }

    private Task<ProcessResult> RunAsync(string[] args, CancellationToken ct)
        => _sdk.QemuImgExe is { } exe
            ? ProcessRunner.RunAsync(exe, args, ct: ct)
            : Task.FromResult(new ProcessResult(-1, "", "qemu-img.exe wasn't found. Install the Android Emulator package first."));
}
