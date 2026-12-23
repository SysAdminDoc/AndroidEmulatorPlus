using System.IO;
using AndroidEmulatorPlus.Helpers;
using AndroidEmulatorPlus.Services;
using Xunit;

namespace AndroidEmulatorPlus.Tests;

/// <summary>Runs the real device script in Git's shell against folders on this PC.</summary>
public sealed class DeviceRestoreTests : IDisposable
{
    private const string Pkg = "com.example.app";
    private static readonly ArchiveInspection Small = new(true, "ok", 3, 30);

    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"aep-restore-{Guid.NewGuid():N}")).FullName;

    private string App => Path.Combine(_root, "data", Pkg);

    public void Dispose() => Directory.Delete(_root, true);

    [ShellFact]
    public async Task Private_data_is_replaced_and_caches_and_no_backup_stay()
    {
        Write("files/old.txt", "old"); Write("databases/x.db-wal", "stale"); Write(".hidden", "old");
        Write("cache/c", "cache"); Write("no_backup/id", "id");

        Assert.Null(await RunAsync(uid: 10001, ("files/new.txt", "new"), ("databases/x.db", "db"), (".hidden", "new")));

        Assert.Equal([".hidden=new", "cache/c=cache", "databases/x.db=db", "files/new.txt=new", "no_backup/id=id"], Contents());
    }

    [ShellFact]
    public async Task Shared_files_are_merged_and_the_folder_is_created_when_missing()
    {
        Assert.Null(await RunAsync(uid: null, ("files/a.txt", "1")));
        Write("files/deep/mine.txt", "mine"); Write("save file.dat", "mine");

        Assert.Null(await RunAsync(uid: null, ("files/a.txt", "2"), ("files/deep/b.txt", "2"), ("cache/c", "2")));

        Assert.Equal(["cache/c=2", "files/a.txt=2", "files/deep/b.txt=2", "files/deep/mine.txt=mine", "save file.dat=mine"], Contents());
    }

    [ShellFact]
    public async Task Cached_files_in_the_backup_replace_the_ones_there()
    {
        Write("cache/c", "old"); Write("cache/deep/mine", "mine");
        Assert.Null(await RunAsync(uid: null, ("cache/c", "new"), ("cache/deep/b", "new")));
        Assert.Equal(["cache/c=new", "cache/deep/b=new", "cache/deep/mine=mine"], Contents());
    }

    [ShellTheory]
    [InlineData("tar() { command tar \"$@\"; return 1; }")]
    [InlineData("chown() { return 1; }")]
    [InlineData("restorecon() { return 1; }")]
    [InlineData("mv() { n=$((n+1)); [ $n -ne 1 ] && command mv \"$@\"; }")]
    [InlineData("mv() { n=$((n+1)); [ $n -ne 2 ] && command mv \"$@\"; }")]
    [InlineData("mv() { n=$((n+1)); [ $n -ne 3 ] && command mv \"$@\"; }")]
    [InlineData("mv() { n=$((n+1)); [ $n -ne 4 ] && command mv \"$@\"; }")]
    [InlineData("mv() { n=$((n+1)); [ $n -ne 5 ] && command mv \"$@\"; }")]
    [InlineData("mv() { n=$((n+1)); [ $n -ne 6 ] && command mv \"$@\"; }")]
    public async Task Any_failing_step_puts_the_old_data_back(string fault)
    {
        Write("files/a.txt", "old"); Write("prefs.xml", "old"); Write("cache/c", "cache");
        var before = Contents();

        var error = await RunAsync(uid: 10001, fault, ("files/a.txt", "new"), ("extra.txt", "new"));

        Assert.Contains("old data was put back", error);
        Assert.Equal(before, Contents());
    }

    [ShellTheory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(6)]
    public async Task A_restore_cut_off_between_moves_is_undone_by_the_next_one(int dieAt)
    {
        Write("files/a.txt", "old"); Write("prefs.xml", "old");
        var before = Contents();

        var error = await RunAsync(uid: 10001, CutOffAtMove(dieAt),
            ("files/a.txt", "new"), ("extra.txt", "new"));
        Assert.Contains("didn't finish", error);

        // The next restore fails while unpacking, so all it can have done is put the old data back.
        await RunAsync(uid: 10001, "tar() { return 1; }", ("files/a.txt", "newer"));
        Assert.Equal(before, Contents());
    }

    [ShellFact]
    public async Task Opening_the_app_after_a_cut_off_restore_does_not_block_the_next_one()
    {
        Write("files/a.txt", "old"); Write("prefs.xml", "old");
        var before = Contents();
        await RunAsync(uid: 10001, CutOffAtMove(2), ("files/a.txt", "new"));
        Write("files/a.txt", "made by the app"); // files/ was already set aside, so the app starts a new one

        await RunAsync(uid: 10001, "tar() { return 1; }", ("files/a.txt", "newer"));
        Assert.Equal(before, Contents().Where(c => !c.StartsWith(".aep-extra/")));

        Assert.Null(await RunAsync(uid: 10001, ("files/a.txt", "newer")));
        Assert.Equal(["files/a.txt=newer"], Contents());
    }

    /// <summary>Dies after the new data is in place and before the old data is cleared away.</summary>
    private const string CutOffAtTheEnd = "sync() { s=$((s+1)); [ $s -ne 2 ] || exit 9; }";

    [ShellFact]
    public async Task What_a_backup_leaves_out_on_purpose_never_moves()
    {
        Write("files/a.txt", "old"); Write("no_backup/id", "id"); Write("lib/n.so", "lib");

        Assert.Contains("didn't finish", await RunAsync(uid: 10001, CutOffAtTheEnd, ("files/a.txt", "new")));
        Assert.Contains("no_backup/id=id", Contents());
        Assert.Contains("lib/n.so=lib", Contents());

        Assert.Null(await RunAsync(uid: 10001, ("files/a.txt", "newer")));
        Assert.Equal(["files/a.txt=newer", "lib/n.so=lib", "no_backup/id=id"], Contents());
    }

    [ShellTheory]
    [InlineData(1, true)] [InlineData(2, true)] [InlineData(3, true)] [InlineData(4, true)] [InlineData(5, true)] [InlineData(6, true)]
    [InlineData(1, false)] [InlineData(2, false)] [InlineData(3, false)] [InlineData(4, false)] [InlineData(5, false)]
    public async Task A_backup_with_its_own_no_backup_folder_is_undone_too(int dieAt, bool hadOne)
    {
        Write("files/a.txt", "old");
        if (hadOne) Write("no_backup/id", "old");
        var before = Contents();
        (string, string)[] backup = [("files/a.txt", "new"), ("no_backup/id", "new"), ("z.txt", "new")];

        Assert.Contains("didn't finish", await RunAsync(uid: 10001, CutOffAtMove(dieAt), backup));
        Assert.Contains("old data was put back", await RunAsync(uid: 10001, "tar() { return 1; }", backup));
        Assert.Equal(before, Contents());

        Assert.Null(await RunAsync(uid: 10001, backup));
        Assert.Equal(["files/a.txt=new", "no_backup/id=new", "z.txt=new"], Contents());
    }

    [ShellFact]
    public async Task Old_shared_files_win_over_ones_the_app_started_after_a_cut_off()
    {
        Write("files/save.dat", "mine"); Write("save.dat", "mine"); Write("files/a.txt", "old");

        Assert.Contains("didn't finish", await RunAsync(uid: null, CutOffAtTheEnd, ("files/a.txt", "new")));
        Write("files/save.dat", "app default"); Write("save.dat", "app default"); Write("files/fresh.txt", "app");

        Assert.Null(await RunAsync(uid: null, ("files/a.txt", "new")));
        Assert.Equal(["files/a.txt=new", "files/fresh.txt=app", "files/save.dat=mine", "save.dat=mine"], Contents());
    }

    [ShellTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Opening_the_app_after_every_cut_off_never_jams_it(bool isPrivate)
    {
        int? uid = isPrivate ? 10001 : null;
        Write("files/a.txt", "old"); Write("prefs.xml", "old");
        var before = Contents();
        for (var round = 1; round <= 3; round++)
        {
            Assert.Contains("didn't finish", await RunAsync(uid, CutOffAtMove(2), ("files/a.txt", "new")));
            Write($"files/app{round}.txt", "made by the app");
            Assert.Contains("old data was put back", await RunAsync(uid, "tar() { return 1; }", ("files/a.txt", "new")));
            Assert.Equal(before, Contents().Where(c => !c.StartsWith(".aep-extra/")));
        }

        Assert.Null(await RunAsync(uid, ("files/a.txt", "new")));
        // Private data ends up exactly as in the backup. Shared files are merged, the app's own included.
        Assert.Equal(isPrivate
            ? ["files/a.txt=new"]
            : ["files/a.txt=new", "files/app1.txt=made by the app", "files/app2.txt=made by the app", "files/app3.txt=made by the app", "prefs.xml=old"],
            Contents());
    }

    [ShellTheory]
    [InlineData(4)] // the old data is out and nothing new is in
    [InlineData(5)] // the new files are in, but the restore isn't marked as done
    public async Task Shared_files_the_app_wrote_after_the_old_data_was_out_are_kept(int dieAt)
    {
        Write("files/a.txt", "old"); Write("prefs.xml", "old");
        var before = Contents();
        Assert.Contains("didn't finish", await RunAsync(uid: null, CutOffAtMove(dieAt), ("files/a.txt", "new")));
        await Task.Delay(1100); // the dates in a TAR are whole seconds
        Write("files/save.dat", "made by the app");

        Assert.Contains("old data was put back", await RunAsync(uid: null, "tar() { return 1; }", ("files/a.txt", "new")));
        Assert.Equal(before, Contents().Where(c => !c.StartsWith(".aep-extra/")));

        Assert.Null(await RunAsync(uid: null, ("files/a.txt", "new")));
        Assert.Equal(["files/a.txt=new", "files/save.dat=made by the app", "prefs.xml=old"], Contents());
    }

    [ShellFact]
    public async Task A_cut_off_restore_leaves_no_second_copy_when_the_app_wrote_nothing()
    {
        Write("files/a.txt", "old");
        await RunAsync(uid: null, CutOffAtMove(4), ("files/a.txt", "new"));
        Assert.Contains("old data was put back", await RunAsync(uid: null, "tar() { return 1; }", ("files/a.txt", "new")));
        Assert.Equal(["files/a.txt=old"], Contents());
    }

    [ShellFact]
    public async Task A_dead_lock_another_restore_just_took_over_is_left_to_it()
    {
        Write("files/a.txt", "old");
        const string app = "data/" + Pkg;
        // The other one gets there between this one's look at the dead lock and its move.
        const string race = "mkdir -p " + app + "/.aep-lock; echo 999999 > " + app + "/.aep-lock/pid\n"
            + "sh -c 'cd /; while :; do sleep 1; done; : aep-lock' >/dev/null 2>&1 &\nother=$!; trap \"kill $other\" EXIT\n"
            + "mv() { [ -n \"$raced\" ] || { raced=1; echo $other > " + app + "/.aep-lock/pid; }; command mv \"$@\"; }";

        Assert.Contains("still running", await RunAsync(uid: 10001, race, ("files/a.txt", "new")));

        Assert.NotEqual("999999", File.ReadAllText(Path.Combine(App, ".aep-lock", "pid")).Trim());
        Assert.Equal(["files/a.txt=old"], Contents().Where(c => !c.StartsWith(".aep-lock/")));
        Assert.Equal([".aep-lock"], Directory.GetDirectories(App, ".aep-*").Select(Path.GetFileName));
    }

    [ShellTheory]
    [InlineData(1)] [InlineData(3)] [InlineData(5)]
    public async Task A_repair_leaves_one_complete_copy(int dieAt)
    {
        Write("files/a.txt", "old"); Write("prefs.xml", "old");
        var before = Contents();
        await RunAsync(uid: 10001, CutOffAtMove(dieAt), ("files/a.txt", "new"), ("extra.txt", "new"));

        Assert.Null(await RunScriptAsync(DeviceRestore.BuildRepairScript("data", Pkg)));
        Assert.Equal(before, Contents());
    }

    [ShellFact]
    public async Task Two_restores_of_one_app_never_overlap()
    {
        Write("files/a.txt", "old");
        const string held = "mkdir -p data/" + Pkg + "/.aep-lock\n";
        const string running = held + "sh -c 'cd /; while :; do sleep 1; done; : aep-lock' >/dev/null 2>&1 &\n"
            + "echo $! > data/" + Pkg + "/.aep-lock/pid; trap \"kill $!\" EXIT";
        Assert.Contains("still running", await RunAsync(uid: 10001, running, ("files/a.txt", "new")));
        File.Delete(Path.Combine(App, ".aep-lock", "pid"));
        Assert.Equal(["files/a.txt=old"], Contents());

        // A lock whose owner is gone doesn't count.
        Assert.Null(await RunAsync(uid: 10001, held + "echo 999999 > data/" + Pkg + "/.aep-lock/pid", ("files/a.txt", "new")));
        Assert.Equal(["files/a.txt=new"], Contents());
        Assert.False(Directory.Exists(Path.Combine(App, ".aep-lock")));
    }

    [ShellFact]
    public async Task New_data_is_flushed_to_disk_before_the_old_data_goes()
    {
        Write("files/a.txt", "old");
        Assert.Null(await RunAsync(uid: 10001, $"sync() {{ (cd data/{Pkg}; echo .aep-*) >> syncs.txt; }}", ("files/a.txt", "new")));
        var syncs = File.ReadAllLines(Path.Combine(_root, "syncs.txt"));
        Assert.Equal(2, syncs.Length);
        Assert.Contains(".aep-new", syncs[0]);
        Assert.DoesNotContain(".aep-old", syncs[0]);
        Assert.Contains(".aep-done", syncs[1]);
    }

    [ShellFact]
    public async Task Too_little_space_or_a_missing_app_changes_nothing()
    {
        Write("files/a.txt", "old");
        Assert.Contains("not enough space", await RunAsync(uid: 10001, "df() { echo 'fs 100 90 10 90% /'; }", ("files/a.txt", "new")));
        Assert.Equal(["files/a.txt=old"], Contents());

        Directory.Delete(App, true);
        Assert.Contains("doesn't exist", await RunAsync(uid: 10001, ("files/a.txt", "new")));
        Assert.False(Directory.Exists(App));
    }

    [Fact]
    public void Only_a_final_OK_counts_as_success()
    {
        Assert.Null(DeviceRestore.ErrorFrom(new ProcessResult(0, "note\nOK\r\n", ""), "/r", Pkg));
        Assert.NotNull(DeviceRestore.ErrorFrom(new ProcessResult(0, "", "files/TOKEN: No space left"), "/r", Pkg));
        Assert.NotNull(DeviceRestore.ErrorFrom(new ProcessResult(0, "OK\nROLLED_BACK", ""), "/r", Pkg));
        Assert.Throws<ArgumentException>(() => DeviceRestore.BuildScript("/r", "a;b", "/t", Small, null));
    }

    private static string CutOffAtMove(int number)
        => $"mv() {{ n=$((n+1)); [ $n -ne {number} ] || exit 9; command mv \"$@\"; }}";

    private void Write(string name, string text) => WriteUnder(App, name, text);

    private static void WriteUnder(string folder, string name, string text)
    {
        var path = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private string[] Contents() => Directory.GetFiles(App, "*", SearchOption.AllDirectories)
        .Select(f => $"{Path.GetRelativePath(App, f).Replace('\\', '/')}={File.ReadAllText(f)}")
        .Order(StringComparer.Ordinal).ToArray();

    private Task<string?> RunAsync(int? uid, params (string Name, string Text)[] files) => RunAsync(uid, "", files);

    private async Task<string?> RunAsync(int? uid, string fault, params (string Name, string Text)[] files)
    {
        var source = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        foreach (var (name, text) in files) WriteUnder(Path.Combine(source, Pkg), name, text);
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        var script = DeviceRestore.BuildScript("data", Pkg, "../../../data.tar", Small, uid);
        return await RunScriptAsync($"{fault}\n{script}", $"tar -C '{Path.GetFileName(source)}' -cf data.tar {Pkg}\n");
    }

    private async Task<string?> RunScriptAsync(string script, string setup = "")
    {
        // Android's own tools, stood in for by ones that succeed; a test's fault replaces one of them.
        const string tools = "chown() { :; }\nrestorecon() { :; }\nsync() { :; }\nam() { :; }\ndf() { echo 'fs 9 0 99999999 1% /'; }\n";
        await File.WriteAllTextAsync(Path.Combine(_root, "run.sh"), setup + tools + script);
        var result = await ProcessRunner.RunAsync(ShellFactAttribute.Shell!, ["run.sh"], workingDir: _root,
            timeout: TimeSpan.FromSeconds(60));
        return DeviceRestore.ErrorFrom(result, "data", Pkg);
    }
}

/// <summary>Skips, visibly, on a PC without Git for Windows.</summary>
public sealed class ShellFactAttribute : FactAttribute
{
    public static readonly string? Shell = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.LocalApplicationData }
        .SelectMany(f => new[] { @"Git\bin\sh.exe", @"Programs\Git\bin\sh.exe" }.Select(p => Path.Combine(Environment.GetFolderPath(f), p)))
        .FirstOrDefault(File.Exists);

    public ShellFactAttribute() { if (Shell is null) Skip = "needs Git for Windows"; }
}

public sealed class ShellTheoryAttribute : TheoryAttribute
{
    public ShellTheoryAttribute() { if (ShellFactAttribute.Shell is null) Skip = "needs Git for Windows"; }
}
