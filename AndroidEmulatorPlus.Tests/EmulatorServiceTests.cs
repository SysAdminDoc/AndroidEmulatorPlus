using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using AndroidEmulatorPlus.Helpers;
using AndroidEmulatorPlus.Services;
using Xunit;

namespace AndroidEmulatorPlus.Tests;

public class EmulatorServiceTests
{
    [Fact]
    public void LaunchOptions_defaults_are_all_off()
    {
        var opt = new EmulatorService.LaunchOptions();
        Assert.False(opt.ColdBoot);
        Assert.False(opt.WipeData);
        Assert.False(opt.NoWindow);
        Assert.False(opt.NoAudio);
        Assert.False(opt.MultiDisplay);
        Assert.Null(opt.HttpProxy);
        Assert.Null(opt.DnsServer);
        Assert.Null(opt.FrontCamera);
        Assert.Null(opt.BackCamera);
        Assert.Null(opt.GpuMode);
    }

    [Fact]
    public void LaunchOptions_with_record_produces_correct_copy()
    {
        var original = new EmulatorService.LaunchOptions(ColdBoot: true, MultiDisplay: true);
        var copy = original with { NoAudio = true };

        Assert.True(copy.ColdBoot);
        Assert.True(copy.MultiDisplay);
        Assert.True(copy.NoAudio);
        Assert.False(original.NoAudio);
    }

    [Fact]
    public void AccelStatus_reports_ok_flag()
    {
        var good = new EmulatorService.AccelStatus(true, "Hyper-V enabled", "detailed output");
        var bad = new EmulatorService.AccelStatus(false, "HAXM not installed", "");

        Assert.True(good.Ok);
        Assert.False(bad.Ok);
        Assert.Contains("Hyper-V", good.Summary);
    }

    private static readonly EmulatorService.LaunchOptions EveryOption = new(
        ColdBoot: true, WipeData: true, NoWindow: true, NoAudio: true, MultiDisplay: true,
        HttpProxy: "http://127.0.0.1:8080", DnsServer: "1.1.1.1", FrontCamera: "none", BackCamera: "emulated", GpuMode: "auto");

    [Fact]
    public void A_second_display_is_requested_with_its_size()
    {
        var args = EmulatorService.BuildArguments("Pixel", new EmulatorService.LaunchOptions(MultiDisplay: true));
        Assert.Equal(new[] { "-avd", "Pixel", "-multidisplay", "1,1200,800,240,0" }, args);
    }

    [EmulatorParserFact]
    public async Task The_installed_emulator_accepts_every_option_the_app_can_send()
    {
        // emulator.exe adds its library folder to the path before it starts this program.
        var parser = EmulatorParserFactAttribute.Parser!;
        var libraries = Path.GetFullPath(Path.Combine(parser, "..", "..", "..", "lib64"));
        var env = new Dictionary<string, string?> { ["PATH"] = libraries + ";" + Environment.GetEnvironmentVariable("PATH") };
        async Task<int> Parse(IEnumerable<string> args)
            => (await ProcessRunner.RunAsync(parser, args.Append("-help-gpu"), extraEnv: env,
                timeout: TimeSpan.FromSeconds(30))).ExitCode;

        Assert.Equal(0, await Parse(EmulatorService.BuildArguments("Pixel", EveryOption).Skip(2)));
        Assert.NotEqual(0, await Parse(new[] { "-multi-display" }));
    }

    [Fact]
    public async Task An_emulator_that_quits_right_away_is_reported_as_a_failed_launch()
    {
        var errors = new ConcurrentQueue<string>();
        var emulator = new StandInEmulator(LogErrorsTo(errors), "/c", "exit 7");
        emulator.Launch("Pixel");
        await WaitUntil(() => !errors.IsEmpty);

        Assert.Empty(emulator.RunningAvdNames);
        var error = Assert.Single(errors);
        Assert.Contains("'Pixel' failed to start", error);
        Assert.Contains("exit code 7", error);
    }

    [Fact]
    public async Task An_emulator_the_app_stops_itself_is_not_a_failed_launch()
    {
        var errors = new ConcurrentQueue<string>();
        var emulator = new StandInEmulator(LogErrorsTo(errors), "/c", "ping -n 30 127.0.0.1 >nul");
        var process = emulator.Launch("Pixel");
        var pid = process.Id;
        Assert.Equal(new[] { "Pixel" }, emulator.RunningAvdNames);

        await emulator.StopAsync("Pixel", () => Task.FromResult(false), TimeSpan.FromSeconds(30));
        await WaitUntil(() => Process.GetProcesses().All(p => p.Id != pid));
        await Task.Delay(200);
        Assert.Empty(emulator.RunningAvdNames);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task An_emulator_that_shuts_down_when_asked_is_not_ended_or_reported()
    {
        var log = new ConcurrentQueue<string>();
        var emulator = new StandInEmulator(LogProblemsTo(log), "/c", "ping -n 30 127.0.0.1 >nul");
        var process = emulator.Launch("Pixel");
        var pid = process.Id;

        await emulator.StopAsync("Pixel", async () =>
        {
            Assert.Equal(new[] { "Pixel" }, emulator.RunningAvdNames);
            // It takes a moment to save its state, then exits by itself.
            await Task.Delay(300);
            using var self = Process.GetProcessById(pid);
            self.Kill(entireProcessTree: true);
            return true;
        }, TimeSpan.FromSeconds(30));

        Assert.Empty(emulator.RunningAvdNames);
        Assert.Empty(log);
    }

    [Fact]
    public async Task An_emulator_that_ignores_the_request_is_ended_after_the_limit()
    {
        var log = new ConcurrentQueue<string>();
        var emulator = new StandInEmulator(LogProblemsTo(log), "/c", "ping -n 30 127.0.0.1 >nul");
        var pid = emulator.Launch("Pixel").Id;

        await emulator.StopAsync("Pixel", () => Task.FromResult(true), TimeSpan.FromMilliseconds(500));

        Assert.Empty(emulator.RunningAvdNames);
        await WaitUntil(() => Process.GetProcesses().All(p => p.Id != pid));
        Assert.Contains("didn't shut down", Assert.Single(log));
    }

    private static LogService LogProblemsTo(ConcurrentQueue<string> problems)
    {
        var log = new LogService();
        log.EntryAdded += e => { if (e.Level is LogLevel.Error or LogLevel.Warning) problems.Enqueue(e.Text); };
        return log;
    }

    private static LogService LogErrorsTo(ConcurrentQueue<string> errors)
    {
        var log = new LogService();
        log.EntryAdded += e => { if (e.Level == LogLevel.Error) errors.Enqueue(e.Text); };
        return log;
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition());
    }

    private sealed class StandInEmulator(LogService log, params string[] cmd) : EmulatorService(new SdkLocator("", ""), log)
    {
        protected override Process Start(IReadOnlyList<string> args) => ProcessRunner.StartDetached("cmd.exe", cmd);
    }
}

/// <summary>Set AEP_TEST_EMULATOR=1 to check the app's options against the installed emulator. Nothing boots.</summary>
public sealed class EmulatorParserFactAttribute : FactAttribute
{
    public static string? Parser { get; } = new SdkLocator().SdkRoot is { } root
        && Path.Combine(root, "emulator", "qemu", "windows-x86_64", "qemu-system-x86_64-headless.exe") is var exe
        && File.Exists(exe) ? exe : null;

    public EmulatorParserFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AEP_TEST_EMULATOR") != "1") Skip = "set AEP_TEST_EMULATOR=1 to run";
        else if (Parser is null) Skip = "needs an installed Android emulator";
    }
}
