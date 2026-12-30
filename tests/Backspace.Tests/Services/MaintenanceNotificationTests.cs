using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U422 (owner, 19 December 2026: "Does backspace send notifications
/// about failed checks or cleanups like for backups? Seems it should."): a
/// check or cleanup that fails tells you through the channels chosen under
/// Failures and warnings, through the real orchestrator; one that keeps
/// failing stays quiet for a while, and the first that passes again says so.</summary>
public sealed class MaintenanceNotificationTests
{
    [Fact]
    public async Task A_failed_check_tells_once_then_says_when_it_passes_again()
    {
        using var fixture = new Fixture();
        var check = fixture.AddCheck(CheckKind.Structure);
        fixture.Engine.Result = (_, _) => Failed("Pack 3f2a… is damaged: 2 blobs could not be read");

        var first = await fixture.Orchestrator.RunCheckAsync(fixture.Backup, check, CancellationToken.None);
        Assert.Equal(BackupRunStatus.Failed, first.Status);
        var told = Assert.Single(fixture.Told);
        Assert.Equal("Backspace: «Family photos» Structure check FAILED", told.Title);
        Assert.Equal(NotificationSeverity.Failure, told.Severity);
        Assert.Contains("2 blobs could not be read", told.Detail);
        Assert.Contains("Activity & logs", told.Detail);
        Assert.Equal(first.Id, told.RunId); // Clicking it opens this run.
        Assert.Equal(fixture.Backup.Id, told.BackupId);
        Assert.True(told.Toast); Assert.True(told.Sound); // The Failures and warnings row's defaults.
        Assert.True(fixture.Saved(first).Notified);

        // Failing again soon after: already told, so quiet.
        var again = await fixture.Orchestrator.RunCheckAsync(fixture.Backup, check, CancellationToken.None);
        Assert.Equal(BackupRunStatus.Failed, again.Status);
        Assert.Single(fixture.Told);
        Assert.False(fixture.Saved(again).Notified);

        // It passes: you hear that it is fixed, once.
        fixture.Engine.Result = (_, _) => new RunRecord { Status = BackupRunStatus.Success, Summary = "no errors were found" };
        var passed = await fixture.Orchestrator.RunCheckAsync(fixture.Backup, check, CancellationToken.None);
        Assert.Equal(BackupRunStatus.Success, passed.Status);
        Assert.Equal(2, fixture.Told.Count);
        Assert.Equal("Backspace: «Family photos» Structure check passes again", fixture.Told[1].Title);
        Assert.Equal(NotificationSeverity.Success, fixture.Told[1].Severity);

        // Passing again says nothing: only a change is news.
        await fixture.Orchestrator.RunCheckAsync(fixture.Backup, check, CancellationToken.None);
        Assert.Equal(2, fixture.Told.Count);
    }

    [Fact]
    public async Task A_failed_cleanup_tells_and_a_passing_one_does_not()
    {
        using var fixture = new Fixture();
        await fixture.Orchestrator.RunPruneAsync(fixture.Backup, CancellationToken.None);
        Assert.Empty(fixture.Told); // A cleanup that works was never news.

        fixture.Engine.Result = (_, _) => Failed("Fatal: unable to create lock in backend: repository is already locked by PID 4120");
        var failed = await fixture.Orchestrator.RunPruneAsync(fixture.Backup, CancellationToken.None);
        Assert.Equal(BackupRunStatus.Failed, failed.Status);
        var told = Assert.Single(fixture.Told);
        Assert.Equal("Backspace: «Family photos» cleanup FAILED", told.Title);
        Assert.Contains("already locked", told.Detail);
        Assert.Equal(failed.Id, told.RunId);

        fixture.Engine.Result = (_, _) => new RunRecord { Status = BackupRunStatus.Success, Summary = "removed 2 revisions" };
        await fixture.Orchestrator.RunPruneAsync(fixture.Backup, CancellationToken.None);
        Assert.Equal("Backspace: «Family photos» cleanup works again", fixture.Told[1].Title);
    }

    [Fact]
    public async Task A_check_that_only_waited_for_its_destination_says_nothing()
    {
        using var fixture = new Fixture();
        var check = fixture.AddCheck(CheckKind.DataSample);
        fixture.Engine.Result = (_, _) => new RunRecord { Status = BackupRunStatus.Skipped, Summary = "The drive is not connected." };
        var waited = await fixture.Orchestrator.RunCheckAsync(fixture.Backup, check, CancellationToken.None);
        Assert.Equal(BackupRunStatus.Skipped, waited.Status);
        Assert.Empty(fixture.Told);
    }

    [Fact]
    public async Task Turned_off_under_Failures_and_warnings_it_shows_nothing()
    {
        using var fixture = new Fixture();
        fixture.Config.Update(c => c.Notifications.OnFailure = new NotificationChannels { Toast = false, Sound = false, Email = false });
        var check = fixture.AddCheck(CheckKind.Structure);
        fixture.Engine.Result = (_, _) => Failed("damaged");
        await fixture.Orchestrator.RunCheckAsync(fixture.Backup, check, CancellationToken.None);
        Assert.Empty(fixture.Told);
    }

    [Fact]
    public async Task Each_check_entry_tells_for_itself()
    {
        using var fixture = new Fixture();
        var structure = fixture.AddCheck(CheckKind.Structure);
        var sample = fixture.AddCheck(CheckKind.DataSample);
        fixture.Engine.Result = (_, _) => Failed("damaged");
        await fixture.Orchestrator.RunCheckAsync(fixture.Backup, structure, CancellationToken.None);
        await fixture.Orchestrator.RunCheckAsync(fixture.Backup, sample, CancellationToken.None);
        Assert.Equal(2, fixture.Told.Count);
        Assert.Contains("Structure check FAILED", fixture.Told[0].Title);
        Assert.Contains("Data check (1 GiB sample) FAILED", fixture.Told[1].Title);
    }

    // ---- the decision alone, on a made-up history ----

    private static readonly DateTime Now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);

    private static RunRecord Run(BackupRunStatus status, double hoursAgo, bool notified = false, string checkId = "c1", RunKind kind = RunKind.Check,
        bool stoppedByYou = false)
        => new()
        {
            Kind = kind, CheckId = kind == RunKind.Check ? checkId : null, Status = status, Notified = notified, StoppedByYou = stoppedByYou,
            StartedUtc = Now.AddHours(-hoursAgo).AddMinutes(-5), EndedUtc = Now.AddHours(-hoursAgo),
        };

    [Fact]
    public void A_check_that_keeps_failing_tells_again_after_the_quiet_while()
    {
        var history = new List<RunRecord> { Run(BackupRunStatus.Failed, 21, notified: true), Run(BackupRunStatus.Failed, 10) };
        Assert.True(BackupOrchestrator.ShouldTellMaintenance(Run(BackupRunStatus.Failed, 0), history, Now));
        // Within it: quiet.
        history[0] = Run(BackupRunStatus.Failed, 19, notified: true);
        Assert.False(BackupOrchestrator.ShouldTellMaintenance(Run(BackupRunStatus.Failed, 0), history, Now));
        // A daily check fails each day: told each day, even when today's run ended earlier than yesterday's.
        Assert.True(BackupOrchestrator.ShouldTellMaintenance(Run(BackupRunStatus.Failed, 0),
            [Run(BackupRunStatus.Failed, 23.5, notified: true)], Now));
    }

    [Fact]
    public void Runs_without_a_result_neither_tell_nor_break_a_failing_streak()
    {
        // Stopped by you, then waiting: still the same failure, already told.
        var history = new List<RunRecord>
        {
            Run(BackupRunStatus.Failed, 3, notified: true),
            Run(BackupRunStatus.Skipped, 2),
            Run(BackupRunStatus.Warning, 1, stoppedByYou: true),
        };
        Assert.False(BackupOrchestrator.ShouldTellMaintenance(Run(BackupRunStatus.Failed, 0), history, Now));
        Assert.False(BackupOrchestrator.ShouldTellMaintenance(Run(BackupRunStatus.Skipped, 0), history, Now));
        Assert.False(BackupOrchestrator.ShouldTellMaintenance(Run(BackupRunStatus.Warning, 0, stoppedByYou: true), history, Now));
        // The first real pass after it says so.
        Assert.True(BackupOrchestrator.ShouldTellMaintenance(Run(BackupRunStatus.Success, 0), history, Now));
    }

    [Fact]
    public void A_pass_after_a_failure_nobody_was_told_about_stays_quiet()
    {
        // Records from before 1.21.5 have no Notified: their failure was never told.
        Assert.False(BackupOrchestrator.ShouldTellMaintenance(Run(BackupRunStatus.Success, 0), [Run(BackupRunStatus.Failed, 1)], Now));
        // And the first check ever that passes is no news.
        Assert.False(BackupOrchestrator.ShouldTellMaintenance(Run(BackupRunStatus.Success, 0), [], Now));
        // Its first failure is.
        Assert.True(BackupOrchestrator.ShouldTellMaintenance(Run(BackupRunStatus.Failed, 0), [], Now));
    }

    [Fact]
    public void Another_check_or_a_cleanup_has_its_own_streak()
    {
        var history = new List<RunRecord> { Run(BackupRunStatus.Failed, 1, notified: true, checkId: "other") };
        Assert.True(BackupOrchestrator.ShouldTellMaintenance(Run(BackupRunStatus.Failed, 0), history, Now));
        Assert.True(BackupOrchestrator.ShouldTellMaintenance(Run(BackupRunStatus.Failed, 0, kind: RunKind.Prune), history, Now));
        // A backup is never decided here: it has its own notifications.
        Assert.False(BackupOrchestrator.ShouldTellMaintenance(Run(BackupRunStatus.Failed, 0, kind: RunKind.Backup), [], Now));
    }

    [Fact]
    public void A_warning_that_is_only_a_waiting_destination_is_no_failure()
    {
        var waitedOnOne = new RunRecord { Kind = RunKind.Check, Status = BackupRunStatus.Warning, Cells =
        [
            new CellOutcome { Status = BackupRunStatus.Success },
            new CellOutcome { Status = BackupRunStatus.Skipped },
        ] };
        Assert.False(BackupOrchestrator.MaintenanceNeedsYou(waitedOnOne));
        waitedOnOne.Cells[0].Status = BackupRunStatus.Warning;
        Assert.True(BackupOrchestrator.MaintenanceNeedsYou(waitedOnOne));
    }

    /// <summary>U463: the disk failed and the cloud waited; the cloud's own
    /// check then passes. The disk is still damaged.</summary>
    [Fact]
    public void It_passes_again_only_once_every_destination_that_failed_passed()
    {
        static RunRecord At(double hoursAgo, bool notified, params (string To, BackupRunStatus Status)[] cells)
        {
            var status = cells.Any(c => c.Status == BackupRunStatus.Failed) ? BackupRunStatus.Failed
                : cells.All(c => c.Status == BackupRunStatus.Success) ? BackupRunStatus.Success : BackupRunStatus.Warning;
            var run = Run(status, hoursAgo, notified);
            run.Cells = cells.Select(c => new CellOutcome { DestinationName = c.To, StorageName = "default", Status = c.Status }).ToList();
            return run;
        }
        const BackupRunStatus ok = BackupRunStatus.Success, bad = BackupRunStatus.Failed, waits = BackupRunStatus.Skipped;
        bool Tells(RunRecord run, params RunRecord[] before) => BackupOrchestrator.ShouldTellMaintenance(run, before, Now, ["disk/default", "cloud/default"]);

        Assert.False(Tells(At(0, false, ("cloud", ok)), At(5, true, ("disk", bad), ("cloud", waits))));
        Assert.False(Tells(At(0, false, ("disk", ok), ("cloud", waits)), At(5, true, ("cloud", bad))));
        // A pass elsewhere doesn't make the next failure there a new one.
        Assert.False(Tells(At(0, false, ("disk", bad)), At(5, true, ("disk", bad)), At(3, false, ("cloud", ok))));
        // The disk passes: told, also after the cloud did, and once.
        Assert.True(Tells(At(0, false, ("disk", ok)), At(5, true, ("disk", bad), ("cloud", waits)), At(3, false, ("cloud", ok))));
        Assert.True(Tells(At(0, false, ("disk", ok), ("cloud", ok)), At(5, true, ("disk", bad), ("cloud", bad))));
        Assert.False(Tells(At(0, false, ("disk", ok)), At(5, true, ("disk", bad)), At(3, true, ("disk", ok))));
        // The one that failed was taken out of the backup: nothing left to wait for.
        Assert.True(Tells(At(0, false, ("cloud", ok)), At(5, true, ("old", bad))));
    }

    /// <summary>U463: a cleanup that waited for its drive runs right after the
    /// next backup there. It failed there without a word, and Stop did nothing.</summary>
    [Fact]
    public async Task A_cleanup_run_after_its_backup_tells_when_it_fails_and_stops_when_asked()
    {
        using var fixture = new Fixture();
        fixture.Config.Update(c => { var b = c.Backups.Single(x => x.Id == fixture.Backup.Id); b.PruneSchedule = new BackupSchedule(); b.UseVss = false; b.VssDisabledAcknowledged = true; });
        Backup Now() => fixture.Config.Current.Backups.Single(b => b.Id == fixture.Backup.Id);
        void Missed()
        {
            var at = DateTime.UtcNow;
            fixture.Logs.AppendRun(new RunRecord { BackupId = fixture.Backup.Id, BackupName = "Family photos", Kind = RunKind.Prune, Status = BackupRunStatus.Skipped, StartedUtc = at, EndedUtc = at,
                Cells = [new() { DestinationName = "Photo drive", StorageName = "default", Status = BackupRunStatus.Skipped, DestinationUnavailable = true }] });
        }
        RunRecord Last() => fixture.Logs.LoadHistoryByBackupId(fixture.Backup.Id).Where(r => r.Kind == RunKind.Prune).MaxBy(r => r.StartedUtc)!;

        Missed();
        fixture.Engine.Result = (_, _) => Failed("Fatal: repository is already locked by PID 4120");
        Assert.Equal(BackupRunStatus.Success, (await fixture.Orchestrator.RunBackupAsync(Now(), CancellationToken.None)).Status);
        Assert.Equal(BackupRunStatus.Failed, Last().Status);
        Assert.Equal("Backspace: «Family photos» cleanup FAILED", Assert.Single(fixture.Told, t => t.Title.Contains("cleanup")).Title);

        // Stop, while it runs after the backup and on its own.
        foreach (var afterBackup in new[] { true, false })
        {
            Missed();
            using var running = new ManualResetEventSlim();
            fixture.Engine.Result = (_, stop) =>
            {
                running.Set();
                stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(20));
                stop.ThrowIfCancellationRequested();
                return new RunRecord { Status = BackupRunStatus.Success, Summary = "not stopped" };
            };
            var work = Task.Run(() => afterBackup ? fixture.Orchestrator.RunBackupAsync(Now(), CancellationToken.None) : fixture.Orchestrator.RunPruneAsync(Now(), CancellationToken.None));
            Assert.True(await Task.Run(() => running.Wait(TimeSpan.FromSeconds(20))));
            fixture.Orchestrator.CancelRun(fixture.Backup.Id, RunRecord.StoppedByYouReason);
            var ended = await work;
            Assert.Equal(afterBackup ? BackupRunStatus.Success : BackupRunStatus.Skipped, ended.Status);
            Assert.True(Last().StoppedByYou);
            Assert.False(Last().Notified);
        }
    }

    /// <summary>U463: Stop ends every check and cleanup that follows a backup,
    /// not the one running alone; what is left runs after the next backup.</summary>
    [Fact]
    public async Task Stop_ends_all_that_follows_a_backup()
    {
        using var fixture = new Fixture();
        fixture.Config.Update(c =>
        {
            var b = c.Backups.Single(x => x.Id == fixture.Backup.Id);
            (b.PruneSchedule, b.UseVss, b.VssDisabledAcknowledged) = (new BackupSchedule(), false, true);
            b.Checks = [new() { Kind = CheckKind.Structure }, new() { Kind = CheckKind.DataSample }];
        });
        Backup Now() => fixture.Config.Current.Backups.Single(b => b.Id == fixture.Backup.Id);
        var at = DateTime.UtcNow;
        fixture.Logs.AppendRun(new RunRecord { BackupId = fixture.Backup.Id, BackupName = "Family photos", Kind = RunKind.Prune, Status = BackupRunStatus.Skipped, StartedUtc = at, EndedUtc = at,
            Cells = [new() { DestinationName = "Photo drive", StorageName = "default", Status = BackupRunStatus.Skipped, DestinationUnavailable = true }] });
        fixture.Engine.Result = (_, stop) =>
        {
            fixture.Orchestrator.CancelRun(fixture.Backup.Id, RunRecord.StoppedByYouReason);
            stop.ThrowIfCancellationRequested();
            return new RunRecord { Status = BackupRunStatus.Success };
        };
        Assert.Equal(BackupRunStatus.Success, (await fixture.Orchestrator.RunBackupAsync(Now(), CancellationToken.None)).Status);
        Assert.Equal(1, fixture.Engine.Calls);
        await fixture.Orchestrator.RunCheckAsync(Now(), CancellationToken.None);
        Assert.Equal(2, fixture.Engine.Calls);
        // The next backup: both checks and the cleanup.
        fixture.Engine.Result = (_, _) => new RunRecord { Status = BackupRunStatus.Success };
        await fixture.Orchestrator.RunBackupAsync(Now(), CancellationToken.None);
        Assert.Equal(5, fixture.Engine.Calls);
    }

    [Fact]
    public async Task Healthchecks_is_not_told_a_check_passed_while_another_still_fails()
    {
        using var fixture = new Fixture();
        var structure = fixture.AddCheck(CheckKind.Structure);
        var sample = fixture.AddCheck(CheckKind.DataSample);
        var pings = new ConcurrentQueue<string>();
        using var server = new System.Net.HttpListener();
        var port = FreePort();
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        var serving = Task.Run(async () =>
        {
            try { while (true) { var c = await server.GetContextAsync(); pings.Enqueue(c.Request.Url!.AbsolutePath); c.Response.Close(); } }
            catch (Exception ex) when (ex is System.Net.HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
        });
        fixture.Config.Update(c => c.Backups.Single(b => b.Id == fixture.Backup.Id).HealthcheckChecksPingUrl = $"http://127.0.0.1:{port}/checks");
        RunRecord Result(BackupRunStatus status, CheckDepth depth) => new() { Status = status, Summary = status.ToString(), StartedUtc = DateTime.UtcNow, EndedUtc = DateTime.UtcNow,
            Checks = [new() { Depth = depth, Status = status, EndedUtc = DateTime.UtcNow, DestinationName = "Photo drive", TargetKey = fixture.Backup.Targets[0].DestinationId + "/default" }] };

        fixture.Engine.Result = (_, _) => Result(BackupRunStatus.Failed, CheckDepth.SavedDataSample);
        await fixture.Orchestrator.RunCheckAsync(fixture.Backup, sample, CancellationToken.None);
        fixture.Engine.Result = (_, _) => Result(BackupRunStatus.Success, CheckDepth.RepositoryStructure);
        await fixture.Orchestrator.RunCheckAsync(fixture.Backup, structure, CancellationToken.None);
        Assert.Equal(["/checks/fail"], pings);
        fixture.Engine.Result = (_, _) => Result(BackupRunStatus.Success, CheckDepth.SavedDataSample);
        await fixture.Orchestrator.RunCheckAsync(fixture.Backup, sample, CancellationToken.None);
        Assert.Equal(["/checks/fail", "/checks"], pings);
        server.Stop();
        await serving;
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try { return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    [Fact]
    public void Its_email_says_which_check_or_cleanup()
    {
        var backup = new Backup { Name = "Family photos", SourcePaths = { @"C:\Photos" } };
        var check = new BackupCheck { Kind = CheckKind.DataSample };
        backup.Checks.Add(check);
        Assert.Contains("Task:     Data check (1 GiB sample)", BackupOrchestrator.BuildEmailBody(backup,
            new RunRecord { Kind = RunKind.Check, CheckId = check.Id, Status = BackupRunStatus.Failed }));
        Assert.Contains("Task:     Cleanup", BackupOrchestrator.BuildEmailBody(backup, new RunRecord { Kind = RunKind.Prune }));
        Assert.DoesNotContain("Task:", BackupOrchestrator.BuildEmailBody(backup, new RunRecord { Kind = RunKind.Backup }));
    }

    private static RunRecord Failed(string error) => new()
    {
        Status = BackupRunStatus.Failed, Summary = "The check found a problem", Errors = { error },
        StartedUtc = DateTime.UtcNow.AddSeconds(-2), EndedUtc = DateTime.UtcNow,
    };

    private sealed class Fixture : IDisposable
    {
        private readonly TempWorkspace _workspace = new();
        public BackupOrchestrator Orchestrator { get; }
        public ConfigStore Config { get; }
        public Backup Backup { get; }
        public LogStore Logs { get; } = new();
        public MaintenanceOutcomeTests.OutcomeEngine Engine { get; }
        private readonly ConcurrentQueue<BackgroundNotification> _told = new();
        public List<BackgroundNotification> Told => [.. _told];

        public Fixture()
        {
            var config = Config = new ConfigStore(); config.Load();
            var secrets = new SecretsStore();
            var destination = new Destination { Name = "Photo drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = _workspace.Sub("repository") };
            // Checks and cleanups wait for a first backup (U257).
            Backup = new Backup { Name = "Family photos", AbortOnMeteredNetwork = false, LastSuccessUtc = DateTime.UtcNow.AddDays(-1) };
            Backup.SourcePaths.Add(_workspace.Sub("photos"));
            Backup.Targets.Add(new() { DestinationId = destination.Id });
            config.Update(c =>
            {
                c.Backups.Add(Backup); c.Destinations.Add(destination);
                c.Notifications.OnFailure = new NotificationChannels { Toast = true, Sound = true, Email = false };
            });
            var engine = DispatchProxy.Create<IBackupEngine, MaintenanceOutcomeTests.OutcomeEngine>();
            Engine = (MaintenanceOutcomeTests.OutcomeEngine)(object)engine;
            // As the background service delivers: saved for the window to show.
            var notify = new NotificationService(config) { DurableDelivery = n => { _told.Enqueue(n); return Task.CompletedTask; } };
            Orchestrator = new BackupOrchestrator(config, secrets, engine, Logs,
                new HealthcheckService(config, secrets), new MailService(config, secrets), notify, new BackupProgressService());
        }

        public BackupCheck AddCheck(CheckKind kind)
        {
            var check = new BackupCheck { Kind = kind, Schedule = new BackupSchedule() };
            Backup.Checks.Add(check);
            Config.Update(c => c.Backups.Single(b => b.Id == Backup.Id).Checks.Add(check));
            return check;
        }

        public RunRecord Saved(RunRecord run) => Logs.LoadHistoryByBackupId(Backup.Id).Single(r => r.Id == run.Id);

        public void Dispose() => _workspace.Dispose();
    }
}
