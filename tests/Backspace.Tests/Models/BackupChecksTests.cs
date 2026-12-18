using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Platform;
using Backspace.Services.Platform.Windows;
using Xunit;

namespace Backspace.Tests.Models;

/// <summary>U179 (10 November 2026): checks are a list, one entry per check.
/// Settings saved before then convert into equivalent entries, in the app and
/// in the background service's strict reader alike.</summary>
public sealed class BackupChecksTests
{
    // The app's own settings options (ConfigStore).
    private static readonly JsonSerializerOptions App = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // The owner's settings as saved on 10 November 2026 (check fields only).
    private const string Monthly2100 = """{"frequency":"Monthly","timeOfDay":"21:00:00","weeklyDaysBitmask":127,"hourlyInterval":24,"customExpression":"","skipOnBattery":true,"stopOnBattery":true,"requireNetwork":true,"catchUpMissedRuns":true,"executionTimeLimit":"3.00:00:00"}""";
    private const string Options = """{"full":false,"samplePercent":1,"maximumSampleBytes":1073741824,"compareOriginals":false,"label":"Restore check (1% of files)"}""";

    private static string Legacy(string name, string checkSchedule, bool readData, bool restoreFiles) =>
        $$"""{"name":"{{name}}","checkSchedule":{{checkSchedule}},"pruneSchedule":null,"checkReadDataSample":{{(readData ? "true" : "false")}},"checkRestoreFiles":{{(restoreFiles ? "true" : "false")}},"restoreCheckOptions":{{Options}}}""";

    public static TheoryData<string> Readers => new() { "app", "service" };

    private static Backup Read(string json, string reader) => JsonSerializer.Deserialize<Backup>(json, reader == "app" ? App : ServiceRunAuthorization.Json)!;

    [Theory]
    [MemberData(nameof(Readers))]
    public void Local_c_and_local_dropbox_become_a_monthly_structure_check_and_test_restore(string reader)
    {
        foreach (var name in new[] { "local_c", "local_dropbox" })
        {
            var backup = Read(Legacy(name, Monthly2100, readData: false, restoreFiles: true), reader);
            Assert.Equal(new[] { CheckKind.Structure, CheckKind.TestRestore }, backup.Checks.Select(c => c.Kind));
            Assert.All(backup.Checks, c =>
            {
                Assert.Equal(ScheduleFrequency.Monthly, c.Schedule!.Frequency);
                Assert.Equal(TimeSpan.FromHours(21), c.Schedule.TimeOfDay);
                Assert.True(c.Schedule.SkipOnBattery && c.Schedule.RequireNetwork && c.Schedule.CatchUpMissedRuns);
            });
            var restore = backup.Checks[1];
            Assert.Equal(1, restore.SamplePercent);
            Assert.Equal(1073741824, restore.MaximumBytes);
            Assert.False(restore.CompareOriginals);
            Assert.False(backup.CheckReadDataSample);
        }
    }

    [Theory]
    [MemberData(nameof(Readers))]
    public void Local_d_becomes_a_monthly_data_sample_and_test_restore(string reader)
    {
        // restic's data sample also checks the structure: the same commands as before.
        var backup = Read(Legacy("local_d", Monthly2100, readData: true, restoreFiles: true), reader);
        Assert.Equal(new[] { CheckKind.DataSample, CheckKind.TestRestore }, backup.Checks.Select(c => c.Kind));
        Assert.Equal(BackupCheck.OneGiB, backup.Checks[0].MaximumBytes);
        Assert.All(backup.Checks, c => Assert.Equal(TimeSpan.FromHours(21), c.Schedule!.TimeOfDay));
        Assert.Equal("Data check (1 GiB sample)", backup.Checks[0].Title);
        Assert.Equal("Restore check (1% of files, at most 1 GiB)", backup.Checks[1].Title);
        // The saved backup no longer asks the engine for a data read itself.
        Assert.False(backup.CheckReadDataSample);
    }

    [Theory]
    [MemberData(nameof(Readers))]
    public void A_structure_only_monthly_check_and_an_after_each_backup_check_convert_too(string reader)
    {
        var sms = Read(Legacy("phonebackup", Monthly2100.Replace("21:00:00", "03:00:00"), readData: false, restoreFiles: false), reader);
        var only = Assert.Single(sms.Checks);
        Assert.Equal(CheckKind.Structure, only.Kind);
        Assert.Equal(TimeSpan.FromHours(3), only.Schedule!.TimeOfDay);
        // No check schedule saved at all meant a check after each backup.
        var inline = Read("""{"name":"old"}""", reader);
        Assert.Null(Assert.Single(inline.Checks).Schedule);
    }

