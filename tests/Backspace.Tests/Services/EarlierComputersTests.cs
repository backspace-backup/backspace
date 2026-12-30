using System;
using System.Linq;
using System.Text.Json;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U355 part 2 and U367: what Make this my computer keeps of the
/// earlier computer, for how long, and what the card says.</summary>
public class EarlierComputersTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static string P(string account, string folder) => OperatingSystem.IsWindows() ? $@"C:\Users\{account}\{folder}" : $"/home/{account}/{folder}";

    private static (AppConfig Config, Backup Ran, Backup Never) Setup()
    {
        var ran = new Backup { Name = "Papers", SourcePaths = { P("old", "Documents"), P("old", "Pictures"), P("old", "Music") }, LastSuccessUtc = Now.AddDays(-1) };
        ran.SourceLastSizeBytes[P("old", "Documents")] = 1_000;
        ran.SourceLastSizeBytes[P("old", "Pictures")] = 2_000;
        var never = new Backup { Name = "New", SourcePaths = { P("old", "Videos") } };
        return (new AppConfig { Backups = { ran, never } }, ran, never);
    }

    private static SourceRemap.Decision D(Backup b, string from, string? to, SourceRemap.Choice choice)
        => new(new SourceRemap.Move(b.Id, b.Name, from, to), choice);

    [Fact]
    public void Taking_over_keeps_the_earlier_computers_backups_six_months_with_its_folders_not_here()
    {
        var (config, ran, never) = Setup();
        var decisions = new[]
        {
            D(ran, P("old", "Documents"), P("new", "Documents"), SourceRemap.Choice.UseFound),
            D(ran, P("old", "Pictures"), null, SourceRemap.Choice.Stop),
            D(ran, P("old", "Music"), null, SourceRemap.Choice.Keep),
        };
        EarlierComputers.RecordTakeOver(config, "STUDY-PC", decisions, Now);
        SourceRemap.Apply(config, decisions);
        var entry = Assert.Single(ran.EarlierComputers);
        Assert.Equal("STUDY-PC", entry.Computer);
        Assert.Equal(Now.AddMonths(6), entry.KeepUntilUtc);
        Assert.Equal(3_000, entry.Bytes);
        Assert.Equal(new[] { (P("old", "Documents"), (string?)P("new", "Documents")), (P("old", "Pictures"), null) },
            entry.Folders.Select(f => (f.Path, f.MovedTo)));
        // Music stays in the backup: its history carries on there, not as a folder not here.
        Assert.DoesNotContain(EarlierComputers.OldFolders(ran, Now), f => f.Path == P("old", "Music"));
        // A backup that never ran has nothing to keep.
        Assert.Empty(never.EarlierComputers);
        // Saved and read back with the settings.
        var copy = JsonSerializer.Deserialize<Backup>(JsonSerializer.Serialize(ran))!;
        Assert.Equal(entry.KeepUntilUtc, Assert.Single(copy.EarlierComputers).KeepUntilUtc);
    }

    /// <summary>U463: the schedule and the window look at the same moment. A
    /// look that began before the other had saved said it a second time.</summary>
    [Fact]
    public async System.Threading.Tasks.Task The_reminder_comes_once_however_many_look_at_the_same_time()
    {
        var backups = Enumerable.Range(0, 6).Select(n => new Backup { Name = $"Reminded {n}", SourcePaths = { P("new", $"Folder{n}") },
            EarlierComputers = { new() { Computer = "STUDY-PC", KeepUntilUtc = DateTime.UtcNow.AddDays(10) } } }).ToList();
        var told = new System.Collections.Concurrent.ConcurrentBag<string>();
        var observed = ServiceLocator.Notifier.NotificationObserved;
        Assert.False(ComputerClaim.RestoreOnly, "An earlier test left this computer only restoring.");
        // Before the backups are there: a schedule or a page an earlier test
        // left may be the one that reminds, and may still be saving that when
        // these four have ended (GitHub, 30 December 2026).
        ServiceLocator.Notifier.NotificationObserved = (title, _, _, _, _) => { if (title.Contains("Reminded")) told.Add(title); };
        ServiceLocator.Config.Update(c => c.Backups.AddRange(backups));
        try
        {
            await System.Threading.Tasks.Task.WhenAll(Enumerable.Range(0, 4).Select(_ => System.Threading.Tasks.Task.Run(EarlierComputers.RemindAsync)));
            for (var until = DateTime.UtcNow.AddSeconds(20); told.Distinct().Count() < 6 && DateTime.UtcNow < until;) await System.Threading.Tasks.Task.Delay(20);
            Assert.Equal(6, told.Distinct().Count());
            Assert.Equal(6, told.Count);
        }
        finally
        {
            ServiceLocator.Notifier.NotificationObserved = observed;
            ServiceLocator.Config.Update(c => c.Backups.RemoveAll(b => backups.Any(x => x.Id == b.Id)));
        }
    }

    /// <summary>U463: the Windows service records its runs in the history, not
    /// in these settings. Its backups are kept too, and the window says when
    /// it last backed up; a backup with no run anywhere still has nothing.</summary>
    [Fact]
    public void Taking_over_keeps_what_the_background_service_backed_up()
    {
        using var tmp = new TempWorkspace("take-over");
        var logs = new LogStore(tmp.Sub("logs"));
        var (config, ran, never) = Setup();
        ran.LastSuccessUtc = null;
        Assert.Null(EarlierComputers.LastBackup(config, logs));
        Assert.Empty(EarlierComputers.Ran(config, logs));
        var ended = Now.AddDays(-1);
        logs.AppendRun(new RunRecord { BackupId = ran.Id, BackupName = ran.Name, Kind = RunKind.Backup, StartedUtc = ended.AddMinutes(-5), EndedUtc = ended, Status = BackupRunStatus.Success });
        Assert.Equal(ended, EarlierComputers.LastBackup(config, logs));
        var decisions = new[] { D(ran, P("old", "Pictures"), null, SourceRemap.Choice.Stop) };
        EarlierComputers.RecordTakeOver(config, "STUDY-PC", decisions, Now, EarlierComputers.Ran(config, logs));
        SourceRemap.Apply(config, decisions);
        Assert.Equal(P("old", "Pictures"), Assert.Single(EarlierComputers.OldFolders(ran, Now)).Path);
        Assert.Empty(never.EarlierComputers);
        // The cleanup after the first backup here leaves the old computer's Pictures.
        var kept = ResticEngine.PlanSources([new ResticEngine.SourceLabel("old-pictures", P("old", "Pictures"), ["c1"])], ran, new Destination { Name = "Disk" }, "default");
        Assert.Empty(kept.Remove);
    }

    [Fact]
    public void A_folder_said_to_be_one_here_is_its_history_and_one_no_longer_backed_up_goes_at_the_date()
    {
        var (config, ran, _) = Setup();
        var decisions = new[]
        {
            D(ran, P("old", "Documents"), P("new", "Documents"), SourceRemap.Choice.UseFound),
            D(ran, P("old", "Pictures"), null, SourceRemap.Choice.Stop),
        };
        EarlierComputers.RecordTakeOver(config, "STUDY-PC", decisions, Now);
        SourceRemap.Apply(config, decisions);
        var destination = new Destination { Name = "Disk" };
        var labels = new[]
        {
            new ResticEngine.SourceLabel("old-docs", P("old", "Documents"), ["a1"]),
            new ResticEngine.SourceLabel("old-pictures", P("old", "Pictures"), ["c1"]),
            new ResticEngine.SourceLabel("gone", P("old", "Elsewhere"), ["b1"]),
        };
        var kept = ResticEngine.PlanSources(labels, ran, destination, "default");
        Assert.Equal(new[] { "gone" }, kept.Remove.Select(l => l.PlanId));
        Assert.Equal(new[] { P("old", "Documents") }, EarlierComputers.HistoryOf(ran, P("new", "Documents"), Now));
        var keptPrint = ResticEngine.SourcesFingerprint(ran);

        // After the date: the folder no longer backed up goes; the one said to
        // be this account's Documents stays that folder's history.
        ran.EarlierComputers[0].KeepUntilUtc = DateTime.UtcNow.AddMinutes(-1);
        var after = ResticEngine.PlanSources(labels, ran, destination, "default");
        Assert.Equal(new[] { "old-pictures", "gone" }, after.Remove.Select(l => l.PlanId));
        Assert.Equal(new[] { P("old", "Documents") }, EarlierComputers.HistoryOf(ran, P("new", "Documents"), DateTime.UtcNow));
        // The cleanup that matches labels to folders runs again at the date.
        Assert.NotEqual(keptPrint, ResticEngine.SourcesFingerprint(ran));

        // This account's Documents taken out of the backup: its history goes with it.
        ran.SourcePaths.Remove(P("new", "Documents"));
        var without = ResticEngine.PlanSources(labels, ran, destination, "default");
        Assert.Contains("old-docs", without.Remove.Select(l => l.PlanId));
        Assert.Empty(EarlierComputers.HistoryOf(ran, P("new", "Documents"), DateTime.UtcNow));
    }

    /// <summary>U367 (owner, 19 December 2026: "Why would restore files still
    /// list the old folder?"): a folder said to be one here is in that
    /// folder's own list of revisions, so only one no longer backed up is
    /// offered beside the backup's folders, while it is kept.</summary>
    [Fact]
    public void Restore_files_lists_apart_only_a_folder_no_longer_backed_up()
    {
        var (config, ran, _) = Setup();
        var decisions = new[]
        {
            D(ran, P("old", "Documents"), P("new", "Documents"), SourceRemap.Choice.UseFound),
            D(ran, P("old", "Pictures"), null, SourceRemap.Choice.Stop),
        };
        EarlierComputers.RecordTakeOver(config, "STUDY-PC", decisions, Now);
        SourceRemap.Apply(config, decisions);
        Assert.Equal(new[] { P("old", "Pictures") }, EarlierComputers.RestorableOldFolders(ran, Now).Select(f => f.Path));
        Assert.Empty(EarlierComputers.RestorableOldFolders(ran, Now.AddMonths(7)));
    }

    [Fact]
    public void The_list_of_revisions_says_until_when_the_earlier_computers_last_one_is_kept()
    {
        var (config, ran, _) = Setup();
        var decisions = new[] { D(ran, P("old", "Documents"), P("new", "Documents"), SourceRemap.Choice.UseFound) };
        EarlierComputers.RecordTakeOver(config, "STUDY-PC", decisions, Now);
        SourceRemap.Apply(config, decisions);
        ran.KeepPolicy = "7";
        RevisionSummary R(int number, DateTime when, string? earlier) => new(number, when, 1, 1) { SnapshotId = new string((char)('a' + number), 64), EarlierFolder = earlier };
        var here = P("new", "Documents");
        var list = new[] { R(4, Now.AddDays(2), null), R(3, Now.AddDays(1), null), R(2, Now.AddDays(-1), P("old", "Documents")), R(1, Now.AddDays(-2), P("old", "Documents")) };
        var said = EarlierComputers.KeptNote(ran, here, list, Now.AddDays(3));
        Assert.StartsWith("STUDY-PC's last revision (#2) is kept until ", said);
        Assert.Contains(EarlierComputers.Date(Now.AddMonths(6)), said);
        // Only this computer's in the list, past the date, or settings that remove nothing: nothing to say.
        Assert.Null(EarlierComputers.KeptNote(ran, here, list[..2], Now.AddDays(3)));
        Assert.Null(EarlierComputers.KeptNote(ran, here, list, Now.AddMonths(7)));
        ran.KeepPolicy = "";
        Assert.Null(EarlierComputers.KeptNote(ran, here, list, Now.AddDays(3)));
    }

    [Fact]
    public void A_history_follows_a_folder_through_two_take_overs_and_never_loops()
    {
        var (config, ran, _) = Setup();
        var first = new[] { D(ran, P("old", "Documents"), P("mid", "Documents"), SourceRemap.Choice.UseFound) };
        EarlierComputers.RecordTakeOver(config, "FIRST-PC", first, Now);
        SourceRemap.Apply(config, first);
        Assert.Contains(P("mid", "Documents"), ran.SourcePaths);
        var second = new[] { D(ran, P("mid", "Documents"), P("new", "Documents"), SourceRemap.Choice.UseFound) };
        EarlierComputers.RecordTakeOver(config, "SECOND-PC", second, Now.AddDays(30));
        SourceRemap.Apply(config, second);
        Assert.Equal(new[] { P("mid", "Documents"), P("old", "Documents") }.Order(),
            EarlierComputers.HistoryOf(ran, P("new", "Documents"), Now.AddYears(2)).Order());
        // A loop recorded by hand ends instead of running for ever.
        ran.EarlierComputers.Add(new EarlierComputer { Computer = "LOOP", Folders = { new EarlierFolder { Path = P("x", "A"), MovedTo = P("x", "B") }, new EarlierFolder { Path = P("x", "B"), MovedTo = P("x", "A") } } });
        Assert.DoesNotContain(EarlierComputers.OldFolders(ran, Now), f => f.Path == P("x", "A"));
    }

    [Fact]
    public void Retention_thins_a_folder_and_its_earlier_history_as_one()
    {
        Assert.Equal(new[] { "forget", "--tag", "plan:new,created-by:backspace", "--tag", "plan:old,created-by:backspace", "--group-by=", "--keep-last=3" },
            ResticEngine.RetentionArguments("new", "backspace", ["--keep-last=3"], ["old", "old"]));
        Assert.Throws<InvalidOperationException>(() => ResticEngine.RetentionArguments("new", "backspace", ["--keep-last=3"], ["a,b"]));
        Assert.Throws<InvalidOperationException>(() => ResticEngine.RetentionArguments("new", "backspace", ["--keep-last=3"], ["new"]));
        // Keep everything stays keep everything.
        Assert.Null(ResticEngine.RetentionArguments("new", "backspace", [], ["old"]));
    }

    [Fact]
    public void The_last_backup_before_taking_over_is_protected_only_while_kept()
    {
        var (config, ran, _) = Setup();
        EarlierComputers.RecordTakeOver(config, "STUDY-PC", [], Now);
        var snapshots = new[] { ("older", Now.AddDays(-3), "plan:a"), ("last", Now.AddDays(-1), "plan:a"), ("mine", Now.AddHours(2), "plan:a") };
        var (id, from) = Assert.Single(EarlierComputers.ProtectedSnapshots(ran, snapshots, Now.AddDays(1)));
        Assert.Equal("last", id);
        Assert.Equal("STUDY-PC", from.Computer);
        Assert.Empty(EarlierComputers.ProtectedSnapshots(ran, snapshots, Now.AddMonths(7)));
        // Nothing made before: nothing to protect.
        Assert.Empty(EarlierComputers.ProtectedSnapshots(ran, new[] { ("mine", Now.AddHours(2), "plan:a") }, Now.AddDays(1)));
        // A history of two folders: each one's last backup from before.
        var two = snapshots.Append(("old-last", Now.AddDays(-2), "plan:old")).Append(("old-first", Now.AddDays(-5), "plan:old"));
        Assert.Equal(new[] { "last", "old-last" }, EarlierComputers.ProtectedSnapshots(ran, two, Now.AddDays(1)).Select(p => p.Id).Order());
    }

    [Fact]
    public void Restic_forget_dry_run_lists_kept_and_removed_snapshots_with_their_times()
    {
        var a = new string('a', 64); var b = new string('b', 64);
        using var json = JsonDocument.Parse($$"""
            [{"tags":["plan:x"],"keep":[{"id":"{{a}}","time":"2026-12-10T10:00:00.5+01:00","tags":["plan:x","created-by:backspace"]}],"remove":[{"id":"{{b}}","time":"2026-12-01T08:00:00Z"}]}]
            """);
        var listed = ResticEngine.ForgetSnapshots(json.RootElement);
        Assert.Equal(new[] { (a, new DateTime(2026, 12, 10, 9, 0, 0, 500, DateTimeKind.Utc), false), (b, new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc), true) },
            listed.Select(s => (s.Id, s.TimeUtc, s.Removed)));
        Assert.Equal(new[] { "plan:x", "" }, listed.Select(s => s.Plan));
    }

    [Fact]
    public void Keep_longer_adds_six_months_and_reminds_again_and_stop_keeping_ends_it()
    {
        var (config, ran, _) = Setup();
        EarlierComputers.RecordTakeOver(config, "STUDY-PC", [D(ran, P("old", "Pictures"), null, SourceRemap.Choice.Stop)], Now);
        var entry = ran.EarlierComputers[0];
        var soon = entry.KeepUntilUtc.AddDays(-10);
        Assert.True(EarlierComputers.EndsSoon(entry, soon));
        Assert.False(EarlierComputers.EndsSoon(entry, entry.KeepUntilUtc.AddDays(-20)));
        entry.RemindedUtc = soon;
        var end = entry.KeepUntilUtc;
        EarlierComputers.KeepLonger(ran, soon);
        Assert.Equal(end.AddMonths(6), entry.KeepUntilUtc);
        Assert.Null(entry.RemindedUtc);
        EarlierComputers.StopKeeping(ran, soon);
        Assert.Null(EarlierComputers.Shown(ran, soon));
        Assert.Empty(EarlierComputers.OldFolders(ran, soon));
    }

    [Fact]
    public void The_card_says_until_when_how_much_and_what_happens_then()
    {
        var (config, ran, _) = Setup();
        var decisions = new[] { D(ran, P("old", "Documents"), P("new", "Documents"), SourceRemap.Choice.UseFound), D(ran, P("old", "Pictures"), null, SourceRemap.Choice.Stop) };
        EarlierComputers.RecordTakeOver(config, "STUDY-PC", decisions, Now);
        SourceRemap.Apply(config, decisions);
        var entry = EarlierComputers.Shown(ran, Now)!;
        var date = EarlierComputers.Date(entry.KeepUntilUtc);
        Assert.Equal($"STUDY-PC's last backup is kept until {date} · about {HumanFormat.Size(3_000)} of files. With it, its backups of 2 folders not on this computer, in Restore files.",
            EarlierComputers.CardLine(ran, entry, Now));
        Assert.Equal($"After {date}, STUDY-PC's last backup goes under this backup's keep settings, like every other backup, and its backups of the 1 folder no longer backed up are removed at the next cleanup.",
            EarlierComputers.AfterwardsText(ran, entry, Now));
        Assert.Equal(P("new", "Documents"), EarlierComputers.OriginalPlace(ran, P("old", "Documents"), Now));
        Assert.Equal(P("old", "Pictures"), EarlierComputers.OriginalPlace(ran, P("old", "Pictures"), Now));
        // No folder not here and no size: the line says only what is known.
        var (config2, plain, _) = Setup();
        plain.SourceLastSizeBytes.Clear();
        EarlierComputers.RecordTakeOver(config2, "STUDY-PC", [], Now);
        Assert.Equal($"STUDY-PC's last backup is kept until {date}.", EarlierComputers.CardLine(plain, plain.EarlierComputers[0], Now));
    }
}
