using AndroidEmulatorPlus.Helpers;
using System.Text;

namespace AndroidEmulatorPlus.Services;

/// <summary>
/// Sends commands through <c>adb -s &lt;serial&gt; emu …</c> — the emulator console
/// proxy. This is the same surface as telnetting localhost:5554 but without the
/// auth-token dance because adb already authenticated the session.
///
/// Reference: https://developer.android.com/studio/run/emulator-console
/// </summary>
public sealed class ConsoleService
{
    private readonly AdbService _adb;

    public ConsoleService(AdbService adb) => _adb = adb;

    /// <summary>
    /// Sends a command such as "geo fix -122.084 37.422". The result is a success only when the console said OK.
    /// Otherwise its text says what the console had against it.
    /// </summary>
    public async Task<ProcessResult> SendAsync(string serial, IEnumerable<string> emuArgs, CancellationToken ct = default)
    {
        // adb joins the parts with spaces and ends the line. A line break would start a second command, and a space or
        // nothing at all in one part would shift the others. Only the last part may be text.
        var args = emuArgs.ToList();
        if (args.Any(a => a.Contains('\n') || a.Contains('\r')))
            return new ProcessResult(-1, "", "The emulator's console takes one line at a time. Remove the line break.");
        if (args.SkipLast(1).FirstOrDefault(a => a.Length == 0 || a.Contains(' ')) is { } part)
            return new ProcessResult(-1, "", part.Length == 0 ? "A part of the command is empty." : $"'{part}' can't contain a space.");
        return ConsoleReply.Check(await _adb.EmuAsync(serial, args, ct));
    }

    /// <summary>
    /// Splits a free-form emulator-console command into argv tokens. Whitespace
    /// separates tokens, while single or double quotes preserve spaces inside an
    /// argument, e.g. <c>sms send 5551234 "Hello, world"</c>.
    /// </summary>
    public static IReadOnlyList<string> ParseEmuArgs(string input)
    {
        var args = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        var tokenStarted = false;
        var escaping = false;

        foreach (var ch in input)
        {
            if (escaping)
            {
                current.Append(ch);
                tokenStarted = true;
                escaping = false;
                continue;
            }

            if (quote is not null)
            {
                if (ch == '\\')
                {
                    escaping = true;
                    tokenStarted = true;
                    continue;
                }
                if (ch == quote)
                {
                    quote = null;
                    tokenStarted = true;
                    continue;
                }
                current.Append(ch);
                tokenStarted = true;
                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                tokenStarted = true;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (tokenStarted)
                {
                    args.Add(current.ToString());
                    current.Clear();
                    tokenStarted = false;
                }
                continue;
            }

            current.Append(ch);
            tokenStarted = true;
        }

        if (escaping) current.Append('\\');
        if (quote is not null) throw new FormatException("Unclosed quote in console command.");
        if (tokenStarted) args.Add(current.ToString());
        return args;
    }

    public Task<ProcessResult> GeoFixAsync(string serial, double lng, double lat, CancellationToken ct = default)
        => SendAsync(serial, new[] { "geo", "fix", lng.ToString(System.Globalization.CultureInfo.InvariantCulture), lat.ToString(System.Globalization.CultureInfo.InvariantCulture) }, ct);

    public Task<ProcessResult> PowerCapacityAsync(string serial, int percent, CancellationToken ct = default)
        => SendAsync(serial, new[] { "power", "capacity", percent.ToString() }, ct);

    public Task<ProcessResult> PowerStatusAsync(string serial, string state, CancellationToken ct = default)
        => SendAsync(serial, new[] { "power", "status", state }, ct);

    public Task<ProcessResult> GsmCallAsync(string serial, string number, CancellationToken ct = default)
        => SendAsync(serial, new[] { "gsm", "call", number }, ct);

    public Task<ProcessResult> SmsSendAsync(string serial, string number, string text, CancellationToken ct = default)
        => SendAsync(serial, new[] { "sms", "send", number, text }, ct);

    public Task<ProcessResult> NetworkSpeedAsync(string serial, string preset, CancellationToken ct = default)
        => SendAsync(serial, new[] { "network", "speed", preset }, ct);

    public Task<ProcessResult> NetworkDelayAsync(string serial, string preset, CancellationToken ct = default)
        => SendAsync(serial, new[] { "network", "delay", preset }, ct);

    /// <summary>Reads the clipboard text via cmd clipboard get-primary (B-07).</summary>
    public Task<ProcessResult> ClipboardGetAsync(AdbService adb, string serial, CancellationToken ct = default)
        => adb.ShellAsync(serial, "cmd clipboard get-primary", ct);

    /// <summary>Sets the clipboard text via cmd clipboard set-primary (B-07).</summary>
    public Task<ProcessResult> ClipboardSetAsync(AdbService adb, string serial, string text, CancellationToken ct = default)
    {
        return adb.ShellAsync(serial, $"cmd clipboard set-primary {AdbService.ShellQuote(text)}", ct);
    }
}