    /// <summary>A restore check of all files run once from Verify is named so
    /// in its log and result, not by the saved entry's sample (owner's server,
    /// 16 December 2026: "Restore check (1% of files, at most 1 GiB) failed ...:
    /// Restore check (all files)").</summary>
    [Fact]
    public void A_check_run_once_is_named_by_its_own_choices()
    {
        var saved = new BackupCheck { Kind = CheckKind.TestRestore };
        Assert.Equal("Restore check (1% of files, at most 1 GiB)", saved.Title);
        var once = saved.Clone();
        once.OnceOptions = new Backspace.Services.TestRestoreOptions(Full: true);
        Assert.Equal("Restore check (all files)", once.Title);
        once.OnceOptions = new Backspace.Services.TestRestoreOptions(Full: false, SamplePercent: 10, MaximumSampleBytes: 0);
        Assert.Equal("Restore check (10% of files)", once.Title);
        // Every file, no limit, is all files, also where only the saved fields travel.
        Assert.Equal("Restore check (all files)", new BackupCheck { Kind = CheckKind.TestRestore, SamplePercent = 100, MaximumBytes = 0 }.Title);
    }

    [Fact]
    public void Converted_settings_save_without_the_old_fields_and_load_unchanged()
    {
        var backup = Read(Legacy("local_d", Monthly2100, readData: true, restoreFiles: true), "app");
        var saved = JsonSerializer.Serialize(backup, App);
        foreach (var old in new[] { "checkSchedule", "checkReadDataSample", "checkRestoreFiles", "restoreCheckOptions", "dataCheckLimitBytes" })
            Assert.DoesNotContain("\"" + old + "\"", saved);
        Assert.Contains("\"checks\"", saved);
        var again = Read(saved, "service");
        Assert.Equal(backup.Checks.Select(c => (c.Id, c.Kind, c.Schedule!.Frequency, c.MaximumBytes)), again.Checks.Select(c => (c.Id, c.Kind, c.Schedule!.Frequency, c.MaximumBytes)));
        // A backup whose checks were all removed stays without checks.
        backup.Checks.Clear();
        Assert.Empty(Read(JsonSerializer.Serialize(backup, App), "service").Checks);
    }

    [Fact]
    public void The_engine_is_never_asked_to_check_inside_a_backup()
    {
        Assert.NotNull(new Backup().CheckSchedule);
        Assert.NotNull(Read("""{"name":"old","checkSchedule":null}""", "app").CheckSchedule);
    }

    [Fact]
    public void New_backups_get_the_approved_defaults()
    {
        var backup = new Backup();
        BackupMaintenanceDefaults.ApplyTo(backup);
        Assert.Equal(ScheduleFrequency.Weekly, backup.PruneSchedule!.Frequency);
        Assert.Equal(0b0000_0001, backup.PruneSchedule.WeeklyDaysBitmask); // Once a week, not every day.
        // No separate structure check: the data sample checks the structure too.
        Assert.Equal(new[] { CheckKind.DataSample, CheckKind.TestRestore }, backup.Checks.Select(c => c.Kind));
        Assert.Equal(ScheduleFrequency.Weekly, backup.Checks[0].Schedule!.Frequency);
        Assert.Equal(BackupCheck.OneGiB, backup.Checks[0].MaximumBytes);
        Assert.Equal(ScheduleFrequency.Monthly, backup.Checks[1].Schedule!.Frequency);
        Assert.Equal(1, backup.Checks[1].SamplePercent);
        Assert.Equal(BackupCheck.OneGiB, backup.Checks[1].MaximumBytes);
        Assert.DoesNotContain(backup.Checks, c => c.Kind == CheckKind.FullDataRead);
        Assert.All(backup.Checks, c => Assert.Equal(TimeSpan.FromHours(3), c.Schedule!.TimeOfDay));
    }

    [Fact]
    public void Easy_mode_says_it_in_one_plain_sentence()
    {
        var backup = new Backup();
        BackupMaintenanceDefaults.ApplyTo(backup);
        Assert.Equal("Every week Backspace removes old copies it no longer needs to keep and checks that the backup is complete, "
            + "reading back 1 GiB of the stored data to make sure it is undamaged; every month it restores some files to a temporary folder "
            + "to prove they come back.", BackupCheck.Sentence(backup));
        backup.PruneSchedule = null;
        backup.Checks = [new BackupCheck { Kind = CheckKind.Structure }];
        Assert.Equal("After each backup Backspace removes old copies it no longer needs to keep and checks that the backup is complete.",
            BackupCheck.Sentence(backup));
    }

