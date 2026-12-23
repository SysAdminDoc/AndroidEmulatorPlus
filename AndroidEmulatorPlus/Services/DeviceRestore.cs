using AndroidEmulatorPlus.Helpers;

namespace AndroidEmulatorPlus.Services;

/// <summary>
/// Unpacks a checked data TAR over one app's folder on a device, all or nothing. The TAR is
/// unpacked in full into a staging folder inside the app's own folder first. Only then is the old
/// data moved aside and the new data moved in, using renames. If any step fails the old data goes
/// back, and if the device or connection dies the next restore puts it back before it starts.
/// </summary>
/// <remarks>
/// The staging folders sit inside the app's folder because Android gives each app folder its own
/// quota project, and a rename between projects turns into a copy. The cache folders have projects
/// of their own, so they are never moved.
/// </remarks>
public static class DeviceRestore
{
    private const long ReserveKb = 64 * 1024;
    private const long BlockBytes = 4096;

    /// <summary>
    /// Builds the device script. With a <paramref name="uid"/> the folder is an app's private data: it
    /// must exist, its contents are replaced, and the new files get that owner. Without one it is shared
    /// storage: the folder is created if needed, and old files the TAR doesn't have are kept.
    /// </summary>
    public static string BuildScript(string root, string pkg, string remoteTar, ArchiveInspection tar, int? uid)
    {
        var needKb = (tar.TotalBytes + tar.EntryCount * BlockBytes) / 1024 + ReserveKb;
        var target = uid is null
            ? "[ -d \"$D\" ] || mkdir -p \"$D\" || { echo NO_TARGET; exit 1; }"
            : "[ -d \"$D\" ] || { echo NO_TARGET; exit 1; }";
        var own = uid is { } id
            ? $"chown -R {id}:{id} \"$N/$P\" && restorecon -R \"$N/$P\" || fail"
            : ":";

        return string.Join('\n',
            Functions(root, pkg, isPrivate: uid is not null),
            $"T={AdbService.ShellQuote(remoteTar)}",
            target,
            Recover,
            "set -- $(df -k \"$D\" | tail -n 1)",
            $"case $4 in ''|*[!0-9]*) ;; *) [ \"$4\" -ge {needKb} ] || {{ echo \"NO_SPACE $4 {needKb}\"; exit 1; }};; esac",
            "mkdir \"$N\" && ( cd \"$N\" && tar -xf \"$T\" ) && [ -d \"$N/$P\" ] || fail",
            own,
            // The new files have to be on disk before the old ones go, or a power cut could lose both.
            "sync",
            "M=$A; mkdir \"$A\" && mark && each put \"$D\" \"$A\" && mv \"$A\" \"$B\" || fail",
            "M=$B; each put \"$N/$P\" \"$D\" && mv \"$B\" \"$C\" || fail",
            "each lay \"$N/$P\" \"$D\"; rm -rf \"$N\"",
            "sync",
            "finish || { echo \"KEPT_OLD $C\"; exit 1; }",
            "echo OK");
    }

    /// <summary>
    /// Finishes or undoes a restore of an app's private data that was cut off, so the folder holds one
    /// complete copy. Does nothing when there's none.
    /// </summary>
    public static string BuildRepairScript(string root, string pkg) => string.Join('\n',
        Functions(root, pkg, isPrivate: true),
        "[ -d \"$D\" ] || { echo NO_TARGET; exit 1; }",
        "[ -d \"$A\" ] || [ -d \"$B\" ] || [ -d \"$C\" ] || { echo OK; exit 0; }",
        "am force-stop \"$P\"",
        Recover,
        "echo OK");

