namespace AndroidEmulatorPlus.Helpers;

/// <summary>
/// Reads what an emulator's console said. <c>adb emu</c> exits with 0 once it has passed a command on, whatever comes
/// back. The console ends its answer with OK, or says KO and why. A few failures get no answer at all.
/// </summary>
public static class ConsoleReply
{
    /// <summary>The same result, but failed unless the console said OK and nothing else went wrong.</summary>
    public static ProcessResult Check(ProcessResult reply)
    {
        if (!reply.Success) return reply;
        reply = reply with { StdOut = reply.StdOut.Replace("\r", "") };
        var lines = Lines(reply);
        if (!IsRefused(reply) && lines.Any(l => l == "OK" || l.StartsWith("OK:", StringComparison.Ordinal))) return reply;
        return reply with { ExitCode = 1, StdErr = lines.Length > 0 ? reply.StdErr : "The emulator didn't confirm this and gave no reason." };
    }

    public static bool IsRefused(ProcessResult reply)
        => Lines(reply).Any(l => l == "KO" || l.StartsWith("KO:", StringComparison.Ordinal));

    private static string[] Lines(ProcessResult reply)
        => reply.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