    [Fact]
    public void Yearly_checks_run_on_the_first_of_january()
    {
        var yearly = new BackupSchedule { Frequency = ScheduleFrequency.Yearly, TimeOfDay = TimeSpan.FromHours(3) };
        Assert.Equal(new DateTime(2027, 1, 1, 3, 0, 0), yearly.ComputeNextFire(new DateTime(2026, 11, 10, 12, 0, 0)));
        Assert.Equal(new DateTime(2027, 1, 1, 3, 0, 0), yearly.ComputeNextFire(new DateTime(2027, 1, 1, 2, 0, 0)));
        Assert.Equal(new DateTime(2028, 1, 1, 3, 0, 0), yearly.ComputeNextFire(new DateTime(2027, 1, 1, 3, 0, 0)));
    }

    [Fact]
    public void Each_check_is_its_own_scheduled_entry_in_run_order()
    {
        var backup = new Backup { Id = "b" };
        var restore = new BackupCheck { Kind = CheckKind.TestRestore, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Weekly } };
        var sample = new BackupCheck { Kind = CheckKind.DataSample, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Weekly } };
        var structure = new BackupCheck { Kind = CheckKind.Structure, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Weekly } };
        var afterBackup = new BackupCheck { Kind = CheckKind.Structure, Schedule = null };
        backup.Checks = [restore, sample, afterBackup, structure];
        var plans = SchedulePlan.From(new AppConfig { Backups = { backup } }).Where(p => p.Kind == ScheduledTaskKind.Check).ToList();
        Assert.Equal(new[] { structure, sample, restore }, plans.Select(p => p.Check));
        Assert.Equal(3, plans.Select(p => p.Key).Distinct().Count());
        Assert.Equal("b/Check/" + structure.Id, plans[0].Key);
    }

    [Fact]
    public void Run_summaries_are_plain()
    {
        var check = new BackupCheck { Kind = CheckKind.DataSample };
        var start = new DateTime(2026, 11, 10, 3, 0, 0, DateTimeKind.Utc);
        var run = new RunRecord { StartedUtc = start, EndedUtc = start.AddMinutes(7).AddSeconds(50) };
        run.Cells.Add(new CellOutcome { DestinationName = "Google Drive", Status = BackupRunStatus.Success, Summary = "Backup check result: STATUS_SUCCESS." });
        Assert.Equal("Data check (1 GiB sample) passed in 7m 50s.", CheckRunWording.Summary(check, run, [], metered: false));
        run.Cells[0].Status = BackupRunStatus.Failed; run.Cells[0].LastError = "pack 1a2b is damaged";
        Assert.Equal("Data check (1 GiB sample) did not pass: pack 1a2b is damaged.", CheckRunWording.Summary(check, run, [], metered: false));
        var waiting = new RunRecord { StartedUtc = start, EndedUtc = start };
        waiting.Cells.Add(new CellOutcome { DestinationName = "My Passport", Status = BackupRunStatus.Skipped, DestinationUnavailable = true });
        Assert.Equal("Data check (1 GiB sample) waits for «My Passport»: it runs by itself right after the next backup there.",
            CheckRunWording.Summary(check, waiting, ["My Passport"], metered: false));
        // A network destination is tried again sooner (U416).
        var cloud = new RunRecord { StartedUtc = start, EndedUtc = start };
        cloud.Cells.Add(new CellOutcome { DestinationName = "Google Drive", Status = BackupRunStatus.Skipped, DestinationUnavailable = true, WaitingFor = "reachable" });
        Assert.Equal("Data check (1 GiB sample) waits for «Google Drive»: it runs by itself when the network changes, a day later at the latest, or right after the next backup there.",
            CheckRunWording.Summary(check, cloud, ["Google Drive"], metered: false));
        Assert.Equal("45s", CheckRunWording.Duration(TimeSpan.FromSeconds(45)));
        Assert.Equal("20m 1s", CheckRunWording.Duration(TimeSpan.FromSeconds(1201.3)));
        Assert.Equal("1h 5m", CheckRunWording.Duration(TimeSpan.FromMinutes(65)));
        Assert.DoesNotContain("parts", CheckRunWording.Summary(check, run, [], metered: false));
    }

    [Fact]
    public void The_card_lists_each_checks_latest_result()
    {
        var now = new DateTime(2026, 11, 10, 12, 0, 0, DateTimeKind.Utc);
        var backup = new Backup { Id = "b", Enabled = true, CreatedUtc = now.AddDays(-30) };
        BackupMaintenanceDefaults.ApplyTo(backup);
        backup.Checks.Insert(0, new BackupCheck { Kind = CheckKind.Structure, Schedule = backup.Checks[0].Schedule });
        var entries = new[]
        {
            new BackupCheckEntry("1", now.AddMinutes(-90), BackupRunStatus.Success, CheckDepth.SavedDataSample, ""),
            new BackupCheckEntry("2", now.AddHours(-3), BackupRunStatus.Failed, CheckDepth.RestoreSample, ""),
        };
        var lines = BackupCheckHistory.KindLines(backup, entries, now);
        // A data sample also checks the structure.
        Assert.Equal(new[] { "Structure check · passed 1h ago", "Data check · passed 1h ago", "Restore check · failed 3h ago" }, lines);
        // A weekly check last run 20 days ago is due again.
        var old = new[] { new BackupCheckEntry("3", now.AddDays(-20), BackupRunStatus.Success, CheckDepth.RepositoryStructure, "") };
        Assert.Equal("Structure check · passed 20d ago, due now", BackupCheckHistory.KindLines(backup, old, now)[0]);
        // How long each took, on hover (owner, 28 November 2026: "the duration
        // of each last check is missing on hover").
        var timed = new[] { new BackupCheckEntry("4", now.AddDays(-20), BackupRunStatus.Success, CheckDepth.RepositoryStructure, "", TimeSpan.FromSeconds(127)) };
        Assert.Equal("Structure check · passed 20d ago, took 2m 7s, due now", BackupCheckHistory.KindLines(backup, timed, now)[0]);
        var run = new RunRecord { Id = "r", BackupId = "b", Kind = RunKind.Check, CheckKind = CheckKind.TestRestore, Status = BackupRunStatus.Success,
            StartedUtc = now.AddHours(-2), EndedUtc = now.AddHours(-2).AddMinutes(37), QueuedFor = TimeSpan.FromMinutes(5), Summary = "passed" };
        Assert.Equal(TimeSpan.FromMinutes(32), Assert.Single(BackupCheckHistory.Entries(backup, [run])).Took);
        Assert.Equal("Data check · not run yet", BackupCheckHistory.KindLines(backup, old, now)[1]);
        Assert.Equal(lines, BackupCheckHistory.State(backup, entries, now).Kinds);
        // One line on the card in the Checks list's names; a failure wins over a later pass; each check in the hover.
        var state = BackupCheckHistory.State(backup, entries, now);
        Assert.Equal("Restore check failed · 3h ago", state.Label);
        // The other checks only: the failed one is said above (U282, "so we don't include redundant info").
        Assert.EndsWith("Latest result of other checks:\nStructure check · passed 1h ago\nData check · passed 1h ago", state.Details);
        Assert.DoesNotContain("Restore check · failed", state.Details);
        backup.Checks.RemoveAll(c => c.Kind == CheckKind.TestRestore);
        var ok = BackupCheckHistory.State(backup, new[] { entries[0] }, now);
        Assert.Equal(("Data check passed · 1h ago", "ok"), (ok.Label, ok.Tone));
    }

    /// <summary>U282 (owner, 28 November 2026, with a screenshot: "Check
    /// failed · 11d ago" over "Data check · passed 1d ago" and "Restore check
    /// · passed 13h ago"): "The hover on Backup health is also not very clear,
    /// maybe even inconsistent". A failed check of unrecorded depth, the
    /// background worker having stopped, stayed red under later data checks
    /// that read the structure too.</summary>
    [Fact]
    public void A_later_check_that_covers_a_failure_clears_it_and_the_hover_says_what_the_tile_says()
    {
        var now = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        var backup = new Backup { Id = "b", Enabled = true, CreatedUtc = now.AddDays(-60) };
        backup.Checks.Add(new BackupCheck { Kind = CheckKind.DataSample });
        backup.Checks.Add(new BackupCheck { Kind = CheckKind.TestRestore });
        const string stopped = "The background worker stopped unexpectedly. Completion was not confirmed.";
        var owner = new[]
        {
            new BackupCheckEntry("r", now.AddHours(-13), BackupRunStatus.Success, CheckDepth.RestoreSample,
                "Restore check (1% of files)\n«Google Drive»: rev 26 · 6708 files recovered successfully.", TimeSpan.FromSeconds(2098)),
            new BackupCheckEntry("d", now.AddDays(-1), BackupRunStatus.Success, CheckDepth.SavedDataSample, "«Google Drive»: no errors were found", TimeSpan.FromSeconds(612)),
            new BackupCheckEntry("x", now.AddDays(-11), BackupRunStatus.Failed, CheckDepth.Unknown, stopped),
        };
        var state = BackupCheckHistory.State(backup, owner, now);
        Assert.Equal(("Restore check passed · 13h ago", "ok"), (state.Label, state.Tone));
        Assert.Equal("Restore check (1% of files) passed 13h ago, took 34m 58s.\n«Google Drive»: rev 26 · 6708 files recovered successfully.\n\n"
            + "Latest result of other checks:\nData check · passed 1d ago, took 10m 12s", state.Details);
        Assert.DoesNotContain("Unresolved", state.Details);

        // The negative cases: a shallower check, or one of the other family,
        // does not clear a failure; the same check or a deeper one does.
        Assert.True(BackupCheckHistory.Clears(CheckDepth.SavedDataSample, CheckDepth.RepositoryStructure));
        Assert.True(BackupCheckHistory.Clears(CheckDepth.AllData, CheckDepth.SavedDataSample));
        Assert.True(BackupCheckHistory.Clears(CheckDepth.RestoreAllFiles, CheckDepth.RestoreSample));
        Assert.False(BackupCheckHistory.Clears(CheckDepth.RepositoryStructure, CheckDepth.SavedDataSample));
        Assert.False(BackupCheckHistory.Clears(CheckDepth.SavedDataSample, CheckDepth.AllData));
        Assert.False(BackupCheckHistory.Clears(CheckDepth.AllData, CheckDepth.RestoreSample));
        Assert.False(BackupCheckHistory.Clears(CheckDepth.RestoreAllFiles, CheckDepth.RepositoryStructure));
        var dataFailed = new[]
        {
            new BackupCheckEntry("r", now.AddHours(-13), BackupRunStatus.Success, CheckDepth.RestoreSample, ""),
            new BackupCheckEntry("d", now.AddDays(-2), BackupRunStatus.Failed, CheckDepth.SavedDataSample, "«Google Drive»: pack 3f2a… is damaged"),
        };
        var failed = BackupCheckHistory.State(backup, dataFailed, now);
        Assert.Equal(("Data check failed · 2d ago", "fail"), (failed.Label, failed.Tone));
        Assert.Equal("Data check failed 2d ago.\n«Google Drive»: pack 3f2a… is damaged\n\nLatest result of other checks:\nRestore check · passed 13h ago", failed.Details);
        Assert.Equal("d", failed.Failed?.RunId);
        Assert.Equal(CheckKind.DataSample, BackupCheckHistory.RetryFor(backup, failed.Failed!).Kind);

        // A failure no check of the backup covers: Retry runs one once of its kind.
        var orphan = new BackupCheckEntry("x", now.AddDays(-11), BackupRunStatus.Failed, CheckDepth.AllData, "");
        var once = BackupCheckHistory.RetryFor(backup, orphan);
        Assert.Equal(CheckKind.FullDataRead, once.Kind);
        Assert.DoesNotContain(once, backup.Checks);

        // A worker that stopped before it could report: the check did not
        // finish, which is not a failure of the backup.
        var interrupted = new RunRecord { Id = "i", BackupId = "b", Kind = RunKind.Check, Status = BackupRunStatus.Failed, Interrupted = true,
            StartedUtc = now.AddHours(-2), EndedUtc = now.AddHours(-1), Summary = stopped };
        var entry = Assert.Single(BackupCheckHistory.Entries(backup, [interrupted]));
        Assert.Equal(BackupRunStatus.Warning, entry.Status);
        var shown = BackupCheckHistory.State(backup, [entry], now);
        Assert.Equal(("Check incomplete · 1h ago", "stale"), (shown.Label, shown.Tone));
        Assert.StartsWith("Check did not finish 1h ago, took 1h.\n" + stopped, shown.Details);
        interrupted.Interrupted = false;
        Assert.Equal(BackupRunStatus.Failed, Assert.Single(BackupCheckHistory.Entries(backup, [interrupted])).Status);
    }

    /// <summary>U283 (owner, 28 November 2026: "For local_dropbox, Backup
    /// health is green but the restore check hasn't run yet. Isn't it
    /// misleading? ... Neutral until all checks passed once? And warning if
    /// not passed after 24h (after the very first backup completed)?"; "1-3
    /// OK"). Green only once every check has passed at least once.</summary>
    [Fact]
    public void Backup_health_is_green_only_once_every_check_has_passed_once()
    {
        var now = new DateTime(2026, 11, 28, 22, 0, 0, DateTimeKind.Utc);
        var backup = new Backup { Id = "b", Name = "local_dropbox", Enabled = true, CreatedUtc = now.AddDays(-25), Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Weekly } };
        // Wednesdays: with every day ticked, 8 PM local could fall between the
        // check and "now" (on GitHub's UTC machines it does) and make it due.
        backup.Checks.Add(new BackupCheck { Kind = CheckKind.DataSample, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Weekly, WeeklyDaysBitmask = 1 << (int)DayOfWeek.Wednesday } });
        backup.Checks.Add(new BackupCheck { Kind = CheckKind.TestRestore, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Monthly } });
        var firstBackup = now.AddHours(-8.5);
        // local_dropbox today: its data check passed right after its first backup; the restore check has not run.
        var data = new[] { new BackupCheckEntry("d", firstBackup.AddMinutes(1), BackupRunStatus.Success, CheckDepth.SavedDataSample, "«My Passport»: no errors were found", TimeSpan.FromSeconds(39)) };
        var soon = BackupCheckHistory.State(backup, data, now, firstBackupUtc: firstBackup);
        Assert.Equal(("Restore check not run yet", "never"), (soon.Label, soon.Tone));
        Assert.True(soon.Pending);
        Assert.StartsWith("Restore check not run yet.\nEach check runs once right after the first backup; the tile turns green once every check has passed.\n\nLatest check: Data check passed 8h ago, took 39s.", soon.Details);
        // Named once: no "Restore check · not run yet" or data check line repeating it (U282).
        Assert.DoesNotContain("Restore check · not run yet", soon.Details);
        Assert.DoesNotContain("Latest result of other checks", soon.Details);
        // A day after the first backup: orange, and the banner says why.
        var late = BackupCheckHistory.State(backup, data, firstBackup.AddHours(25), firstBackupUtc: firstBackup);
        Assert.Equal(("Restore check not run yet", "stale"), (late.Label, late.Tone));
        Assert.Contains("This one was due within a day of the first backup.", late.Details);
        var banner = Backspace.ViewModels.BackupHealthSummary.Compute([backup],
            _ => new Backspace.ViewModels.CardHealth(late.Tone, BackupRunStatus.Success, firstBackup, false, false, late.Pending), firstBackup.AddHours(25));
        Assert.Equal("Not every check has passed yet", Assert.Single(banner.Affected).Reason);
        // Calm while its drive is away within the quiet period, or with automatic backups off.
        Assert.Equal("never", BackupCheckHistory.State(backup, data, firstBackup.AddHours(25), quietSkip: true, firstBackupUtc: firstBackup).Tone);
        backup.Enabled = false;
        Assert.Equal("never", BackupCheckHistory.State(backup, data, firstBackup.AddHours(25), firstBackupUtc: firstBackup).Tone);
        backup.Enabled = true;
        // Nothing checked yet after the first backup: both named as a count.
        Assert.Equal(("2 checks not run yet", "never"), (BackupCheckHistory.State(backup, [], now, firstBackupUtc: firstBackup) is var none ? (none.Label, none.Tone) : default));
        // Once the restore check has passed too: green.
        var both = data.Append(new BackupCheckEntry("r", now.AddHours(-1), BackupRunStatus.Success, CheckDepth.RestoreSample, "Restore check (1% of files)\n«My Passport»: 5 files recovered successfully.")).OrderByDescending(e => e.When).ToList();
        var green = BackupCheckHistory.State(backup, both, now, firstBackupUtc: firstBackup);
        Assert.Equal(("Restore check passed · 1h ago", "ok"), (green.Label, green.Tone));
        Assert.False(green.Pending);
        // A failure still comes first: red, not "not run yet".
        var failed = new[] { new BackupCheckEntry("d", now.AddHours(-2), BackupRunStatus.Failed, CheckDepth.SavedDataSample, "«My Passport»: pack damaged") };
        Assert.Equal("fail", BackupCheckHistory.State(backup, failed, now, firstBackupUtc: firstBackup).Tone);
    }
    /// <summary>U287 (owner, 30 November 2026): checks that failed only because
    /// Google Drive's name did not resolve turned local_c and local_d red.</summary>
    [Fact]
    public void A_check_that_could_not_reach_its_destination_is_no_result_and_a_real_failure_still_is()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var backup = new Backup { Id = "b", Enabled = true, CreatedUtc = now.AddDays(-27) };
        backup.Checks.Add(new BackupCheck { Kind = CheckKind.DataSample, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Monthly } });
        RunRecord Check(string summary, double hoursAgo, BackupRunStatus status) => new() { Id = Guid.NewGuid().ToString("N"), BackupId = "b", Kind = RunKind.Check,
            CheckKind = CheckKind.DataSample, StartedUtc = now.AddHours(-hoursAgo - 0.1), EndedUtc = now.AddHours(-hoursAgo), Status = status, Summary = summary };
        var passed = Check("Data check (1 GiB sample) passed in 10m 12s.", 26, BackupRunStatus.Success);
        var dns = Check("Data check (1 GiB sample) did not pass: couldn't fetch token: dial tcp: lookup oauth2.googleapis.com: no such host", 1, BackupRunStatus.Failed);
        Assert.True(BackupCheckHistory.Unreachable(dns));
        var entries = BackupCheckHistory.Entries(backup, [passed, dns]);
        Assert.Equal(BackupRunStatus.Success, Assert.Single(entries).Status);
        Assert.Equal("ok", BackupCheckHistory.State(backup, entries, now, firstBackupUtc: now.AddDays(-27)).Tone);
        // The negative case: damaged data is a failure.
        var damaged = Check("Data check (1 GiB sample) did not pass: pack 3f2a91c0 is damaged", 1, BackupRunStatus.Failed);
        Assert.False(BackupCheckHistory.Unreachable(damaged));
        Assert.Equal("fail", BackupCheckHistory.State(backup, BackupCheckHistory.Entries(backup, [passed, damaged]), now, firstBackupUtc: now.AddDays(-27)).Tone);
    }
    /// <summary>U413 (owner, 17 December 2026, Windows Server 2022): after
    /// a restore check of all files, compared with today's originals, failed,
    /// Retry ran the backup's own "Restore check (1% of files, at most
    /// 1 GiB)"; it passed, and Backup health still said failed. The check's
    /// own record (no depth of its own) was counted beside the restore's, taken
    /// for a sample, and Retry picked the sample check for it.</summary>
    [Fact]
    public void Retry_after_an_all_files_restore_check_runs_that_check_again()
    {
        var now = new DateTime(2026, 12, 17, 7, 0, 0, DateTimeKind.Utc);
        var backup = new Backup { Id = "b", Enabled = true, CreatedUtc = now.AddDays(-60) };
        backup.Checks.Add(new BackupCheck { Kind = CheckKind.DataSample });
        var monthly = new BackupCheck { Kind = CheckKind.TestRestore, SamplePercent = 1, MaximumBytes = BackupCheck.OneGiB };
        backup.Checks.Add(monthly);
        var allFiles = new TestRestoreOptions(Full: true, SamplePercent: 100, MaximumSampleBytes: 0, CompareOriginals: true);
        RunRecord Pair(DateTime start, BackupRunStatus status, TestRestoreOptions options, bool keptOptions, out RunRecord restore)
        {
            var depth = options.EveryFile ? CheckDepth.RestoreAllFiles : CheckDepth.RestoreSample;
            restore = new RunRecord { Id = "t" + start.Ticks, BackupId = "b", Kind = RunKind.TestRestore, StartedUtc = start.AddSeconds(2),
                EndedUtc = start.AddMinutes(60), Status = status, Summary = options.Label, RestoreOptions = keptOptions ? options : null,
                Checks = [new BackupCheckResult { Depth = depth, Status = status, EndedUtc = start.AddMinutes(60), Summary = options.Label }] };
            var check = new RunRecord { Id = "c" + start.Ticks, BackupId = "b", Kind = RunKind.Check, CheckKind = CheckKind.TestRestore,
                CheckId = "once", StartedUtc = start, EndedUtc = start.AddMinutes(61), Status = status, Summary = options.Label,
                RestoreOptions = keptOptions ? options : null };
            check.Cells.Add(new CellOutcome { DestinationName = "OneDrive", Status = status });
            return check;
        }

        // Records saved by 1.19.2 and earlier: no choices kept. The check's
        // own record no longer counts; the restore's says "all files".
        var oldCheck = Pair(now.AddHours(-5), BackupRunStatus.Failed, allFiles, keptOptions: false, out var oldRestore);
        var entries = BackupCheckHistory.Entries(backup, [oldCheck, oldRestore]);
        var failed = Assert.Single(entries);
        Assert.Equal(CheckDepth.RestoreAllFiles, failed.Depth);
        var state = BackupCheckHistory.State(backup, entries, now);
        Assert.Equal("fail", state.Tone);
        var retry = BackupCheckHistory.RetryFor(backup, state.Failed!);
        Assert.NotSame(monthly, retry);
        Assert.True(retry.RestoreOptions().EveryFile);
        Assert.Equal("Restore check (all files)", retry.Title);

        // Saved from now on: the same choices again, originals compared too.
        var newCheck = Pair(now.AddHours(-3), BackupRunStatus.Failed, allFiles, keptOptions: true, out var newRestore);
        state = BackupCheckHistory.State(backup, BackupCheckHistory.Entries(backup, [newCheck, newRestore]), now);
        retry = BackupCheckHistory.RetryFor(backup, state.Failed!);
        Assert.True(retry.RestoreOptions().EveryFile);
        Assert.True(retry.RestoreOptions().CompareOriginals);
        Assert.DoesNotContain(retry, backup.Checks);
        // The choices survive the trip through the background service's report.
        var trip = JsonSerializer.Deserialize<RunRecord>(JsonSerializer.Serialize(newCheck, ServiceJson.Strict), ServiceJson.Strict)!;
        Assert.Equal(allFiles, trip.RestoreOptions);
        Assert.Null(JsonSerializer.Deserialize<RunRecord>(JsonSerializer.Serialize(oldCheck, ServiceJson.Strict), ServiceJson.Strict)!.RestoreOptions);

        // The 1% check passing after it does not clear it; all files passing does.
        var sample = Pair(now.AddHours(-2), BackupRunStatus.Success, monthly.RestoreOptions(), keptOptions: true, out var sampleRestore);
        Assert.Equal("fail", BackupCheckHistory.State(backup, BackupCheckHistory.Entries(backup, [newCheck, newRestore, sample, sampleRestore]), now).Tone);
        var again = Pair(now.AddHours(-1), BackupRunStatus.Success, allFiles, keptOptions: true, out var againRestore);
        // (The data check, which never ran here, keeps the tile from "ok".)
        var cleared = BackupCheckHistory.State(backup, BackupCheckHistory.Entries(backup, [newCheck, newRestore, sample, sampleRestore, again, againRestore]), now);
        Assert.NotEqual("fail", cleared.Tone);
        Assert.Null(cleared.Failed);

        // A failed 1% check retries the backup's own 1% entry, not all files.
        var sampleFailed = Pair(now.AddHours(-1), BackupRunStatus.Failed, monthly.RestoreOptions(), keptOptions: true, out var sampleFailedRestore);
        state = BackupCheckHistory.State(backup, BackupCheckHistory.Entries(backup, [sampleFailed, sampleFailedRestore]), now);
        Assert.Same(monthly, BackupCheckHistory.RetryFor(backup, state.Failed!));

        // A check that failed before its restore could start still counts,
        // with the depth it was asked for.
        var early = new RunRecord { Id = "e", BackupId = "b", Kind = RunKind.Check, CheckKind = CheckKind.TestRestore, StartedUtc = now.AddHours(-1),
            EndedUtc = now.AddHours(-1).AddSeconds(5), Status = BackupRunStatus.Failed, Summary = "could not start", RestoreOptions = allFiles };
        early.Cells.Add(new CellOutcome { DestinationName = "OneDrive", Status = BackupRunStatus.Failed });
        Assert.Equal(CheckDepth.RestoreAllFiles, Assert.Single(BackupCheckHistory.Entries(backup, [early])).Depth);
    }

    /// <summary>U413: while a restore check runs as a check, Activity &amp;
    /// logs listed both "Restore check" and "Restore check (all files)".</summary>
    [Fact]
    public void A_running_restore_check_is_listed_once()
    {
        var start = new DateTime(2026, 12, 17, 7, 0, 0, DateTimeKind.Utc);
        var check = new RunRecord { Id = "c", BackupId = "b", Kind = RunKind.Check, CheckKind = CheckKind.TestRestore, StartedUtc = start, Status = BackupRunStatus.Running };
        var restore = new RunRecord { Id = "t", BackupId = "b", Kind = RunKind.TestRestore, StartedUtc = start.AddSeconds(3), Status = BackupRunStatus.Running };
        var earlier = new RunRecord { Id = "o", BackupId = "b", Kind = RunKind.TestRestore, StartedUtc = start.AddDays(-3), EndedUtc = start.AddDays(-3).AddHours(1), Status = BackupRunStatus.Success };
        var shown = Backspace.ViewModels.LogsViewModel.WithoutFoldedRestoreRecords([check, restore, earlier]);
        Assert.Equal(["c", "o"], shown.Select(r => r.Id));
        // A restore check you started from Restore, with no check around it, stays.
        Assert.Equal(2, Backspace.ViewModels.LogsViewModel.WithoutFoldedRestoreRecords([restore, earlier]).Count);
    }
}