    private static string Functions(string root, string pkg, bool isPrivate)
    {
        if (!AdbService.IsSafeAndroidPackageName(pkg)) throw new ArgumentException("invalid package name", nameof(pkg));
        // A TAR can leave out no_backup and lib on purpose. Then the app's own never move, so no cut-off can lose them.
        // A marker says the TAR does bring one. Old shared files are merged with the new ones instead.
        string[] rules = isPrivate
            ?
            [
                "mark() { for k in no_backup lib; do has \"$N/$P/$k\" || continue; touch \"$M/.aep-new-$k\" || return 1; done; }",
                "ours() { case ${1##*/} in no_backup|lib) has \"$M/.aep-new-${1##*/}\";; esac; }",
                "finish() { [ -d \"$C\" ] || return 0; rm -rf \"$C\" \"$X\"; }",
            ]
            :
            [
                "mark() { :; }",
                "ours() { :; }",
                "finish() { [ -d \"$C\" ] || return 0; each add \"$C\" \"$D\" || return 1; W=",
                "for x in \"$X\"/*; do each add \"$x\" \"$D\" || return 1; done; rm -rf \"$C\" \"$X\"; }",
            ];

        return string.Join('\n',
        [
            "trap '' HUP",
            $"P={AdbService.ShellQuote(pkg)}; D={AdbService.ShellQuote($"{root}/{pkg}")}",
            // new: being unpacked. old: old data on its way out. full: all old data is out. done: new data is in.
            // extra: what the app wrote between a cut-off restore and the next one.
            "N=$D/.aep-new.$$; A=$D/.aep-old; B=$D/.aep-full; C=$D/.aep-done; X=$D/.aep-extra; L=$D/.aep-lock",
            "has() { [ -e \"$1\" ] || [ -L \"$1\" ]; }",
            "fixed() { case ${1##*/} in .aep-*|cache|code_cache) return 0;; esac; return 1; }",
            "each() { for i in \"$2\"/* \"$2\"/.[!.]* \"$2\"/..?*; do has \"$i\" || continue; \"$1\" \"$i\" \"$3\" || return 1; done; }",
            // What a restore brought in keeps its own dates, so anything newer than the moment the old data was out is
            // the app's. Only the recovery of a cut-off restore (R) has to look.
            "wrote() { [ -n \"$R\" ] && [ -n \"$(find \"$1\" -newer \"$B\" 2>/dev/null | head -n 1)\" ]; }",
            "drop() { fixed \"$1\" || ! ours \"$1\" || if wrote \"$1\"; then mkdir -p \"$X/$$\" && mv \"$1\" \"$X/$$/\"; else rm -rf \"$1\"; fi; }",
            "put() { fixed \"$1\" && return 0; ours \"$1\" || return 0; if has \"$2/${1##*/}\"; then echo \"two copies of ${1##*/}\" >&2; return 1; fi; mv \"$1\" \"$2/\"; }",
            "back() { case ${1##*/} in .aep-new-*) return 0;; esac",
            "if has \"$2/${1##*/}\"; then mkdir -p \"$X/$$\" && mv \"$2/${1##*/}\" \"$X/$$/\" || return 1; fi; mv \"$1\" \"$2/\"; }",
            "both() { [ -d \"$1\" ] && [ ! -L \"$1\" ] && [ -d \"$2/${1##*/}\" ]; }",
            // Normally the new file wins. After a cut-off (W) it may be one the app started afresh, so the old one does;
            // the restore that follows brings the TAR's own files again.
            "add() { if ! has \"$2/${1##*/}\"; then mv \"$1\" \"$2/\"; elif both \"$1\" \"$2\"; then ( each add \"$1\" \"$2/${1##*/}\" )",
            "elif [ -n \"$W\" ]; then rm -rf \"$2/${1##*/}\" && mv \"$1\" \"$2/\"; fi; }",
            "lay() { if both \"$1\" \"$2\"; then ( each lay \"$1\" \"$2/${1##*/}\" ); else mv -f \"$1\" \"$2/\"; fi; }",
            "undo() {",
            "if [ -d \"$B\" ]; then M=$B; [ ! -e \"$A\" ] && each drop \"$D\" && mv \"$B\" \"$A\" || return 1; fi",
            "if [ -d \"$A\" ]; then each back \"$A\" \"$D\" && rm -f \"$A\"/.aep-new-* && rmdir \"$A\" || return 1; fi",
            "rm -rf \"$D\"/.aep-new.* \"$L\".*; }",
            .. rules,
            "fail() { if undo; then echo ROLLED_BACK; else echo ROLLBACK_FAILED; fi; exit 1; }",
            // Closing the app doesn't stop a script that's already running on the device.
            "busy() { O=$(cat \"$L/pid\" 2>/dev/null); [ -n \"$O\" ] || { sleep 1; O=$(cat \"$L/pid\" 2>/dev/null); }",
            "[ -n \"$O\" ] && [ \"$O\" != $$ ] && grep -q aep-lock \"/proc/$O/cmdline\" 2>/dev/null; }",
            // Two restores can find the same dead lock. Whoever moves it away checks it's still that one, not the other's new lock.
            "take() { ! busy && rm -rf \"$L.$$\" && mv \"$L\" \"$L.$$\" 2>/dev/null || return 1",
            "if [ \"$(cat \"$L.$$/pid\" 2>/dev/null)\" = \"$O\" ]; then rm -rf \"$L.$$\"; mkdir \"$L\" 2>/dev/null",
            "else mv \"$L.$$\" \"$L\"; return 1; fi; }",
            "lock() { mkdir \"$L\" 2>/dev/null || take || return 1; echo $$ > \"$L/pid\"; }",
        ]);
    }

    /// <summary>Takes the app's lock, then finishes or undoes whatever an earlier restore left behind.</summary>
    private const string Recover =
        "lock || { echo BUSY; exit 1; }\n"
        + "trap 'rm -rf \"$L\"' EXIT\n"
        + "W=1; finish || { echo \"KEPT_OLD $C\"; exit 1; }; W=\n"
        + "R=1; undo || { echo ROLLBACK_FAILED; exit 1; }; R=";

    /// <summary>Null when the script worked, otherwise what happened to the app's data.</summary>
    public static string? ErrorFrom(ProcessResult result, string root, string pkg)
    {
        var last = result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault() ?? "";
        if (last == "OK") return null;
        var words = last.Split(' ');
        var folder = $"{root}/{pkg}";
        return words[0] switch
        {
            "NO_TARGET" => $"{folder} doesn't exist on the device and nothing was changed",
            "BUSY" => "another restore of this app is still running on the device. Nothing was changed; try again in a minute",
            "NO_SPACE" when words.Length == 3 && long.TryParse(words[1], out var free) && long.TryParse(words[2], out var need)
                => $"not enough space on the device: needs {need / 1024} MB, {free / 1024} MB free. Nothing was changed",
            "ROLLED_BACK" => "unpacking failed and the old data was put back. " + result.StdErr.Trim(),
            "KEPT_OLD" => $"the new data is in place, but some older files are still in {words[^1]}. Run it again to finish. " + result.StdErr.Trim(),
            "ROLLBACK_FAILED" => $"the restore failed and the old data is still in a hidden .aep folder inside {folder}. " + result.Combined.Trim(),
            _ => $"the restore didn't finish. Run it again: it puts the old data back first. " + result.Combined.Trim(),
        };
    }
}
