using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// Backups and the cleanup after them run restic directly. The command line
/// is checked option for option; the parent is the remembered snapshot once
/// restic confirms it, otherwise the plan's latest (the owner's answer to
/// question 4, 10 November 2026); exit codes keep their meaning.
/// </summary>
public sealed class DirectBackupTests(ITestOutputHelper output)
{
    /// <summary>Splits a string into a POSIX shell's words (quotes,
    /// backslash escapes), the way plan and repository options are written.</summary>
    internal static List<string> ShellSplit(string text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        var inWord = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\'')
            {
                inWord = true;
                var end = text.IndexOf('\'', i + 1);
                word.Append(text, i + 1, end - i - 1);
                i = end;
            }
            else if (c == '"')
            {
                inWord = true;
                for (i++; text[i] != '"'; i++) word.Append(text[i] == '\\' ? text[++i] : text[i]);
            }
            else if (c == '\\') { inWord = true; word.Append(text[++i]); }
            else if (char.IsWhiteSpace(c)) { if (inWord) words.Add(word.ToString()); word.Clear(); inWord = false; }
            else { inWord = true; word.Append(c); }
        }
        if (inWord) words.Add(word.ToString());
        return words;
    }

    /// <summary>The expected backup: <c>backup --json &lt;path&gt;</c>, the
    /// repository's options split like a shell, the sftp option, then
    /// <c>--exclude-caches</c>, the plan and instance labels, <c>--parent</c>
    /// and the plan's options split like a shell.</summary>
    private static List<string> ExpectedBackupArguments(Backup backup, Destination destination, string source, string planId, string? parent)
    {
        var arguments = new List<string> { "backup", "--json", "--verbose=2", source };
        foreach (var flag in ResticEngine.BuildRepoFlagsForBackup(backup, destination)) arguments.AddRange(ShellSplit(flag));
        arguments.AddRange(["-o", "sftp.args=-oBatchMode=yes", "--exclude-caches", "--tag", "plan:" + planId, "--tag", "created-by:backspace"]);
        if (parent is not null) arguments.AddRange(["--parent", parent]);
        // The plan's options: the backup's own options, then the exclude
        // file, its path single-quoted for the shell-style split.
        foreach (var flag in ResticEngine.BuildBackupFlags(backup)) arguments.AddRange(ShellSplit(flag));
        arguments.AddRange(ShellSplit(FilterTranslator.ExcludeFileFlag + " '" + ResticEngine.ExcludeFilePath(planId) + "'"));
        return arguments;
    }

    private static IReadOnlyList<string> DirectBackupArguments(Backup backup, Destination destination, string source, string planId, string? parent) =>
        ResticRunner.Arguments(new ResticCommand("restic.exe", new ResticRepository("u", "", [], ResticEngine.BuildRepoFlagsForBackup(backup, destination)),
            ResticEngine.BackupArguments(source), ResticEngine.BackupTrailing(backup, planId, parent)));

    [Theory]
    [InlineData(true, true, 0, true, true)]
    [InlineData(false, false, 512, false, false)]
    [InlineData(true, false, 64, true, false)]
    public void The_backup_command_is_the_one_Backrest_ran(bool vss, bool cloudFiles, int limit, bool encrypted, bool parent)
    {
        var backup = new Backup { Id = "b1", FiltersText = MarkedCachesTests.Ticked(@"D:\"), UseVss = vss, ExcludeCloudFiles = cloudFiles, BandwidthLimitKBps = limit };
        var destination = new Destination { Id = "d1", Kind = DestinationKind.LocalFolder, PathOrSubpath = @"D:\Backups",
            Encrypted = encrypted, StoragePasswordRef = encrypted ? "ref" : null };
        var planId = ResticEngine.MakePlanId(backup, @"D:\", destination, "default");
        var parentId = parent ? new string('c', 64) : null;
        var direct = DirectBackupArguments(backup, destination, @"D:\", planId, parentId);
        Assert.Equal(ExpectedBackupArguments(backup, destination, @"D:\", planId, parentId), direct);
        // Falsifiable: the option of the App caches box (U468), and those every backup gets.
        Assert.Contains("--exclude-caches", direct);
        Assert.Equal("plan:" + planId, direct[direct.ToList().IndexOf("--tag") + 1]);
        Assert.Contains("created-by:backspace", direct);
        Assert.Equal(parent, direct.Contains("--parent"));
        if (parent) Assert.Equal(parentId, direct[direct.ToList().IndexOf("--parent") + 1]);
        Assert.Equal(!encrypted, direct.Contains("--insecure-no-password"));
        Assert.Equal(ResticEngine.ExcludeFilePath(planId), direct[^1]);
    }

    /// <summary>The owner's local_d command line of 10 November (Appendix C of
    /// the plan): encrypted, no limit, VSS and online-only files on.</summary>
    [Fact]
    public void The_command_line_matches_the_owners_transcript()
    {
        PlatformTest.WindowsOnly("the owner\'s Windows command line (D:\\, VSS)");
        var backup = new Backup { Id = "b2", FiltersText = MarkedCachesTests.Ticked(@"D:\"), UseVss = true, ExcludeCloudFiles = true };
        var destination = new Destination { Id = "d2", Kind = DestinationKind.GoogleDrive, Encrypted = true, StoragePasswordRef = "ref" };
        var planId = ResticEngine.MakePlanId(backup, @"D:\", destination, "target-5e1f2a3b");
        var parent = new string('6', 64);
        var expected = $"backup --json --verbose=2 D:\\ -o sftp.args=-oBatchMode=yes --exclude-caches --tag plan:{planId} --tag created-by:backspace --parent {parent} " +
            $"--no-scan --use-fs-snapshot -o vss.timeout=30m --exclude-cloud-files --iexclude-file {ResticEngine.ExcludeFilePath(planId)}";
        Assert.Equal(expected, string.Join(' ', DirectBackupArguments(backup, destination, @"D:\", planId, parent)));
    }

    // ---- remembered parent: restic's answer checked ----

    private const string Plan = "plan-1";
    private static readonly string Id = new('a', 64);
    private static string Answer(string? id = null, string[]? tags = null, string[]? paths = null, string host = "PC-1") =>
        JsonSerializer.Serialize(new[] { new { time = "2026-11-10T06:00:00.5-10:00", paths = paths ?? [@"D:\"], hostname = host,
            tags = tags ?? ["plan:" + Plan, "created-by:backspace"], id = id ?? Id, short_id = (id ?? Id)[..8] } });

    [Fact]
    public void A_remembered_snapshot_is_used_only_when_restic_confirms_it_is_this_plans()
    {
        PlatformTest.WindowsOnly("Windows paths (drive letters, \\\\server shares)");
        ((string Id, DateTime When)? Snapshot, string? Problem) Check(string answer, string source = @"D:\", string host = "pc-1")
        {
            using var json = JsonDocument.Parse(answer);
            return ResticEngine.CheckRemembered(json.RootElement, Id, Plan, source, host);
        }
        var ok = Check(Answer());
        Assert.Equal((Id, new DateTime(2026, 11, 10, 16, 0, 0, 500, DateTimeKind.Utc)), ok.Snapshot);
        Assert.Null(ok.Problem);
        Assert.Equal("is not in the repository any more, or could not be read", Check("[]").Problem);
        Assert.Equal("is not in the repository any more, or could not be read", Check(Answer(id: new string('b', 64))).Problem);
        Assert.Equal("belongs to another backup", Check(Answer(tags: ["plan:other", "created-by:backspace"])).Problem);
        Assert.Equal("belongs to another backup", Check(Answer(tags: ["plan:" + Plan])).Problem);
        Assert.Equal("holds other folders", Check(Answer(paths: [@"E:\"])).Problem);
        Assert.Equal("holds other folders", Check(Answer(paths: [@"D:\", @"E:\"])).Problem);
        Assert.Equal("was made on another computer", Check(Answer(host: "LAPTOP")).Problem);
        Assert.Equal("could not be read", Check("{}").Problem);
        // The same folder as restic writes it: case and a trailing separator aside.
        Assert.NotNull(Check(Answer(paths: [@"C:\Users\Me\Docs"]), source: @"c:\users\me\docs\").Snapshot);
        Assert.True(ResticEngine.SamePath(@"D:\", @"D:\"));
        Assert.False(ResticEngine.SamePath(@"D:\a", @"D:\ab"));
    }

    // ---- restic's exit codes in run summaries ----

    private static ResticResult Result(int code, bool cancelled = false, string error = "") =>
        new(code, cancelled, ResticStop.None, TimeSpan.FromSeconds(1), null, error + $" (restic exit code {code})", "", 0);

    private static readonly ResticBackupSummary Saved = new(1, 0, 3, 10, 4, 40, 1, new string('a', 64));
    private static readonly ResticBackupSummary NothingSaved = new(0, 0, 0, 0, 0, 0, 1, null);

    /// <summary>restic's exit codes become the run's status words, which run
    /// history, the card and <see cref="ResticEngine.WasStoppedOnRequest"/>
    /// read. The negative cases matter as much: no summary is no success.</summary>
    [Fact]
    public void Every_backup_exit_code_maps_to_the_status_history_reads()
    {
        Assert.Equal(("STATUS_SUCCESS", ""), ResticEngine.BackupOutcome(Result(0), Saved));
        Assert.Equal("STATUS_ERROR", ResticEngine.BackupOutcome(Result(0), null).Status);
        Assert.Equal(("STATUS_WARNING", "Partial backup, some files may not have been read completely."), ResticEngine.BackupOutcome(Result(3), Saved));
        Assert.Equal("STATUS_ERROR", ResticEngine.BackupOutcome(Result(3), null).Status);
        Assert.Equal("STATUS_ERROR", ResticEngine.BackupOutcome(Result(3), NothingSaved).Status);
        var missing = ResticEngine.BackupOutcome(Result(10, error: "Fatal: repository does not exist: unable to open config file"), null);
        Assert.Equal("STATUS_ERROR", missing.Status);
        Assert.True(EngineErrorClassifier.IsMissingRepositoryFailure(missing.Details));
        var password = ResticEngine.BackupOutcome(Result(12, error: "Fatal: wrong password or no key found"), null);
        Assert.Equal("STATUS_ERROR", password.Status);
        Assert.True(EngineErrorClassifier.IsAuthenticationFailure(password.Details));
        Assert.Equal("STATUS_ERROR", ResticEngine.BackupOutcome(Result(11, error: "unable to create lock"), null).Status);
        Assert.Equal("STATUS_ERROR", ResticEngine.BackupOutcome(Result(2, error: "panic"), null).Status);
        // Stopped: by Backspace (Stop, Quit, the service stopping), or by
        // someone else (Windows shutting down).
        var stopped = ResticEngine.BackupOutcome(Result(130, cancelled: true), null);
        Assert.Equal("STATUS_USER_CANCELLED", stopped.Status);
        Assert.True(ResticEngine.WasStoppedOnRequest(new Backspace.Models.RunRecord { Summary = $"Backup result: {stopped.Status}. {stopped.Details}" }));
        Assert.Equal("STATUS_USER_CANCELLED", ResticEngine.BackupOutcome(Result(1, cancelled: true), null).Status);
        Assert.Equal("STATUS_SYSTEM_CANCELLED", ResticEngine.BackupOutcome(Result(130), null).Status);
        // restic stopped itself, having lost its lock on the storage (U387):
        // a failure, tried again, not something Windows did.
        var lockLost = ResticEngine.BackupOutcome(Result(130, error: "Fatal: unable to save snapshot: context canceled") with { LockLost = true }, null);
        Assert.Equal("STATUS_ERROR", lockLost.Status);
        Assert.StartsWith(ResticEngine.LockLostText, lockLost.Details);
        Assert.Contains("context canceled", lockLost.Details);
        Assert.DoesNotContain(ResticEngine.LockLostText, ResticEngine.BackupOutcome(Result(130), null).Details);
        // Whatever code restic ends with once it gave up its lock.
        Assert.StartsWith(ResticEngine.LockLostText, ResticEngine.BackupOutcome(Result(1, error: "Fatal: failed to refresh lock in time") with { LockLost = true }, null).Details);
        // A backup that completed despite a failed renewal keeps its result.
        Assert.Equal("STATUS_SUCCESS", ResticEngine.BackupOutcome(Result(0) with { LockLost = true }, Saved).Status);
        // Stopped by Backspace while the lock was failing: still a stop.
        Assert.Equal("STATUS_USER_CANCELLED", ResticEngine.BackupOutcome(Result(130, cancelled: true) with { LockLost = true }, null).Status);
        Assert.Equal(Backspace.Models.BackupRunStatus.Skipped, ResticEngine.StatusFromTerminal("STATUS_SYSTEM_CANCELLED"));
        // A backup that completed as the stop arrived keeps its result.
        Assert.Equal("STATUS_SUCCESS", ResticEngine.BackupOutcome(Result(0, cancelled: true), Saved).Status);
    }

    // ---- real restic ----

    /// <summary>The source is there, and empty (its disk is not connected, or
    /// its files were moved): said, and the last real backup stays whatever
    /// the retention rules say (U463: with "keep 3" the third empty backup
    /// removed it).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_emptied_source_is_said_and_never_costs_the_last_backup_with_files(bool completeKnown)
    {
        await using var rig = new Rig("emptied" + completeKnown, inline: true);
        rig.Backup.KeepPolicy = "2";
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        var real = MaintenanceRecords.LastCompleteSnapshot(rig.PlanId)!;
        // Backups that never read every file leave no complete one on record.
        if (!completeKnown) MaintenanceRecords.CompleteForgotten(rig.PlanId);
        var files = Directory.GetFiles(rig.Source).ToDictionary(f => f, File.ReadAllBytes);
        foreach (var f in files.Keys) File.Delete(f);
        for (var i = 0; i < 3; i++)
        {
            var run = await rig.BackUpAsync();
            output.WriteLine(run.Summary);
            Assert.Equal(BackupRunStatus.Warning, run.Status);
            Assert.Contains($"holds no file to back up, and the backup before had {files.Count} files.", Assert.Single(run.Warnings));
        }
        var kept = await SnapshotsAsync(rig);
        Assert.Contains(kept, s => s.Id == real);
        Assert.Equal(3, kept.Count);
        // Back: an ordinary backup, compared with the real one.
        foreach (var (path, bytes) in files) File.WriteAllBytes(path, bytes);
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        Assert.NotEqual(real, MaintenanceRecords.LastCompleteSnapshot(rig.PlanId));
    }

    /// <summary>The newest files are only in backups that could not read
    /// everything (a file always in use): the cleanup and Prune keep the last
    /// of those too, not just the older complete one (U463).</summary>
    [Fact]
    public async Task Files_only_incomplete_backups_hold_stay_when_the_source_empties()
    {
        PlatformTest.WindowsOnly("a file another program holds open");
        await using var rig = new Rig("emptiedpartial", inline: true);
        rig.Backup.KeepPolicy = "2";
        await rig.BackUpAsync();
        var complete = MaintenanceRecords.LastCompleteSnapshot(rig.PlanId)!;
        File.WriteAllText(Path.Combine(rig.Source, "year-of-work.docx"), "a year of work");
        using (new FileStream(Path.Combine(rig.Source, "outlook.pst"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            for (var i = 0; i < 2; i++) Assert.Equal(BackupRunStatus.Warning, (await rig.BackUpAsync()).Status);
        var newest = MaintenanceRecords.RememberedSnapshot(rig.PlanId)!;
        foreach (var f in Directory.GetFiles(rig.Source)) File.Delete(f);
        for (var i = 0; i < 3; i++) Assert.Equal(BackupRunStatus.Warning, (await rig.BackUpAsync()).Status);
        Assert.Equal(newest, MaintenanceRecords.LastWithFiles(rig.PlanId));
        Assert.Superset(new HashSet<string> { complete, newest }, (await SnapshotsAsync(rig)).Select(s => s.Id).ToHashSet());

        // "Keep only the latest revision": the latest, which is empty, and these.
        await rig.Engine.PruneToLatestAsync(rig.Backup, rig.Source, rig.Destination, "default", CancellationToken.None);
        var left = await SnapshotsAsync(rig);
        Assert.Equal(3, left.Count);
        Assert.Superset(new HashSet<string> { complete, newest }, left.Select(s => s.Id).ToHashSet());

        // Files again: the ordinary rules apply, and Prune keeps one.
        File.WriteAllText(Path.Combine(rig.Source, "back.docx"), "back");
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        Assert.Null(MaintenanceRecords.LastWithFiles(rig.PlanId));
        await rig.Engine.PruneToLatestAsync(rig.Backup, rig.Source, rig.Destination, "default", CancellationToken.None);
        Assert.Single(await SnapshotsAsync(rig));
    }

    /// <summary>"STUDY-PC's last backup is kept until …": by Prune too (U463).</summary>
    [Fact]
    public async Task Prune_keeps_an_earlier_computers_last_backup_while_it_is_kept()
    {
        await using var rig = new Rig("pruneearlier");
        await rig.BackUpAsync();
        var theirs = Assert.Single(await SnapshotsAsync(rig)).Id;
        rig.Backup.EarlierComputers.Add(new EarlierComputer { Computer = "STUDY-PC", TakenOverUtc = DateTime.UtcNow, KeepUntilUtc = DateTime.UtcNow.AddMonths(6) });
        for (var i = 0; i < 2; i++)
        {
            await Task.Delay(1100);
            File.WriteAllText(Path.Combine(rig.Source, "new.txt"), "version " + i);
            await rig.BackUpAsync();
        }
        var pruned = await rig.Engine.PruneToLatestAsync(rig.Backup, rig.Source, rig.Destination, "default", CancellationToken.None);
        Assert.Equal(1, pruned.SnapshotsRemoved);
        Assert.Contains(await SnapshotsAsync(rig), s => s.Id == theirs);
        // "Stop keeping it": an ordinary old one.
        rig.Backup.EarlierComputers.Clear();
        await rig.Engine.PruneToLatestAsync(rig.Backup, rig.Source, rig.Destination, "default", CancellationToken.None);
        Assert.DoesNotContain(Assert.Single(await SnapshotsAsync(rig)).Id, theirs);
    }

    /// <summary>restic takes white space off a new password given in a file:
    /// the saved one, with it, opened nothing any more (U463).</summary>
    [Theory]
    [InlineData("correct horse battery ")]
    [InlineData("\u00A0correct horse battery")]
    public async Task A_new_storage_password_never_starts_or_ends_with_a_space(string password)
    {
        await using var rig = new Rig("spacepassword");
        await rig.BackUpAsync();
        var (exit, said) = await rig.Engine.ChangeStoragePasswordAsync(rig.Destination, "default", rig.Secrets.Get(rig.Destination.StoragePasswordRef!)!, password, CancellationToken.None);
        Assert.Equal(1, exit);
        Assert.Contains("starts or ends with a space", said);
        Assert.NotEqual(BackupRunStatus.Failed, (await rig.BackUpAsync()).Status);
    }

    /// <summary>Names an include line must write with care: a Mac's folder
    /// icon ("Icon\r"), a line break, white space of any kind at the end. One
    /// of them stopped the restore of everything asked for with it (U463).</summary>
    [Fact]
    public async Task Files_with_unusual_names_are_restored_by_name()
    {
        await using var rig = new Rig("oddnames");
        var names = new List<string> { "report\u00A0", "東京\u3000", "file00.bin" };
        if (!OperatingSystem.IsWindows()) names.AddRange(["Icon\r", "two\nlines", "inner\rreturn", "ends with break\n"]);
        foreach (var name in names.Where(n => n != "file00.bin")) File.WriteAllText(Path.Combine(rig.Source, name), "of " + name);
        await rig.BackUpAsync();
        var target = rig.Workspace.Sub("target");
        var result = await rig.Engine.RestoreFilesAsync(rig.Backup, rig.Source, rig.Destination, "default", 1, names, target, null, CancellationToken.None, expectedLeaves: names);
        Assert.True(result.Status == RestoreTerminalStatus.Success, $"{result.Status}: {result.ErrorMessage}");
        Assert.Equal(names.Order(StringComparer.Ordinal), Directory.GetFiles(target).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        foreach (var name in names.Where(n => n != "file00.bin")) Assert.Equal("of " + name, File.ReadAllText(Path.Combine(target, name)));
    }

    [Fact]
    public async Task A_source_that_was_always_empty_is_nothing_to_warn_about()
    {
        await using var rig = new Rig("alwaysempty");
        foreach (var f in Directory.GetFiles(rig.Source)) File.Delete(f);
        for (var i = 0; i < 2; i++) Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
    }

    /// <summary>One file can't be written during a restore (held by another
    /// program here; a full disk does the same). restic says so, and still
    /// counts it as restored: the incomplete copy replaced the good original
    /// (U463).</summary>
    [Fact]
    public async Task A_file_a_restore_could_not_write_never_replaces_the_one_there()
    {
        PlatformTest.WindowsOnly("a file held by another program can't be written");
        await using var rig = new Rig("writefail");
        File.WriteAllText(Path.Combine(rig.Source, "plan.docx"), "SAVED VERSION IN THE BACKUP");
        File.WriteAllText(Path.Combine(rig.Source, "letter.docx"), "saved letter");
        await rig.BackUpAsync();
        foreach (var only in new[] { false, true })
        {
            var target = rig.Workspace.Sub("target" + only);
            File.WriteAllText(Path.Combine(target, "plan.docx"), "MY GOOD ORIGINAL");
            File.WriteAllText(Path.Combine(target, "letter.docx"), "an older letter");
            var refuse = RefuseWriting(target, "plan.docx");
            rig.Engine.RestoreStarted += refuse.Start;
            var result = await rig.Engine.RestoreFilesAsync(rig.Backup, rig.Source, rig.Destination, "default", 1, [only ? "plan.docx" : "/"], target, null, CancellationToken.None);
            rig.Engine.RestoreStarted -= refuse.Start;
            refuse.End();
            output.WriteLine($"{result.Status}: {result.FilesRestored}/{result.TotalFiles}: {result.ErrorMessage}");
            Assert.Equal("MY GOOD ORIGINAL", File.ReadAllText(Path.Combine(target, "plan.docx")));
            Assert.Equal(only ? RestoreTerminalStatus.Error : RestoreTerminalStatus.Warning, result.Status);
            Assert.Equal(only ? "an older letter" : "saved letter", File.ReadAllText(Path.Combine(target, "letter.docx")));
            Assert.Equal("plan.docx", Assert.Single(result.NotWritten).Key);
            Assert.Empty(result.NotRestored ?? []); // its saved copy is whole
            Assert.Contains("1 could not be restored: plan.docx. Reason: " + result.NotWritten.Values.Single().TrimEnd('.'), result.ErrorMessage);
        }
    }

    /// <summary>The place refuses the newest version: no older one is put
    /// there in its stead (U463).</summary>
    [Fact]
    public async Task A_file_that_cannot_be_written_is_not_brought_back_from_an_older_revision()
    {
        PlatformTest.WindowsOnly("a file held by another program can't be written");
        await using var rig = new Rig("refuse");
        rig.Backup.KeepPolicy = "10";
        var file = Path.Combine(rig.Source, "plan.docx");
        File.WriteAllText(file, "OLD"); await rig.BackUpAsync();
        File.WriteAllText(file, "NEWEST VERSION"); File.WriteAllText(Path.Combine(rig.Source, "letter.docx"), "letter"); await rig.BackUpAsync();
        File.Delete(file); File.Delete(Path.Combine(rig.Source, "letter.docx")); File.WriteAllText(Path.Combine(rig.Source, "today.txt"), "today"); await rig.BackUpAsync();
        var revisions = await rig.Engine.ListSnapshotsAsync(rig.Backup, rig.Source, rig.Destination, "default", CancellationToken.None);
        var target = rig.Workspace.Sub("target");
        var refuse = RefuseWriting(target, "plan.docx");
        rig.Engine.RestoreStarted += refuse.Start;
        var engine = new RestoreEngine(null!, rig.Engine, rig.Secrets);
        engine.Log += output.WriteLine;
        var outcome = new RestoreOutcome { TerminalStatus = RestoreTerminalStatus.Success };
        await engine.BringBackMissingAsync(new RestoreRequest { Backup = rig.Backup, SourcePath = rig.Source, Destination = rig.Destination, StorageName = "default",
            Revision = revisions.Max(r => r.Number), TargetPath = target, BringBack = ["/plan.docx", "/letter.docx"], EarlierRevisions = revisions, Overwrite = false }, outcome, CancellationToken.None);
        refuse.End();
        Assert.False(File.Exists(Path.Combine(target, "plan.docx")));
        Assert.Equal("letter", File.ReadAllText(Path.Combine(target, "letter.docx")));
        Assert.Empty(outcome.OlderCopies);
        var not = Assert.Single(outcome.NotBroughtBack);
        Assert.Equal(("plan.docx", NotBackReason.Refused), (not.Path, not.Reason));
        Assert.False(string.IsNullOrWhiteSpace(not.Detail));
        Assert.Equal((1, RestoreTerminalStatus.Warning), (outcome.BroughtBack, outcome.TerminalStatus));
    }

    /// <summary>Two names of one file (a hard link) whose saved data is
    /// damaged: restic reports the first and links the second to what it has
    /// of it, saying nothing (U463).</summary>
    [Fact]
    public async Task Another_name_of_a_file_that_came_back_incomplete_never_replaces_the_one_there()
    {
        await using var rig = new Rig("hardlink");
        // In a part of the backup of its own: whole.
        File.WriteAllText(Path.Combine(rig.Source, "letter.docx"), "saved letter");
        await rig.BackUpAsync();
        var bytes = new byte[9_000_000]; new Random(5).NextBytes(bytes);
        var first = Path.Combine(rig.Source, "a.bin");
        File.WriteAllBytes(first, bytes);
        PlatformTest.HardLink(first, Path.Combine(rig.Source, "b.bin"));
        await rig.BackUpAsync();
        var data = Path.Combine(rig.Destination.PathOrSubpath!, "data");
        var pack = new DirectoryInfo(data).EnumerateFiles("*", SearchOption.AllDirectories).MaxBy(f => f.Length)!.FullName;
        PlatformTest.Overwrite(pack, new byte[4096]);
        var target = rig.Workspace.Sub("target");
        foreach (var name in new[] { "a.bin", "b.bin" }) File.WriteAllText(Path.Combine(target, name), "MY GOOD ORIGINAL");
        var result = await rig.Engine.RestoreFilesAsync(rig.Backup, rig.Source, rig.Destination, "default", 2, ["/"], target, null, CancellationToken.None);
        output.WriteLine($"{result.Status}: {result.FilesRestored}/{result.TotalFiles}: {result.ErrorMessage}");
        foreach (var name in new[] { "a.bin", "b.bin" }) Assert.Equal("MY GOOD ORIGINAL", File.ReadAllText(Path.Combine(target, name)));
        Assert.Equal("saved letter", File.ReadAllText(Path.Combine(target, "letter.docx")));
        Assert.Equal(new[] { "a.bin", "b.bin" }, result.NotRestored!.Order());
    }

    /// <summary>A Mac's "Icon\r" can't be made on Windows: one item that did
    /// not come back, not a restore that puts nothing back (U463).</summary>
    [Fact]
    public void An_error_about_a_name_this_system_cannot_have_still_names_its_item()
    {
        var said = new ResticEngine.RestoreErrors(".backspace-restore-1");
        said.Accept(System.Text.Json.JsonSerializer.Serialize(new { message_type = "error", error = new { message = "open x: invalid name" }, item = "/Photos/Icon\r" }));
        Assert.True(said.AllNamed(1));
        Assert.Equal(new[] { "Photos/Icon\r" }, said.Damaged);
        said.Accept(System.Text.Json.JsonSerializer.Serialize(new { message_type = "error", error = new { message = "x" }, item = "/../outside" }));
        Assert.False(said.AllNamed(2));
    }

    /// <summary>A Linux name with a backslash, on Windows: restic names the
    /// folder it is in, and says it twice (U463).</summary>
    [Fact]
    public void An_error_about_a_refused_name_is_about_that_file_not_its_folder()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("An ordinary name elsewhere.");
        var line = System.Text.Json.JsonSerializer.Serialize(new { message_type = "error", error = new { message = @"invalid child node name dev-disk\x2d.swap" }, item = @"\etc" });
        var said = new ResticEngine.RestoreErrors(".backspace-restore-1");
        said.Accept(line); said.Accept(line);
        Assert.True(said.AllNamed(2));
        Assert.Equal(new[] { @"etc/dev-disk\x2d.swap" }, said.Damaged);
        Assert.Equal(ResticEngine.NameNotHere, said.NotWritten[@"etc/dev-disk\x2d.swap"]);
        using var ws = new TempWorkspace("refused-name");
        Directory.CreateDirectory(Path.Combine(ws.Root, "etc"));
        Assert.Empty(ResticEngine.FolderDetailErrors(line, ws.Root, 1)); // the folder itself is fine
        said.Accept(line.Replace("dev-disk\\\\x2d.swap", ".."));
        Assert.False(said.Damaged.Contains("etc/.."));
    }

    [Theory]
    [InlineData(@"write \\?\D:\Files\.backspace-restore-1\plan.docx: There is not enough space on the disk.", "There is not enough space on the disk.")]
    [InlineData("write /home/x/.backspace-restore-1/plan.docx: no space left on device", "no space left on device")]
    [InlineData("ciphertext verification failed", null)]
    public void A_restore_error_is_about_the_place_only_when_it_names_the_temporary_folder(string message, string? reason)
    {
        var said = new ResticEngine.RestoreErrors(".backspace-restore-1");
        string Line(string text) => System.Text.Json.JsonSerializer.Serialize(new { message_type = "error", error = new { message = text }, item = "/plan.docx" });
        said.Accept(Line(message));
        Assert.True(said.IsDamaged("plan.docx"));
        Assert.Equal(reason, said.NotWritten.GetValueOrDefault("plan.docx"));
        // Its saved copy can't be read either: that is the reason then.
        said.Accept(Line("ciphertext verification failed"));
        Assert.Empty(said.NotWritten);
        Assert.True(said.IsDamaged("plan.docx"));
    }

    /// <summary>restic can't link a second name to a file that did not come
    /// back: what is wrong with that file is what is wrong with it. Damaged
    /// data was reported as a folder that refused the second name (Linux, U463).</summary>
    [Fact]
    public void A_name_that_could_not_be_linked_has_its_files_reason()
    {
        const string place = "/home/a b/.backspace-restore-1";
        static string Line(string item, string text) => System.Text.Json.JsonSerializer.Serialize(new { message_type = "error", error = new { message = text }, item = "/" + item });
        var link = Line("d/b.bin", $"link {place}/d/a one.bin {place}/d/b.bin: no such file or directory");
        var damaged = new ResticEngine.RestoreErrors(".backspace-restore-1");
        damaged.Accept(link);
        damaged.Accept(Line("d/a one.bin", "ciphertext verification failed"));
        Assert.Empty(damaged.NotWritten);
        Assert.Equal(["d/a one.bin", "d/b.bin"], damaged.Damaged.Order(StringComparer.Ordinal));
        var refused = new ResticEngine.RestoreErrors(".backspace-restore-1");
        refused.Accept(Line("d/a one.bin", $"open {place}/d/a one.bin: permission denied"));
        refused.Accept(link);
        Assert.Equal("permission denied", refused.NotWritten["d/b.bin"]);
        // Linked to an incomplete file without an error: the same.
        refused.AddDamaged(["d/c.bin"], ["d/a one.bin"]);
        Assert.Equal("permission denied", refused.NotWritten["d/c.bin"]);
        damaged.AddDamaged(["d/c.bin"], ["d/a one.bin"]);
        Assert.Empty(damaged.NotWritten);
        // A link refused for itself is about the place.
        var itself = new ResticEngine.RestoreErrors(".backspace-restore-1");
        itself.Accept(Line("d/b.bin", $"link {place}/d/a.bin {place}/d/b.bin: operation not permitted"));
        Assert.Equal("operation not permitted", itself.NotWritten["d/b.bin"]);
    }

    [Fact]
    public void Other_names_of_an_incomplete_file_are_found()
    {
        using var ws = new TempWorkspace("samefile");
        string At(string name) => Path.Combine(ws.Sub("staging"), name);
        foreach (var name in new[] { "a", "same size" }) File.WriteAllText(At(name), "x" + name[..1]);
        PlatformTest.HardLink(At("a"), At("b"));
        var all = new[] { At("a"), At("b"), At("same size") };
        Assert.Equal(new[] { At("b") }, ResticEngine.SameFilesAs([At("a")], all));
        Assert.Empty(ResticEngine.SameFilesAs([At("same size")], all));
        Assert.Empty(ResticEngine.SameFilesAs([], all));
    }

    /// <summary>While restic restores into <paramref name="target"/>, a file of
    /// this name in its temporary folder that it cannot write.</summary>
    private static (Action<IReadOnlyList<string>, IReadOnlyList<string>?> Start, Action End) RefuseWriting(string target, string name)
    {
        FileStream? held = null;
        return ((_, _) =>
        {
            if (held is not null) return;
            var path = Path.Combine(Directory.GetDirectories(target, ".backspace-restore-*").Single(), name);
            held = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
            held.Write("PARTIAL"u8); held.Flush();
        }, () => held?.Dispose());
    }

    /// <summary>A folder with README and readme, when this system can hold
    /// both: Linux does, Windows once told so for the folder.</summary>
    private static (byte[] Upper, byte[] Lower)? TwoNames(string folder)
    {
        Directory.CreateDirectory(folder);
        if (OperatingSystem.IsWindows())
        {
            using var fsutil = Process.Start(new ProcessStartInfo("fsutil.exe") { ArgumentList = { "file", "setCaseSensitiveInfo", folder, "enable" }, CreateNoWindow = true, UseShellExecute = false })!;
            fsutil.WaitForExit();
        }
        var (upper, lower) = (RandomNumberGenerator.GetBytes(300_000), RandomNumberGenerator.GetBytes(500_000));
        File.WriteAllBytes(Path.Combine(folder, "README"), upper);
        File.WriteAllBytes(Path.Combine(folder, "readme"), lower);
        return Directory.GetFiles(folder).Length == 2 ? (upper, lower) : null;
    }

    /// <summary>Restored where the two are one name, they became one file with
    /// both contents mixed, and the restore said it had succeeded (review, 28
    /// December 2026, U463).</summary>
    [Fact]
    public async Task Names_that_differ_only_in_case_are_never_restored_as_one_file()
    {
        await using var rig = new Rig("case-names");
        if (TwoNames(Path.Combine(rig.Source, "docs")) is not var (upper, lower)) { Assert.Skip("This disk can't hold README and readme in one folder."); return; }
        File.WriteAllText(Path.Combine(rig.Source, "docs", "other.txt"), "other");
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);

        // Everything, where a README of today is.
        var target = rig.Workspace.Sub("everything");
        Directory.CreateDirectory(Path.Combine(target, "docs"));
        File.WriteAllText(Path.Combine(target, "docs", "README"), "today's");
        var all = await rig.Engine.RestoreFilesAsync(rig.Backup, rig.Source, rig.Destination, "default", 1, ["/"], target, null, CancellationToken.None);
        Assert.Equal("other", File.ReadAllText(Path.Combine(target, "docs", "other.txt")));
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(RestoreTerminalStatus.Success, all.Status);
            Assert.Equal(upper, File.ReadAllBytes(Path.Combine(target, "docs", "README")));
            Assert.Equal(lower, File.ReadAllBytes(Path.Combine(target, "docs", "readme")));
        }
        else
        {
            Assert.Equal(RestoreTerminalStatus.Warning, all.Status);
            Assert.Equal((21, 23), (all.FilesRestored, all.TotalFiles));
            Assert.Contains("README", all.ErrorMessage);
            Assert.Contains("differ only in upper and lower case", all.ErrorMessage);
            Assert.Equal(["docs/README", "docs/readme"], all.NotWritten.Keys.Order(StringComparer.Ordinal));
            Assert.Equal("today's", File.ReadAllText(Path.Combine(target, "docs", "README")));
        }

        // Only those two, chosen by name: nothing put in place, and why.
        var two = await rig.Engine.RestoreFilesAsync(rig.Backup, rig.Source, rig.Destination, "default", 1, ["/docs/README", "/docs/readme"],
            rig.Workspace.Sub("two"), null, CancellationToken.None, expectedLeaves: ["docs/README", "docs/readme"]);
        Assert.Equal(OperatingSystem.IsLinux() ? RestoreTerminalStatus.Success : RestoreTerminalStatus.Error, two.Status);
        Assert.Equal(2, two.TotalFiles);
        if (!OperatingSystem.IsLinux()) Assert.Contains("differ only in upper and lower case", two.ErrorMessage);

        // Each on its own, whole.
        foreach (var (name, contents) in new[] { ("README", upper), ("readme", lower) })
        {
            var place = rig.Workspace.Sub("one-" + contents.Length);
            var one = await rig.Engine.RestoreFilesAsync(rig.Backup, rig.Source, rig.Destination, "default", 1, ["/docs/" + name], place, null,
                CancellationToken.None, expectedLeaves: ["docs/" + name]);
            Assert.Equal((RestoreTerminalStatus.Success, 1), (one.Status, one.FilesRestored));
            Assert.Equal(contents, File.ReadAllBytes(Path.Combine(place, "docs", name)));
        }
    }

    /// <summary>A restore check recovered the two at one place and called both
    /// damaged (U463).</summary>
    [Fact]
    public async Task A_restore_check_passes_with_names_that_differ_only_in_case()
    {
        await using var rig = new Rig("case-check");
        if (TwoNames(Path.Combine(rig.Source, "docs")) is null) { Assert.Skip("This disk can't hold README and readme in one folder."); return; }
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        var config = new ConfigStore(); config.Load();
        config.Update(c => { c.Backups.Add(rig.Backup); c.Destinations.Add(rig.Destination); });
        var outcome = await new BackupVerifier(config, new RestoreEngine(config, rig.Engine, rig.Secrets), new RevisionBrowser(rig.Engine, rig.Secrets), rig.Engine)
            .VerifyAsync(rig.Backup, CancellationToken.None);
        Assert.True(outcome.OverallPass, outcome.Summary + "\n" + string.Join("\n", outcome.Files.Where(f => f.Status != FileVerifyStatus.OK).Select(f => f.Path + ": " + f.Status + " " + f.Detail)));
        Assert.Equal(["docs/README", "docs/readme"], outcome.Files.Select(f => f.Path).Where(p => p.StartsWith("docs/", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Which_files_share_one_name()
    {
        // Listed because fewer files are there: README took readme's place.
        Assert.Equal(["a/README", "a/readme"], ResticEngine.SharedNames(["a/", "a/README", "a/readme", "a/other"], ["a/README", "a/other"]));
        // The folders' names differ, and so the files' in them; two folders alone are simply joined.
        Assert.Equal(["Docs/x", "docs/x"], ResticEngine.SharedNames(["Docs/", "docs/", "Docs/x", "docs/x", "docs/y"], ["Docs/x", "Docs/y"]));
        Assert.Equal(["b"], ResticEngine.SharedNames(["B/", "b", "B/c"], ["B/c"]));
        Assert.Empty(ResticEngine.SharedNames(["a/x", "b/x", "x"], ["a/x", "b/x", "x"]));
        if (!OperatingSystem.IsWindows())
        {
            // Told apart here: both are there by their own names.
            Assert.Empty(ResticEngine.SharedNames(["README", "readme"], ["README", "readme"]));
            // The same letter written in two ways is one name to macOS.
            Assert.Equal(2, ResticEngine.SharedNames(["caf\u00e9", "cafe\u0301"], ["caf\u00e9"]).Count);
        }
    }

    /// <summary>A drive backed up to a folder on that drive: each run read the
    /// storage it was writing and stored it again (U463).</summary>
    [Fact]
    public async Task A_backup_never_backs_up_its_own_storage()
    {
        await using var rig = new Rig("own-storage", inline: true);
        rig.Destination.PathOrSubpath = Path.Combine(rig.Source, "Back [ups] $x");
        // Not the storage: a folder whose name starts the same, and another's storage.
        foreach (var folder in new[] { "Back [ups] $xy", "Elsewhere" })
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(rig.Source, folder)).FullName, "kept.txt"), folder);
        // The person's own files beside it, and in folders named as restic's (U463).
        var mine = new[] { "photo.jpg", "config.txt", "data/notes/list.txt", "data/01/january.jpg", "keys/house.txt", "index/a.txt", "Holidays/1.jpg" };
        foreach (var own in mine)
        {
            var at = Path.Combine(rig.Destination.PathOrSubpath, own);
            Directory.CreateDirectory(Path.GetDirectoryName(at)!);
            File.WriteAllText(at, own);
        }
        File.WriteAllText(Path.Combine(rig.Destination.PathOrSubpath, "backspace-settings-0123456789ab.bin"), "the settings copy");
        rig.Backup.FiltersText = "*.tmp\n!*.txt\n";
        for (var i = 0; i < 3; i++) Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        var listed = await rig.Engine.ListSnapshotFilesAsync(rig.Backup, rig.Source, rig.Destination, "default", 1, CancellationToken.None);
        Assert.Equal(22 + mine.Length, listed.Count);
        Assert.Contains(listed, f => f.Path == "Back [ups] $xy/kept.txt");
        Assert.Equal(mine.Order(StringComparer.Ordinal), listed.Where(f => f.Path.StartsWith("Back [ups] $x/", StringComparison.Ordinal)).Select(f => f.Path["Back [ups] $x/".Length..]).Order(StringComparer.Ordinal));
        var snapshots = await rig.Engine.ListSnapshotsAsync(rig.Backup, rig.Source, rig.Destination, "default", CancellationToken.None);
        Assert.All(await Task.WhenAll(snapshots.Select(s => rig.Engine.ListSnapshotFilesAsync(rig.Backup, rig.Source, rig.Destination, "default", s.Number, CancellationToken.None))),
            files => Assert.Equal(22 + mine.Length, files.Count));
        Assert.Contains(rig.Log, l => l.Contains(rig.Destination.PathOrSubpath) && l.EndsWith("what it stores there is left out.", StringComparison.Ordinal));
        // Counted the same way, restic's file as written, and a storage elsewhere adds nothing.
        var rules = FilterTranslator.CompileRules(OwnStorage.Filters(rig.Backup, rig.Source, rig.Destination));
        Assert.True(FilterTranslator.Evaluate(rules, FilterTranslator.ResticPath(Path.Combine(rig.Destination.PathOrSubpath, "config"))).Excluded);
        Assert.False(FilterTranslator.Evaluate(rules, FilterTranslator.ResticPath(rig.Destination.PathOrSubpath + "y")).Excluded);
        Assert.False(FilterTranslator.Evaluate(rules, FilterTranslator.ResticPath(Path.Combine(rig.Destination.PathOrSubpath, "photo.jpg"))).Excluded);
        Assert.Equal("*.tmp\n!*.txt\n", File.ReadAllText(ResticEngine.ExcludeFilePath(rig.PlanId)));
        rig.Destination.PathOrSubpath = rig.Workspace.Sub("repo");
        Assert.Equal("*.tmp\n!*.txt\n", OwnStorage.Filters(rig.Backup, rig.Source, rig.Destination));
        Assert.Empty(OwnStorage.Arguments(rig.Backup, rig.Destination));
    }

    /// <summary>A folder unticked under its drive, then added by its path
    /// (U463): it was backed up without a single file, as a success. It is
    /// left out of the drive's backup only, and a folder deeper in it too.</summary>
    [Fact]
    public async Task An_unticked_folder_added_as_a_source_of_its_own_is_backed_up()
    {
        await using var rig = new Rig("unticked-added", inline: true);
        var photos = Path.Combine(rig.Source, "Photos");
        var deep = Path.Combine(photos, "2024");
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(photos, "a.jpg"), "a");
        File.WriteAllText(Path.Combine(deep, "b.jpg"), "b");
        File.WriteAllText(Path.Combine(deep, "b.tmp"), "left out by a rule of the person's");
        rig.Backup.SourcePaths = [rig.Source, photos, deep];
        rig.Backup.FiltersText = PickerExclusions.Prune(PickerExclusions.With("*.tmp\n", [photos]), rig.Backup.SourcePaths);
        async Task<string[]> Saved(string source)
        {
            Assert.Equal(BackupRunStatus.Success, (await rig.Engine.BackupPruneCheckAsync(rig.Backup, source, rig.Destination, "default", CancellationToken.None, rig.Log.Enqueue)).Status);
            return (await rig.Engine.ListSnapshotFilesAsync(rig.Backup, source, rig.Destination, "default", 1, CancellationToken.None)).Select(f => f.Path).Order(StringComparer.Ordinal).ToArray();
        }
        Assert.Equal(["2024/b.jpg", "a.jpg"], await Saved(photos));
        Assert.Equal(["b.jpg"], await Saved(deep));
        var whole = await Saved(rig.Source);
        Assert.Equal(20, whole.Length);
        Assert.DoesNotContain(whole, f => f.StartsWith("Photos", StringComparison.Ordinal));
        // The size, the restore check and the editor's list count the same way.
        Assert.False(FilterTranslator.Evaluate(FilterTranslator.CompileRules(OwnStorage.Filters(rig.Backup, photos)), FilterTranslator.ResticPath(Path.Combine(photos, "a.jpg"))).Excluded);
        Assert.True(FilterTranslator.Evaluate(FilterTranslator.CompileRules(OwnStorage.Filters(rig.Backup, rig.Source)), FilterTranslator.ResticPath(Path.Combine(photos, "a.jpg"))).Excluded);
        var out1 = LeftOutAnalyzer.Analyze(new LeftOutRequest([photos], rig.Backup.FiltersText, rig.Backup.FiltersText, false), new LeftOutCounters(), CancellationToken.None);
        Assert.Equal(Path.Combine(deep, "b.tmp"), Assert.Single(out1.Items).Path);
        var out2 = LeftOutAnalyzer.Analyze(new LeftOutRequest([rig.Source], rig.Backup.FiltersText, null, false), new LeftOutCounters(), CancellationToken.None);
        Assert.Equal(photos, Assert.Single(out2.Items).Path);
        // Otherwise the text is the person's, unchanged; so is a rule of their own outside the block.
        Assert.Same(rig.Backup.FiltersText, PickerExclusions.For(rig.Backup.FiltersText, rig.Source));
        var own = PickerExclusions.Rule(photos) + "\n";
        Assert.Same(own, PickerExclusions.For(own, photos));
        Assert.Equal(rig.Backup.FiltersText.Split('\n').Length, PickerExclusions.For(rig.Backup.FiltersText, photos).Split('\n').Length);
    }

    /// <summary>U463: on a Mac, an exclusion typed on the keyboard has its accents
    /// joined, and a folder made in Finder has them apart: it was backed up
    /// against the rule. The other way round too, and an exception as well.</summary>
    [Fact]
    public async Task A_rule_with_accents_leaves_out_the_folder_however_its_name_is_written()
    {
        await using var rig = new Rig("accent-rules", inline: true);
        static string Apart(string s) => s.Normalize(System.Text.NormalizationForm.FormD);
        void Add(string path) { var at = Path.Combine(rig.Source, path.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(at)!); File.WriteAllText(at, "x"); }
        Add(Apart("Téléchargements") + "/big.iso"); Add("Été/a.txt"); Add("Musée/" + Apart("à garder") + ".txt"); Add("Musée/rest.txt"); Add("Telechargements/kept.txt");
        rig.Backup.FiltersText = "Téléchargements/\n" + Apart("Été") + "/\nMusée/*\n!à garder.txt\n";
        async Task<string[]> Saved(int revision)
        {
            Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
            return (await rig.Engine.ListSnapshotFilesAsync(rig.Backup, rig.Source, rig.Destination, "default", revision, CancellationToken.None)).Select(f => f.Path)
                .Where(p => !p.EndsWith(".bin", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        }
        string[] Expected() => Directory.EnumerateFiles(rig.Source, "*.*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".bin", StringComparison.Ordinal)
            && !FilterTranslator.Evaluate(FilterTranslator.CompileRules(rig.Backup.FiltersText), FilterTranslator.ResticPath(f)).Excluded
            && !FilterTranslator.Evaluate(FilterTranslator.CompileRules(rig.Backup.FiltersText), FilterTranslator.ResticPath(Path.GetDirectoryName(f)!)).Excluded)
            .Select(f => Path.GetRelativePath(rig.Source, f).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
        var before = AccentedNames.Joined;
        try
        {
            AccentedNames.Joined = true;
            var saved = await Saved(1);
            Assert.Equal(new[] { "Musée/" + Apart("à garder") + ".txt", "Telechargements/kept.txt" }.Order(StringComparer.Ordinal), saved);
            Assert.Equal(Expected(), saved); // Count and Simulate say the same.
            if (OperatingSystem.IsMacOS()) return;
            // Two names on Windows and Linux: the file restic reads is as written.
            AccentedNames.Joined = false;
            saved = await Saved(2);
            Assert.Contains(Apart("Téléchargements") + "/big.iso", saved);
            Assert.Equal(Expected(), saved);
            Assert.Equal(rig.Backup.FiltersText, File.ReadAllText(ResticEngine.ExcludeFilePath(rig.PlanId)));
        }
        finally { AccentedNames.Joined = before; }
    }

    /// <summary>Stored in the source itself, not in a folder of it.</summary>
    [Fact]
    public async Task A_backup_stored_in_its_own_source_holds_the_files_and_not_the_storage()
    {
        await using var rig = new Rig("own-source", inline: true);
        rig.Destination.PathOrSubpath = rig.Source;
        for (var i = 0; i < 3; i++) Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        Assert.Equal(20, (await rig.Engine.ListSnapshotFilesAsync(rig.Backup, rig.Source, rig.Destination, "default", 1, CancellationToken.None)).Count);
        // A drive as a whole, and a share.
        string[] Rules(string source, string storage) => OwnStorage.With("", [source], [new BackupTarget { DestinationId = "d" }],
            new Destination { Id = "d", Kind = DestinationKind.LocalFolder, PathOrSubpath = storage }).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(OperatingSystem.IsWindows() ? "Z:/config" : "/config", OperatingSystem.IsWindows() ? Rules("Z:\\", "z:\\") : Rules("/", "/"));
        if (OperatingSystem.IsWindows()) Assert.Contains("nas/share/Back/config", Rules(@"\\nas\share", @"\\nas\share\Back"));
        Assert.Empty(Rules(Path.Combine(rig.Source, "photos"), rig.Source));
    }

    /// <summary>D:\Data backed up to D:\ itself: restic stores in D:\data, and
    /// every backup stored the ones before again (U463).</summary>
    [Fact]
    public async Task A_source_that_is_restics_own_folder_in_the_destination_does_not_grow_the_storage()
    {
        await using var rig = new Rig("own-data", inline: true);
        rig.Destination.PathOrSubpath = rig.Workspace.Sub("wholedrive");
        var source = Path.Combine(rig.Destination.PathOrSubpath, "data");
        Directory.CreateDirectory(Path.Combine(source, "01"));
        File.WriteAllBytes(Path.Combine(source, "01", "january.jpg"), RandomNumberGenerator.GetBytes(300_000));
        rig.Backup.SourcePaths = [source];
        long Size() => new DirectoryInfo(source).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        var sizes = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(BackupRunStatus.Success, (await rig.Engine.BackupPruneCheckAsync(rig.Backup, source, rig.Destination, "default", CancellationToken.None, rig.Log.Enqueue)).Status);
            sizes.Add(Size());
        }
        Assert.InRange(sizes[2] - sizes[0], 0, 100_000);
        var listed = await rig.Engine.ListSnapshotFilesAsync(rig.Backup, source, rig.Destination, "default", 2, CancellationToken.None);
        Assert.Equal("01/january.jpg", Assert.Single(listed).Path);
        Assert.Contains(rig.Log, l => l.EndsWith("what it stores there is left out.", StringComparison.Ordinal));
    }

    /// <summary>A drive unplugged while it is read (U463): restic passes over
    /// what it no longer finds and ends without an error. The backup was a
    /// complete one, and the cleanup removed the full one before it.</summary>
    [Fact]
    public async Task A_source_that_goes_while_it_is_read_is_said_and_never_costs_the_last_backup()
    {
        PlatformTest.WindowsOnly("a junction stands in for the drive");
        await using var rig = new Rig("unplugged", inline: true);
        rig.Backup.KeepPolicy = "1";
        var data = Path.Combine(rig.Workspace.Sub("drive"), "data");
        for (var d = 0; d < 10; d++)
        {
            var dir = Directory.CreateDirectory(Path.Combine(data, $"d{d:000}")).FullName;
            for (var f = 0; f < 20; f++) File.WriteAllText(Path.Combine(dir, $"f{f}.txt"), d + " " + f);
        }
        var link = Path.Combine(rig.Workspace.Root, "X");
        void Connect() { using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{Path.GetDirectoryName(data)}\"") { CreateNoWindow = true, UseShellExecute = false })!; p.WaitForExit(); }
        var source = Path.Combine(link, "data");
        rig.Backup.SourcePaths = [source];
        Task<RunRecord> Go() => rig.Engine.BackupPruneCheckAsync(rig.Backup, source, rig.Destination, "default", CancellationToken.None, rig.Log.Enqueue);
        Connect();
        try
        {
            Assert.Equal(BackupRunStatus.Success, (await Go()).Status);
            var full = Assert.Single(await SnapshotsAsync(rig)).Id;
            // Twice: the second time, the one before is itself short of files.
            for (var round = 0; round < 2; round++)
            {
                rig.Forget();
                // New contents, sent slowly: still being read when the drive goes
                // (a quick computer had read all of it: GitHub, 29 December 2026).
                foreach (var file in Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories)) File.WriteAllBytes(file, RandomNumberGenerator.GetBytes(400_000));
                rig.Backup.BandwidthLimitKBps = 10_000; // 8 seconds
                var going = Go();
                while (!going.IsCompleted && !rig.Log.Any(l => l.StartsWith("[progress]", StringComparison.Ordinal) && l.Contains(" files", StringComparison.Ordinal))) await Task.Delay(5);
                Directory.Delete(link);
                var run = await going;
                output.WriteLine($"{(run.EndedUtc - run.StartedUtc)?.TotalSeconds:F1} s {run.Status} {run.Summary}");
                if (run.Status != BackupRunStatus.Failed) // restic had not started, or named a file it lost
                {
                    Assert.Equal(BackupRunStatus.Warning, run.Status);
                    Assert.Contains("was disconnected or moved while it was being backed up", Assert.Single(run.Warnings));
                }
                Assert.Contains(await SnapshotsAsync(rig), s => s.Id == full);
                Connect();
            }
            // Back: the next backup is complete, and the only one kept.
            rig.Backup.BandwidthLimitKBps = 0;
            Assert.Equal(BackupRunStatus.Success, (await Go()).Status);
            Assert.DoesNotContain(await SnapshotsAsync(rig), s => s.Id == full);
        }
        finally { if (Directory.Exists(link)) Directory.Delete(link); }
        // A folder a drive was mounted at is empty without it; one with nothing read is not that.
        var empty = rig.Workspace.Sub("mountpoint");
        Assert.True(ResticEngine.SourceGone(empty, filesRead: true));
        Assert.False(ResticEngine.SourceGone(empty, filesRead: false));
        Assert.False(ResticEngine.SourceGone(rig.Source, filesRead: true));
    }

    /// <summary>What a backup cut short had stored is part of no revision:
    /// Prune found nothing to remove and left it (U463).</summary>
    /// <param name="byForce">restic didn't end by itself in time (a busy
    /// computer), or the power went: what it was writing stays half-written.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prune_frees_what_a_backup_cut_short_left(bool byForce)
    {
        await using var rig = new Rig("left-behind");
        rig.Engine.LineWritten += rig.Log.Enqueue;
        await rig.BackUpAsync();
        long Size() => new DirectoryInfo(rig.Destination.PathOrSubpath!).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => { try { return f.Length; } catch (IOException) { return 0; } });
        var before = Size();
        // Nothing left behind: nothing to do.
        rig.Forget();
        await StorageCleaner.FreeSpaceAsync(rig.Engine, rig.Backup, rig.Destination, "default", false, CancellationToken.None, null);
        Assert.Empty(rig.Ran("prune"));
        for (var i = 0; i < 10; i++) File.WriteAllBytes(Path.Combine(rig.Source, $"big{i}.bin"), RandomNumberGenerator.GetBytes(20_000_000));
        rig.Backup.BandwidthLimitKBps = 10_000; // 20 seconds: stopped long before the end
        using (var stop = new CancellationTokenSource())
        {
            var run = rig.BackUpAsync(stop.Token);
            while (!run.IsCompleted && Size() < before + 40_000_000) await Task.Delay(20);
            var wait = ResticRunner.GentleStopWait;
            if (byForce) ResticRunner.GentleStopWait = TimeSpan.Zero;
            stop.Cancel();
            try { await run; } catch (OperationCanceledException) { }
            finally { ResticRunner.GentleStopWait = wait; }
        }
        rig.Backup.BandwidthLimitKBps = 0;
        Assert.True(Size() > before + 20_000_000, "the backup was cut short too early or too late: " + Size());
        var kept = await rig.Engine.PruneToLatestAsync(rig.Backup, rig.Source, rig.Destination, "default", CancellationToken.None);
        Assert.Equal(0, kept.SnapshotsRemoved);
        await StorageCleaner.FreeSpaceAsync(rig.Engine, rig.Backup, rig.Destination, "default", false, CancellationToken.None, null);
        Assert.True(Size() < before + 5_000_000, $"{Size() - before:N0} bytes were left: " + string.Join("\n", new DirectoryInfo(rig.Destination.PathOrSubpath!).EnumerateFiles("*", SearchOption.AllDirectories)
            .Where(f => f.Length > 100_000).Select(f => $"{f.Name} {f.Length:N0} {f.LastWriteTimeUtc:HH:mm:ss.fff}")) + "\nran " + string.Join(" | ", rig.Ran("prune").Select(r => string.Join(" ", r.Command.Arguments) + " = " + r.Result.ExitCode)) + "\n" + string.Join("\n", rig.Log.TakeLast(60)));
        output.WriteLine(rig.Log.LastOrDefault(l => l.Contains("half-written", StringComparison.Ordinal)) ?? "restic had finished what it was writing");
        // Once is enough.
        rig.Forget();
        await StorageCleaner.FreeSpaceAsync(rig.Engine, rig.Backup, rig.Destination, "default", false, CancellationToken.None, null);
        Assert.Empty(rig.Ran("prune"));
    }

    /// <summary>restic leaves the pack it was writing when it is ended, under
    /// a temporary name its prune passes over. Only those go, and only once a
    /// prune has had the storage to itself (U463).</summary>
    [Fact]
    public async Task A_prune_removes_the_files_a_stopped_backup_was_writing_and_no_other()
    {
        await using var rig = new Rig("half-written");
        rig.Engine.LineWritten += rig.Log.Enqueue;
        await rig.BackUpAsync();
        var data = Directory.EnumerateDirectories(Path.Combine(rig.Destination.PathOrSubpath!, "data")).First();
        var left = Path.Combine(data, new string('a', 64) + "-tmp-1234567890");
        string[] others = [Path.Combine(data, "holiday-tmp-1.jpg"), Path.Combine(data, new string('a', 64) + "-tmp-1.bak"),
            Path.Combine(rig.Destination.PathOrSubpath!, new string('b', 64) + "-tmp-5")];
        foreach (var file in others.Prepend(left)) File.WriteAllBytes(file, new byte[3_000_000]);
        var packs = Directory.EnumerateFiles(Path.Combine(rig.Destination.PathOrSubpath!, "data"), "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f).Length == 64).ToList();
        Assert.Equal([left], HalfWrittenFiles.In(rig.Destination.PathOrSubpath!));
        Assert.Empty(HalfWrittenFiles.In("rclone:drive:backups"));

        // One that fails changes nothing: it never had the storage to itself.
        var config = Path.Combine(rig.Destination.PathOrSubpath!, "config");
        File.Move(config, config + "-away");
        await Assert.ThrowsAnyAsync<Exception>(() => rig.Engine.PruneExhaustiveAsync(rig.Backup, rig.Destination, "default", CancellationToken.None));
        Assert.True(File.Exists(left));
        File.Move(config + "-away", config);

        await rig.Engine.PruneExhaustiveAsync(rig.Backup, rig.Destination, "default", CancellationToken.None);
        Assert.False(File.Exists(left));
        Assert.All(others, file => Assert.True(File.Exists(file)));
        Assert.All(packs, file => Assert.True(File.Exists(file)));
        Assert.Contains(rig.Log, l => l.Contains("Removed 1 half-written file of backups that were stopped"));
    }

    /// <summary>restic makes a check a cache as large as the storage's index
    /// and folder lists, and removes it only when it ends by itself: ended by
    /// force, it stayed in the temporary folder for good (U463).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_check_leaves_no_cache_behind(bool byForce)
    {
        await using var rig = new Rig("check-cache");
        File.WriteAllBytes(Path.Combine(rig.Source, "big.bin"), RandomNumberGenerator.GetBytes(60_000_000));
        await rig.BackUpAsync();
        static string[] InTemp() => Directory.GetDirectories(Path.GetTempPath(), "restic-check-cache-*");
        static string[] Own() => Directory.Exists(EngineWorkPaths.CheckCacheDir) ? Directory.GetDirectories(EngineWorkPaths.CheckCacheDir) : [];
        var before = InTemp();
        rig.Backup.CheckReadDataSample = true;
        // Half a minute of reading, or a few seconds: at full speed it can be over before it is looked at.
        rig.Backup.BandwidthLimitKBps = byForce ? 2_000 : 15_000;
        var (seen, wait) = (false, ResticRunner.GentleStopWait);
        using var stop = new CancellationTokenSource();
        var check = rig.Engine.RunCheckOnlyAsync(rig.Backup, rig.Source, rig.Destination, "default", stop.Token, rig.Log.Enqueue);
        try
        {
            while (!check.IsCompleted && !(seen && byForce))
            {
                seen |= Own().Any(folder => { try { return Directory.EnumerateDirectories(folder, "restic-check-cache-*").Any(c => Directory.EnumerateDirectories(c).Any()); } catch (IOException) { return false; } });
                await Task.Delay(5);
            }
            if (byForce) { ResticRunner.GentleStopWait = TimeSpan.Zero; stop.Cancel(); }
            try { await check; } catch (OperationCanceledException) { }
        }
        finally { ResticRunner.GentleStopWait = wait; }
        // Failed on GitHub's Windows machine only (2 January 2027): say what there was instead.
        Assert.True(seen, $"The check's cache was not in Backspace's own folder ({EngineWorkPaths.CheckCacheDir}). In Temp: {string.Join(", ", InTemp().Except(before))}. Check: {check.Status}. Log:\n"
            + string.Join("\n", rig.Log.TakeLast(25)));
        Assert.Empty(InTemp().Except(before));
        for (var i = 0; i < 100 && Own().Length > 0; i++) await Task.Delay(100);
        Assert.Empty(Own());
    }

    /// <summary>Another computer checking the same storage has it to itself:
    /// the backup failed at once (U463). It waits now, and says so.</summary>
    [Fact]
    public async Task A_backup_waits_while_another_computer_checks_the_storage()
    {
        await using var rig = new Rig("waits-for-check");
        File.WriteAllBytes(Path.Combine(rig.Source, "data.bin"), RandomNumberGenerator.GetBytes(40_000_000));
        await rig.BackUpAsync();
        var previous = ResticEngine.LockWaitInterval;
        ResticEngine.LockWaitInterval = TimeSpan.FromSeconds(1);
        using var stop = new CancellationTokenSource();
        var check = ResticRunner.RunAsync(new ResticCommand(AppPaths.ResticBinary, rig.Repository, ["check", "--read-data", "--no-cache", "--limit-download", "300"]), null, null, stop.Token);
        try
        {
            var locks = Path.Combine(rig.Destination.PathOrSubpath!, "locks");
            for (var i = 0; i < 400 && !check.IsCompleted && !Directory.EnumerateFiles(locks).Any(); i++) await Task.Delay(50);
            var backup = rig.BackUpAsync();
            for (var i = 0; i < 1200 && !backup.IsCompleted && !rig.Log.Any(l => l.Contains("in use by another operation", StringComparison.Ordinal)); i++) await Task.Delay(50);
            Assert.False(backup.IsCompleted);
            Assert.False(check.IsCompleted);
            stop.Cancel();
            try { await check; } catch (OperationCanceledException) { }
            Assert.Equal(BackupRunStatus.Success, (await backup).Status);
        }
        finally { ResticEngine.LockWaitInterval = previous; stop.Cancel(); }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public readonly TempWorkspace Workspace;
        public readonly SecretsStore Secrets;
        public readonly Destination Destination;
        public readonly Backup Backup;
        public readonly string Source;
        public readonly string Password = Guid.NewGuid().ToString("N");
        public readonly ResticEngine Engine;
        public readonly ConcurrentQueue<(ResticCommand Command, ResticResult Result)> Commands = new();
        public readonly ConcurrentQueue<string> Log = new();

        public Rig(string label, bool inline = false)
        {
            Assert.True(File.Exists(AppPaths.ResticBinary), "restic is needed: " + AppPaths.ResticBinary);
            Workspace = new TempWorkspace(label);
            Secrets = new SecretsStore();
            Source = Workspace.Sub("source");
            for (var i = 0; i < 20; i++) File.WriteAllBytes(Path.Combine(Source, $"file{i:00}.bin"), RandomNumberGenerator.GetBytes(8 * 1024));
            Destination = new Destination { Id = "dest-" + label, Name = "Local " + label, Kind = DestinationKind.LocalFolder,
                PathOrSubpath = Workspace.Sub("repo"), Encrypted = true, StoragePasswordRef = Secrets.PutNew("direct-" + label, Password) };
            Backup = new Backup { Id = "backup-" + label, Name = "Direct " + label, SourcePaths = { Source }, UseVss = false,
                VssDisabledAcknowledged = true, KeepPolicy = "2",
                PruneSchedule = inline ? null : new BackupSchedule(),
                Targets = { new BackupTarget { DestinationId = "dest-" + label, StorageName = "default" } } };
            Engine = new ResticEngine(Secrets);
            Engine.ResticCommandFinished += (command, result) => Commands.Enqueue((command, result));
        }

        public string PlanId => ResticEngine.MakePlanId(Backup, Source, Destination, "default");
        public string RepoId => ResticEngine.MakeRepoId(Destination, "default");

        public Task<RunRecord> BackUpAsync(CancellationToken ct = default) =>
            Engine.BackupPruneCheckAsync(Backup, Source, Destination, "default", ct, Log.Enqueue);

        public (ResticCommand Command, ResticResult Result)[] Ran(string first) => Commands.Where(c => c.Command.Arguments[0] == first).ToArray();

        public void Forget() { Commands.Clear(); Log.Clear(); }

        public ResticRepository Repository => Engine.BuildResticRepository(Destination, Backup);

        public async Task<ResticResult> ResticAsync(params string[] arguments)
        {
            var result = await ResticRunner.RunAsync(new ResticCommand(AppPaths.ResticBinary, Repository, arguments) { CaptureOutput = 1 << 20 },
                null, null, CancellationToken.None);
            Assert.True(result.Succeeded, string.Join(' ', arguments) + ": " + result.ErrorText);
            return result;
        }

        public ValueTask DisposeAsync()
        {
            Workspace.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static string? Parent((ResticCommand Command, ResticResult Result) backup)
    {
        var arguments = ResticRunner.Arguments(backup.Command).ToList();
        var at = arguments.IndexOf("--parent");
        return at < 0 ? null : arguments[at + 1];
    }

    // The plan's listing, without a lock since U429.
    private static bool IsListing((ResticCommand Command, ResticResult Result) c) =>
        c.Command.Arguments.SequenceEqual(["snapshots", "--json", "--no-lock"]) && c.Command.Trailing is ["--tag", var tags, ..]
            && tags.StartsWith("plan:", StringComparison.Ordinal);

    private static bool IsReadingOne((ResticCommand Command, ResticResult Result) c) =>
        c.Command.Arguments.SequenceEqual(["snapshots", "--json", "--no-lock"]) && c.Command.Trailing?.FirstOrDefault() != "--tag";

    /// <summary>The list that matches the backup's snapshots to its folders (U292).</summary>
    private static bool IsMatchingSources((ResticCommand Command, ResticResult Result) c) =>
        c.Command.Arguments.SequenceEqual(["snapshots", "--json", "--no-lock"]) && c.Command.Trailing is ["--tag", var tags, ..]
            && tags.StartsWith("created-by:", StringComparison.Ordinal);

    private static async Task<List<(string Id, string[] Paths, string[] Tags)>> SnapshotsAsync(Rig rig)
    {
        var listed = await rig.ResticAsync("snapshots", "--json");
        using var json = JsonDocument.Parse(listed.Output);
        return json.RootElement.EnumerateArray().Select(s => (s.GetProperty("id").GetString()!,
            s.GetProperty("paths").EnumerateArray().Select(p => p.GetString()!).ToArray(),
            s.GetProperty("tags").EnumerateArray().Select(p => p.GetString()!).ToArray())).ToList();
    }

    /// <summary>A backup with its cleanup after it (checks are entries of
    /// their own since U179, never inside a backup): restic only; the parent
    /// of the second backup is the first one's snapshot, confirmed by reading
    /// that one snapshot instead of listing them all; the records hold what
    /// the next backup needs.</summary>
    [Fact]
    public async Task Backups_with_their_cleanup_run_restic_alone_and_remember_their_snapshot()
    {
        await using var rig = new Rig("alone", inline: true);
        var first = await rig.BackUpAsync();
        Assert.True(first.Status == BackupRunStatus.Success, first.Summary);
        Assert.StartsWith("Backup result: STATUS_SUCCESS.", first.Summary);
        Assert.Contains(rig.Commands, c => c.Command.Arguments.SequenceEqual(["cat", "--no-lock", "config"]) && c.Result.ExitCode == 10);
        Assert.Single(rig.Ran("init"));
        Assert.Contains(rig.Commands, IsListing);
        Assert.DoesNotContain(rig.Commands, IsReadingOne);
        // Its folders are matched to what the destination holds once (U292)...
        Assert.Single(rig.Commands, IsMatchingSources);
        Assert.Null(Parent(Assert.Single(rig.Ran("backup"))));
        // No full prune known: the first cleanup prunes everything.
        Assert.Single(rig.Ran("prune"));
        Assert.Contains(rig.Ran("forget"), c => !c.Command.Arguments.Contains("--prune"));
        Assert.Empty(rig.Ran("check"));
        Assert.Empty(rig.Ran("unlock"));
        var snapshot1 = Assert.Single(await SnapshotsAsync(rig));
        Assert.Equal(snapshot1.Id, MaintenanceRecords.RememberedSnapshot(rig.PlanId));
        Assert.NotNull(MaintenanceRecords.LastFullPrune(rig.RepoId));
        Assert.False(MaintenanceRecords.PreviousBackupUnfinished(rig.PlanId));

        rig.Forget();
        File.WriteAllText(Path.Combine(rig.Source, "new.txt"), "second");
        var second = await rig.BackUpAsync();
        Assert.True(second.Status == BackupRunStatus.Success, second.Summary);
        Assert.Empty(rig.Ran("cat"));
        Assert.Empty(rig.Ran("init"));
        Assert.DoesNotContain(rig.Commands, IsListing);
        Assert.Single(rig.Commands, IsReadingOne);
        // ...and not again while they stay the same.
        Assert.DoesNotContain(rig.Commands, IsMatchingSources);
        Assert.Equal(snapshot1.Id, Parent(Assert.Single(rig.Ran("backup"))));
        Assert.Empty(rig.Ran("prune"));
        Assert.Contains(rig.Ran("forget"), c => c.Command.Arguments.Contains("--prune"));
        Assert.Equal(2, (await SnapshotsAsync(rig)).Count);
        Assert.Contains(rig.Log, l => l.StartsWith("[setup] Previous backup to «", StringComparison.Ordinal) && l.Contains(snapshot1.Id[..8]));
        Assert.Contains(rig.Log, l => l.StartsWith(BackupLiveProgress.RecapPrefix, StringComparison.Ordinal));

        // The log shows each command (as Verbose detail, U196), never the password.
        Assert.Contains(rig.Log, l => l.Contains("\tdebug\tcommand: ", StringComparison.Ordinal) && l.Contains(" backup --json ", StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Log, l => l.Contains(rig.Password, StringComparison.Ordinal));
    }

    /// <summary>U367: what the destination holds is known afterwards without
    /// reading it: it started empty, and each backup is added. A destination
    /// used before the list was kept is read once.</summary>
    [Fact]
    public async Task What_the_destination_holds_is_kept_without_reading_it_again()
    {
        await using var rig = new Rig("saved-list", inline: true);
        var lists = SnapshotListStore.ForOwner();
        async Task<List<string>> HeldAsync() => (await SnapshotsAsync(rig)).Select(s => s.Id).Order().ToList();
        List<string> Saved() => lists.Read(rig.RepoId, rig.Destination)!.Snapshots.Select(s => s.Id).Order().ToList();
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        Assert.Equal(await HeldAsync(), Saved());

        // As an earlier version left it: read once, then added to again.
        lists.Forget(rig.RepoId);
        rig.Forget();
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        Assert.Single(rig.Commands, IsMatchingSources);
        Assert.Equal(await HeldAsync(), Saved());
        Assert.Equal(2, Saved().Count);

        // One that couldn't read a file says so in the saved list too.
        if (!OperatingSystem.IsWindows()) return; // an open file is read on macOS and Linux
        var held = Path.Combine(rig.Source, "held.txt");
        File.WriteAllText(held, "held");
        using (new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            rig.Forget();
            Assert.Equal(BackupRunStatus.Warning, (await rig.BackUpAsync()).Status);
        }
        Assert.DoesNotContain(rig.Commands, IsMatchingSources);
        Assert.Equal(await HeldAsync(), Saved());
        Assert.Equal(1, lists.Read(rig.RepoId, rig.Destination)!.Snapshots.MaxBy(s => s.UnixTimeMs)!.Errors);
    }

    /// <summary>U297 (owner, 2 December 2026): after a backup that could not
    /// read every file (its shadow copy deleted), the next one compares with the
    /// latest complete snapshot, so the files it missed are not new again.</summary>
    [Fact]
    public async Task After_a_clearly_incomplete_backup_the_parent_is_the_latest_complete_one()
    {
        await using var rig = new Rig("after-incomplete");
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        File.WriteAllText(Path.Combine(rig.Source, "two.txt"), "two");
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        var snapshots = (await SnapshotsAsync(rig)).Select(s => s.Id).ToList();
        Assert.Equal(2, snapshots.Count);
        var latest = MaintenanceRecords.RememberedSnapshot(rig.PlanId)!;
        var earlier = snapshots.Single(id => id != latest);
        // As if the latest had not read every file, and the earlier one had.
        MaintenanceRecords.CompleteBackup(rig.PlanId, DateTime.UtcNow.AddMinutes(-10), earlier);
        MaintenanceRecords.BackupFinished(rig.PlanId, DateTime.UtcNow, latest, incomplete: true);
        rig.Forget();
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        Assert.Equal(earlier, Parent(Assert.Single(rig.Ran("backup"))));
        Assert.Contains(rig.Log, l => l.Contains("this one compares with snapshot " + earlier[..8], StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("other plan")]
    [InlineData("other folder")]
    [InlineData("unreadable")]
    [InlineData("none")]
    [InlineData("unfinished")]
    public async Task A_remembered_snapshot_that_is_wrong_falls_back_to_the_plans_latest(string wrong)
    {
        await using var rig = new Rig("parent-" + wrong.Replace(' ', '-'));
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        File.WriteAllText(Path.Combine(rig.Source, "two.txt"), "two");
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        var snapshots = await SnapshotsAsync(rig);
        Assert.Equal(2, snapshots.Count);
        var latest = MaintenanceRecords.RememberedSnapshot(rig.PlanId)!;
        var older = snapshots.Single(s => s.Id != latest).Id;
        var expectedParent = latest;
        switch (wrong)
        {
            case "missing":
                // Removed from the repository: the plan's latest is then the older one.
                await rig.ResticAsync("forget", latest);
                expectedParent = older;
                break;
            case "other plan":
            {
                // A snapshot of another backup in the same repository.
                var other = Path.Combine(rig.Workspace.Sub("other"), "x.txt");
                File.WriteAllText(other, "other");
                var made = await rig.ResticAsync("backup", "--json", Path.GetDirectoryName(other)!, "--tag", "plan:another", "--tag", "created-by:backspace");
                MaintenanceRecords.BackupFinished(rig.PlanId, DateTime.UtcNow, SnapshotId(made.Output));
                break;
            }
            case "other folder":
            {
                // This plan's labels on another folder, made before the
                // plan's latest (the list takes the latest).
                var folder = rig.Workspace.Sub("elsewhere");
                File.WriteAllText(Path.Combine(folder, "y.txt"), "elsewhere");
                var made = await rig.ResticAsync("backup", "--json", folder, "--tag", "plan:" + rig.PlanId, "--tag", "created-by:backspace",
                    "--time", DateTime.Now.AddDays(-30).ToString("yyyy-MM-dd HH:mm:ss"));
                MaintenanceRecords.BackupFinished(rig.PlanId, DateTime.UtcNow, SnapshotId(made.Output));
                break;
            }
            case "unreadable":
            {
                // Damaged in the repository, and not in restic's own cache
                // (which restic would read instead): restic cannot read it,
                // and lists the others.
                var repositoryId = ResticEngine.RepositoryId((await rig.ResticAsync("cat", "config")).Output)!;
                PlatformTest.Overwrite(Path.Combine(rig.Destination.PathOrSubpath!, "snapshots", latest), RandomNumberGenerator.GetBytes(300));
                // restic's cache: LocalAppData on Windows, ~/Library/Caches on
                // macOS, $XDG_CACHE_HOME or ~/.cache elsewhere.
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var cacheRoot = Environment.GetEnvironmentVariable("RESTIC_CACHE_DIR") is { Length: > 0 } set ? set
                    : OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "restic")
                    : OperatingSystem.IsMacOS() ? Path.Combine(home, "Library", "Caches", "restic")
                    : Path.Combine(Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } xdg ? xdg : Path.Combine(home, ".cache"), "restic");
                foreach (var cached in new[] { Path.Combine(cacheRoot, repositoryId, "snapshots", latest[..2], latest), Path.Combine(cacheRoot, repositoryId, "snapshots", latest) })
                    if (File.Exists(cached)) File.Delete(cached);
                expectedParent = older;
                break;
            }
            case "none":
                File.Delete(MaintenanceRecords.OwnFile);
                break;
            case "unfinished":
                // A later backup started and did not finish: it may have saved
                // a snapshot nothing remembers, so the list decides.
                MaintenanceRecords.BackupStarted(rig.PlanId, DateTime.UtcNow);
                break;
        }
        rig.Forget();
        File.WriteAllText(Path.Combine(rig.Source, "three.txt"), "three");
        var run = await rig.BackUpAsync();
        Assert.True(run.Status == BackupRunStatus.Success, run.Summary);
        Assert.Single(rig.Commands, IsListing);
        Assert.Equal(expectedParent, Parent(Assert.Single(rig.Ran("backup"))));
        if (wrong is "none" or "unfinished") Assert.DoesNotContain(rig.Commands, IsReadingOne);
        else
        {
            Assert.Single(rig.Commands, IsReadingOne);
            Assert.Contains(rig.Log, l => l.StartsWith("[backspace] The previous backup Backspace remembered", StringComparison.Ordinal));
        }
        output.WriteLine(string.Join("\n", rig.Log.Where(l => l.StartsWith("[backspace]") || l.StartsWith("[setup]"))));
    }

    private static string SnapshotId(string backupJson) =>
        backupJson.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith('{'))
            .Select(l => JsonDocument.Parse(l).RootElement).Last(e => e.GetProperty("message_type").GetString() == "summary")
            .GetProperty("snapshot_id").GetString()!;

    /// <summary>Exit code 3: a file restic could not read. The backup is
    /// saved with a warning, and remembered.</summary>
    [Fact]
    public async Task A_file_restic_cannot_read_gives_a_saved_backup_with_a_warning()
    {
        PlatformTest.WindowsOnly("a file another program holds open (Linux and macOS have no such sharing locks)");
        await using var rig = new Rig("partial");
        using (new FileStream(Path.Combine(rig.Source, "file00.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var run = await rig.BackUpAsync();
            Assert.Equal(BackupRunStatus.Warning, run.Status);
            // Which file, and why (U375).
            Assert.Equal($"Backup result: STATUS_WARNING. 1 file or folder couldn't be read: {Path.Combine(rig.Source, "file00.bin")} (another program has it open). The rest of the backup is saved.", run.Summary);
            Assert.Contains(rig.Log, l => l == $"[skip] Couldn't read {Path.Combine(rig.Source, "file00.bin")}: another program has it open");
            Assert.Equal(3, Assert.Single(rig.Ran("backup")).Result.ExitCode);
            Assert.Contains(rig.Log, l => l.StartsWith("[restic] {\"message_type\":\"error\"", StringComparison.Ordinal) && l.Contains("file00.bin"));
        }
        Assert.Equal((await SnapshotsAsync(rig)).Single().Id, MaintenanceRecords.RememberedSnapshot(rig.PlanId));
    }

    /// <summary>A file another program holds is in the backup with its whole
    /// content, or the backup says it is missing: never neither. Which of the
    /// two depends on how it is held and on this process's rights: Windows
    /// lets an administrator's backup read a file held only for reading (saved
    /// whole on GitHub's machine), and nobody one held for writing.</summary>
    [Theory]
    [InlineData(FileAccess.Read)]
    [InlineData(FileAccess.ReadWrite)]
    public async Task A_file_another_program_holds_is_saved_whole_or_said_to_be_missing(FileAccess access)
    {
        PlatformTest.WindowsOnly("a file another program holds open (Linux and macOS have no such sharing locks)");
        await using var rig = new Rig("held-" + access);
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        var held = Path.Combine(rig.Source, "held.txt");
        var content = Guid.NewGuid().ToString("N");
        File.WriteAllText(held, content);
        RunRecord run;
        using (new FileStream(held, FileMode.Open, access, FileShare.None)) run = await rig.BackUpAsync();
        Assert.Equal(2, (await SnapshotsAsync(rig)).Count);
        var path = (await rig.ResticAsync("ls", "--json", "latest")).Output.Split('\n').Where(l => l.Contains("held.txt", StringComparison.Ordinal))
            .Select(l => JsonDocument.Parse(l).RootElement.GetProperty("path").GetString()!).SingleOrDefault();
        output.WriteLine($"held for {access}, administrator: {Environment.IsPrivilegedProcess}: {run.Status}, in the snapshot: {path ?? "no"}");
        if (run.Status == BackupRunStatus.Success)
            Assert.Equal(content, (await rig.ResticAsync("dump", "latest", path!)).Output.Trim());
        else
        {
            Assert.Equal(BackupRunStatus.Warning, run.Status);
            Assert.Contains($"couldn't be read: {held} (another program has it open)", run.Summary);
            Assert.Null(path);
        }
    }

    /// <summary>Exit code 12: a password that no longer opens the repository
    /// is final, with restic's words (the toast's "Check its backup password"),
    /// and no new repository is ever made.</summary>
    [Fact]
    public async Task A_wrong_password_stops_the_backup_with_restics_reason()
    {
        await using var rig = new Rig("password");
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        rig.Secrets.Set(rig.Destination.StoragePasswordRef!, "not-the-password");
        rig.Forget();
        var error = await Assert.ThrowsAsync<EngineAuthFailedException>(() => rig.BackUpAsync());
        Assert.Contains("wrong password or no key found", error.Message);
        Assert.Empty(rig.Ran("backup"));
        Assert.Empty(rig.Ran("init"));
    }

    /// <summary>A network share that can't be reached is told apart from a
    /// missing repository by the system's error code the patched restic
    /// reports (U387), not by Windows' words, which follow the installed
    /// language: nothing is created there, and the backup waits for the share.</summary>
    [Fact]
    public async Task An_unreachable_share_is_known_by_its_error_code_and_nothing_is_created()
    {
        PlatformTest.WindowsOnly("a network share path (\\\\server\\share); macOS and Linux reach shares as mounted folders, whose absence is a missing folder");
        await using var rig = new Rig("share");
        rig.Destination.PathOrSubpath = @"\\backspace-test.invalid\share\repo";
        var error = await Assert.ThrowsAsync<EngineRunFailedException>(() => rig.BackUpAsync());
        Assert.Equal(10, error.ExitCode);
        Assert.Equal(53, error.SystemError); // ERROR_BAD_NETPATH
        Assert.Empty(rig.Ran("init"));
        Assert.Empty(rig.Ran("backup"));
        // A check, whose own output is text, gives the same numbers (patch 0008).
        var check = await ResticRunner.RunAsync(new ResticCommand(AppPaths.ResticBinary, rig.Repository, ["check"]), null, null, CancellationToken.None);
        Assert.Equal((10, 53), (check.ExitCode, check.SystemError));
        // Skipped for now, with its reason, even when the words aren't English.
        var french = new EngineRunFailedException("Fatal: le chemin réseau n'a pas été trouvé.", error.ExitCode, error.SystemError, false);
        Assert.Equal(EngineErrorClassifier.Verdict.Tolerable, EngineErrorClassifier.Classify(french));
        Assert.Equal("Network share unreachable", EngineErrorClassifier.ReasonForTolerable(french));
        Assert.False(EngineErrorClassifier.IsMissingRepositoryFailure(french));
    }

    /// <summary>A repository whose setup stopped halfway (keys written, no
    /// config) stops the backup instead of a second setup. Backspace's restic
    /// tells it by exit code 14 (patch 0008, U387), not in words; this test runs
    /// the bundled restic, and a second init the way Backspace runs it.</summary>
    [Fact]
    public async Task An_unfinished_repository_setup_is_recognised_from_the_bundled_restic()
    {
        await using var rig = new Rig("unfinished");
        Assert.True((await rig.ResticAsync("init")).Succeeded);
        File.Delete(Path.Combine(rig.Destination.PathOrSubpath, "config"));
        var keys = Directory.GetFiles(Path.Combine(rig.Destination.PathOrSubpath, "keys"));
        var error = await Assert.ThrowsAsync<EngineRepositoryInitializationException>(() => rig.BackUpAsync());
        Assert.StartsWith(ResticEngine.UnfinishedSetupMessage, error.Message);
        Assert.Equal(ResticRunner.AlreadyInitializedExitCode, Assert.Single(rig.Ran("init")).Result.ExitCode);
        Assert.Empty(rig.Ran("backup"));
        Assert.Equal(keys, Directory.GetFiles(Path.Combine(rig.Destination.PathOrSubpath, "keys")));
        Assert.False(File.Exists(Path.Combine(rig.Destination.PathOrSubpath, "config")));
    }

    /// <summary>U414: the cleanup after a backup met Google Drive's "500
    /// Internal Server Error" while the computer's network dropped. It is
    /// tried again after a wait and the backup ends well. An error that lasts
    /// past every try leaves the cleanup waiting for the destination, quietly,
    /// the backup a success (owner, 18 December 2026: "build it this way"),
    /// unless the backup has no quiet period for skipped runs; without a
    /// network it waits at once, untried. An error that waiting can't fix (a
    /// wrong password) is said at once and not tried again.</summary>
    [Theory]
    [InlineData(1, 7, true, BackupRunStatus.Success, 2, "ran")]
    [InlineData(99, 7, true, BackupRunStatus.Success, 4, "waits")]
    [InlineData(99, 0, true, BackupRunStatus.Warning, 4, "too long")]
    [InlineData(99, 7, false, BackupRunStatus.Success, 1, "waits")]
    [InlineData(-1, 7, true, BackupRunStatus.Warning, 1, "said")]
    public async Task A_cleanup_that_meets_a_brief_cloud_error_is_tried_again_then_waits(int failures, int quietDays, bool network,
        BackupRunStatus expected, int forgets, string cleanup)
    {
        const string busy = "Stat(<config/>) returned error, retrying after 1.399124937s: unexpected HTTP response (500): 500 Internal Server Error\n"
            + "Stat(<config/>) failed: unexpected HTTP response (500): 500 Internal Server Error\n"
            + "Fatal: unable to open config file: unexpected HTTP response (500): 500 Internal Server Error";
        const string wrongPassword = "Fatal: wrong password or no key found";
        await using var rig = new Rig("cleanup-retry", inline: true);
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        File.WriteAllText(Path.Combine(rig.Source, "more.txt"), "more");
        rig.Forget();
        rig.Backup.SkipNotificationGraceDays = quietDays;
        var delays = ResticEngine.BriefErrorRetryDelays;
        ResticEngine.BriefErrorRetryDelays = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)];
        // A cloud destination, the computer offline.
        if (!network)
        {
            Backup.NeedsNetworkOverride = d => d.Id == rig.Destination.Id ? true : null;
            ResticEngine.NetworkAvailableForTests = () => false;
        }
        var failed = 0;
        ResticRunner.AnswerForTests = command =>
        {
            if (command.Arguments[0] != "forget" || failures >= 0 && failed >= failures) return null;
            failed++;
            return failures < 0
                ? new ResticResult(12, false, ResticStop.None, TimeSpan.Zero, null, wrongPassword, "", 0, wrongPassword)
                : new ResticResult(1, false, ResticStop.None, TimeSpan.Zero, null, busy, "", 0, busy);
        };
        try
        {
            var run = await rig.BackUpAsync();
            Assert.Equal(expected, run.Status);
            Assert.Equal(forgets, rig.Ran("forget").Length);
            var said = string.Join("\n", rig.Log);
            if (failures > 0 && network)
                Assert.Contains("The cleanup could not reach Local cleanup-retry (Fatal: unable to open config file: unexpected HTTP response (500)", said);
            else
                Assert.DoesNotContain("The cleanup could not reach", said);
            var since = MaintenanceRecords.CleanupWaitingSince(rig.PlanId);
            switch (cleanup)
            {
                case "ran":
                    Assert.True(run.CleanupRan);
                    Assert.Null(run.CleanupWaitingSinceUtc);
                    Assert.Null(since);
                    Assert.DoesNotContain("maintenance", run.Summary);
                    break;
                case "waits":
                    Assert.NotNull(since);
                    Assert.Equal(since, run.CleanupWaitingSinceUtc);
                    Assert.False(run.CleanupRan);
                    Assert.Contains(network
                        ? "The cleanup waits: Local cleanup-retry could not be reached (Fatal: unable to open config file"
                        : "The cleanup waits: Local cleanup-retry could not be reached (there is no network connection)", said);
                    Assert.DoesNotContain("cleanup", run.Summary, StringComparison.OrdinalIgnoreCase);
                    Assert.Empty(run.Warnings);
                    break;
                case "too long":
                    Assert.Null(run.CleanupWaitingSinceUtc);
                    Assert.Contains("The cleanup of Local cleanup-retry has waited since", run.Summary);
                    Assert.Contains("Older backups are kept there until it runs.", run.Summary);
                    break;
                default:
                    Assert.Null(run.CleanupWaitingSinceUtc);
                    Assert.Null(since);
                    Assert.Contains("maintenance reported STATUS_ERROR", run.Summary);
                    break;
            }
            // The snapshot was saved whatever the cleanup did.
            Assert.Equal(2, JsonDocument.Parse((await rig.ResticAsync("snapshots", "--json", "--no-lock")).Output).RootElement.GetArrayLength());
        }
        finally
        {
            ResticRunner.AnswerForTests = null;
            ResticEngine.BriefErrorRetryDelays = delays;
            Backup.NeedsNetworkOverride = null;
            ResticEngine.NetworkAvailableForTests = null;
        }
    }

    /// <summary>U414: a cleanup that waited is run again on its own, as the
    /// schedule does once the destination can be reached: still unreachable,
    /// it keeps waiting from when it began, quietly; reached, it applies the
    /// keep rules as the cleanup after a backup does (a full prune only when
    /// one is due) and no longer waits.</summary>
    [Fact]
    public async Task A_waiting_cleanup_run_again_keeps_waiting_or_catches_up()
    {
        const string busy = "Fatal: unable to open config file: unexpected HTTP response (503): 503 Service Unavailable";
        await using var rig = new Rig("cleanup-catch-up", inline: true);
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        File.WriteAllText(Path.Combine(rig.Source, "more.txt"), "more");
        var delays = ResticEngine.BriefErrorRetryDelays;
        ResticEngine.BriefErrorRetryDelays = [TimeSpan.FromMilliseconds(10)];
        var unreachable = true;
        ResticRunner.AnswerForTests = command => unreachable && command.Arguments[0] == "forget"
            ? new ResticResult(1, false, ResticStop.None, TimeSpan.Zero, null, busy, "", 0, busy) : null;
        try
        {
            Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
            var since = MaintenanceRecords.CleanupWaitingSince(rig.PlanId);
            Assert.NotNull(since);
            var waiting = ScheduledRuns.ForTargets(rig.Backup, [Backup.TargetKey(rig.Destination.Id, "default")]);

            // Tried again, still unreachable: waits, from when it began.
            rig.Forget();
            var again = await rig.Engine.RunPruneOnlyAsync(waiting, rig.Source, rig.Destination, "default", default, line => rig.Log.Enqueue(line));
            Assert.Equal(BackupRunStatus.Skipped, again.Status);
            Assert.Equal(since, again.CleanupWaitingSinceUtc);
            Assert.Contains("The cleanup waits: Local cleanup-catch-up could not be reached", again.Summary);
            Assert.Empty(again.Errors);

            // Reached: forget with the keep rules, no full prune (one ran
            // after the first backup), and it no longer waits.
            unreachable = false;
            rig.Forget();
            var caughtUp = await rig.Engine.RunPruneOnlyAsync(waiting, rig.Source, rig.Destination, "default", default, line => rig.Log.Enqueue(line));
            Assert.Equal(BackupRunStatus.Success, caughtUp.Status);
            Assert.True(caughtUp.CleanupRan);
            Assert.Single(rig.Ran("forget"));
            Assert.Empty(rig.Ran("prune"));
            Assert.Null(MaintenanceRecords.CleanupWaitingSince(rig.PlanId));

            // The cleanup schedule you start yourself still ends with a full prune.
            rig.Forget();
            Assert.Equal(BackupRunStatus.Success, (await rig.Engine.RunPruneOnlyAsync(rig.Backup, rig.Source, rig.Destination, "default", default)).Status);
            Assert.Single(rig.Ran("prune"));
        }
        finally
        {
            ResticRunner.AnswerForTests = null;
            ResticEngine.BriefErrorRetryDelays = delays;
        }
    }

    /// <summary>Exit code 11 and the lock rule: a live lock held by another
    /// restic makes cleanup ask for one ordinary unlock (never --remove-all),
    /// which leaves the live lock, and one retry; the backup itself is saved.</summary>
    [Fact]
    public async Task A_live_lock_gets_one_unlock_and_one_retry_and_survives()
    {
        await using var rig = new Rig("lock", inline: true);
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        var start = ResticRunner.StartInfo(new ResticCommand(AppPaths.ResticBinary, rig.Repository,
            ["backup", "--stdin", "--stdin-filename", "held.txt", "--quiet"]));
        start.UseShellExecute = false; start.CreateNoWindow = true;
        start.RedirectStandardInput = true; start.RedirectStandardOutput = true; start.RedirectStandardError = true;
        using var held = Process.Start(start)!;
        try
        {
            var locks = Path.Combine(rig.Destination.PathOrSubpath!, "locks");
            for (var wait = Stopwatch.StartNew(); !Directory.EnumerateFiles(locks).Any(); await Task.Delay(50))
                Assert.True(wait.Elapsed < TimeSpan.FromSeconds(20), "The held restic took no lock.");
            rig.Forget();
            File.WriteAllText(Path.Combine(rig.Source, "more.txt"), "more");
            var run = await rig.BackUpAsync();
            Assert.Equal(BackupRunStatus.Warning, run.Status);
            Assert.Contains("maintenance reported STATUS_ERROR", run.Summary);
            Assert.Equal(0, Assert.Single(rig.Ran("backup")).Result.ExitCode);
            var forgets = rig.Ran("forget");
            Assert.Equal(2, forgets.Length);
            Assert.All(forgets, f => Assert.Equal(11, f.Result.ExitCode));
            Assert.Equal(new[] { "unlock" }, Assert.Single(rig.Ran("unlock")).Command.Arguments);
            Assert.DoesNotContain(rig.Commands, c => ResticRunner.Arguments(c.Command).Contains("--remove-all"));
            Assert.False(held.HasExited);
            Assert.NotEmpty(Directory.EnumerateFiles(locks));
        }
        finally
        {
            if (!held.HasExited) { held.Kill(entireProcessTree: true); await held.WaitForExitAsync(); }
        }
    }

    /// <summary>A backup stopped part way: restic stops gently (no lock left),
    /// the run says "stopped on request", and the next
    /// backup knows the previous one did not finish: it lists the snapshots
    /// rather than trust its memory, and prunes everything after its cleanup.</summary>
    [Fact]
    public async Task A_stopped_backup_is_stopped_gently_and_the_next_one_prunes_after_it()
    {
        await using var rig = new Rig("stopped", inline: true);
        Assert.Equal(BackupRunStatus.Success, (await rig.BackUpAsync()).Status);
        for (var i = 0; i < 6; i++) File.WriteAllBytes(Path.Combine(rig.Source, $"big{i}.bin"), RandomNumberGenerator.GetBytes(1 << 20));
        rig.Backup.BandwidthLimitKBps = 64;
        rig.Forget();
        using var stop = new CancellationTokenSource();
        var watch = Task.Run(async () =>
        {
            // Restic's own progress, not the preparation's (U252).
            while (!rig.Log.Any(l => l.StartsWith(BackupLiveProgress.Prefix, StringComparison.Ordinal)
                && (l.Contains("· Backing up", StringComparison.Ordinal) || l.Contains("· Scanning", StringComparison.Ordinal)
                || l.Contains("· Finishing", StringComparison.Ordinal)))) await Task.Delay(50);
            stop.Cancel();
        });
        var stopped = await rig.BackUpAsync(stop.Token).WaitAsync(TimeSpan.FromMinutes(3));
        await watch;
        Assert.Equal(BackupRunStatus.Skipped, stopped.Status);
        Assert.True(ResticEngine.WasStoppedOnRequest(stopped), stopped.Summary);
        Assert.NotEqual(ResticStop.None, Assert.Single(rig.Ran("backup")).Result.Stop);
        Assert.Contains(rig.Log, l => l.EndsWith("\tdebug\tsignal interrupt received, cleaning up", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(Path.Combine(rig.Destination.PathOrSubpath!, "locks")));
        Assert.True(MaintenanceRecords.PreviousBackupUnfinished(rig.PlanId));

        rig.Backup.BandwidthLimitKBps = 0;
        rig.Forget();
        var next = await rig.BackUpAsync();
        Assert.True(next.Status == BackupRunStatus.Success, next.Summary);
        Assert.Single(rig.Commands, IsListing);
        Assert.Single(rig.Ran("prune"));
        Assert.False(MaintenanceRecords.PreviousBackupUnfinished(rig.PlanId));
    }

    // ---- the scheduled path ----

    /// <summary>A scheduled backup is Backspace.exe --run (Task Scheduler, and
    /// the service's worker runs the same orchestrator). Two runs, with their
    /// cleanup: every process under Backspace is watched while it
    /// lasts: restic appears (so the watch sees short-lived processes). The
    /// backup has no checks: they are entries of their own (U179).</summary>
    [Fact]
    public async Task A_scheduled_backup_runs_restic_and_keeps_its_records()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var ws = new TempWorkspace("scheduled-backup");
        var source = ws.Sub("source");
        for (var i = 0; i < 40; i++) File.WriteAllBytes(Path.Combine(source, $"file{i:00}.bin"), RandomNumberGenerator.GetBytes(64 * 1024));
        var config = new ConfigStore(); config.Load();
        var secrets = new SecretsStore();
        var password = Guid.NewGuid().ToString("N");
        var destination = new Destination { Name = "Scheduled repository", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ws.Sub("repository"), Encrypted = true, StoragePasswordRef = secrets.PutNew("scheduled-backup", password) };
        var backup = new Backup { Name = "Scheduled backup", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            KeepPolicy = "2", PruneSchedule = null, // cleanup right after the backup
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        config.Update(c => { c.Backups.Add(backup); c.Destinations.Add(destination); });
        var exe = Path.ChangeExtension(typeof(ResticRunner).Assembly.Location, ".exe");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var run = 1; run <= 2; run++)
        {
            if (run == 2) File.WriteAllText(Path.Combine(source, "changed.txt"), "second run");
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("--run"); start.ArgumentList.Add(backup.Name);
            start.Environment["BACKSPACE_CONFIG_ROOT"] = ws.ConfigRoot;
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var deadline = DateTime.UtcNow.AddMinutes(3);
            while (!process.HasExited && DateTime.UtcNow < deadline)
            {
                foreach (var name in ProcessTree.NamesBelow(process.Id)) names.Add(name);
                await Task.Delay(15, TestContext.Current.CancellationToken);
            }
            Assert.True(process.HasExited, "The scheduled backup did not finish in 3 minutes.");
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            var text = await stdout + await stderr;
            output.WriteLine($"Run {run}: exit {process.ExitCode}; processes under Backspace: {string.Join(", ", names.Order())}");
            output.WriteLine(text);
            Assert.True(process.ExitCode == 0, text);
            Assert.Contains("Scheduled backup: Success - ", text);
            Assert.Contains("restic.exe", names); // the watch does see what Backspace starts
            seen.UnionWith(names);
        }

        // Both runs are in the history, with their cleanup, and the
        // repository holds both backups; the second one's parent is the first.
        var history = new LogStore().LoadHistory(backup.Id);
        Assert.Equal(2, history.Count(r => r.Status == BackupRunStatus.Success));
        var planId = ResticEngine.MakePlanId(backup, source, destination, "default");
        var remembered = MaintenanceRecords.RememberedSnapshot(planId);
        Assert.NotNull(remembered);
        Assert.NotNull(MaintenanceRecords.LastFullPrune(ResticEngine.MakeRepoId(destination, "default")));
        var listed = await ResticRunner.RunAsync(new ResticCommand(AppPaths.ResticBinary,
            new ResticRepository(destination.PathOrSubpath!, password, [], []), ["snapshots", "--json"]) { CaptureOutput = 1 << 20 },
            null, null, CancellationToken.None);
        Assert.True(listed.Succeeded, listed.ErrorText);
        using var json = JsonDocument.Parse(listed.Output);
        var snapshots = json.RootElement.EnumerateArray().ToList();
        Assert.Equal(2, snapshots.Count);
        var latest = snapshots.Single(s => s.GetProperty("id").GetString() == remembered);
        Assert.Equal(snapshots.Single(s => s.GetProperty("id").GetString() != remembered).GetProperty("id").GetString(),
            latest.GetProperty("parent").GetString());
    }

    /// <summary>The processes below one process, by name, from a snapshot of
    /// every process's parent (Windows).</summary>
    private static class ProcessTree
    {
        public static List<string> NamesBelow(int root)
        {
            var all = new List<(int Id, int Parent, string Name)>();
            var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
            if (snapshot == new IntPtr(-1)) return [];
            try
            {
                var entry = new Entry { Size = (uint)Marshal.SizeOf<Entry>() };
                for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
                    all.Add(((int)entry.ProcessId, (int)entry.ParentProcessId, entry.ExeFile));
            }
            finally { CloseHandle(snapshot); }
            var names = new List<string>();
            var visited = new HashSet<int> { root };
            var parents = new Queue<int>([root]);
            while (parents.TryDequeue(out var parent))
                foreach (var child in all.Where(p => p.Parent == parent && visited.Add(p.Id)))
                {
                    names.Add(child.Name);
                    parents.Enqueue(child.Id);
                }
            return names;
        }

        private const uint SnapProcess = 0x2;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Entry
        {
            public uint Size, Usage, ProcessId;
            public IntPtr DefaultHeapId;
            public uint ModuleId, Threads, ParentProcessId;
            public int PriorityClassBase;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snapshot, ref Entry entry);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snapshot, ref Entry entry);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    }
    /// <summary>U285 (owner, 29 November 2026: "Verbose doesn't show which
    /// files are being backed up. Is it at the end only?"). Each new or
    /// changed file, as restic finishes it, is a line shown with Verbose.</summary>
    [Fact]
    public void Each_new_or_changed_file_is_named_as_it_is_backed_up()
    {
        System.Text.Json.JsonElement Status(string action, string item, long size) => System.Text.Json.JsonSerializer.SerializeToElement(
            new { message_type = "verbose_status", action, item, data_size = size });
        long named = 0;
        Assert.Equal(@"[file] New · C:\Users\chris\Research-work\cache\model.gguf · " + HumanFormat.Size(6_580_000_000),
            ResticEngine.BackedUpFileLine(Status("new", "/C/Users/chris/Research-work/cache/model.gguf", 6_580_000_000), ref named));
        Assert.StartsWith(@"[file] Changed · C:\Users\chris\mail.sqlite", ResticEngine.BackedUpFileLine(Status("modified", @"C:\Users\chris\mail.sqlite", 10), ref named));
        Assert.True(VerboseLogFilter.IsDetailLine(@"[file] New · C:\a.txt · 1 KB"));
        // With what it added to the storage, not its size (U298).
        Assert.Equal(@"[file] New · C:\v.mp4 · " + HumanFormat.Size(1200) + " uploaded", ResticEngine.BackedUpFileLine(System.Text.Json.JsonSerializer.SerializeToElement(
            new { message_type = "verbose_status", action = "new", item = "/C/v.mp4", data_size = 230_000_000L, data_size_in_repo = 1200L }), ref named));
        // Not named: unchanged files and folders.
        Assert.Null(ResticEngine.BackedUpFileLine(Status("unchanged", "/C/Users/chris/a.txt", 10), ref named));
        Assert.Null(ResticEngine.BackedUpFileLine(Status("new", "/C/Users/chris/", 0), ref named));
        Assert.Equal(3, named);
        // Past the cap: one line says so, then nothing.
        named = ResticEngine.MaxNamedBackedUpFiles;
        Assert.StartsWith("[file] … more new or changed files", ResticEngine.BackedUpFileLine(Status("new", "/C/b.txt", 1), ref named));
        Assert.Null(ResticEngine.BackedUpFileLine(Status("new", "/C/c.txt", 1), ref named));
    }
}
