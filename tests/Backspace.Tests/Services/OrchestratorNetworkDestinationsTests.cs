using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U226 (owner, 12 November 2026): "the local destination should at
/// least be processed while waiting". On a metered connection, or without a
/// network, a backup's local destinations run and its network destinations
/// wait, each named so that the schedule runs them once the network allows.
/// A backup with only local destinations never watches the connection.</summary>
public sealed class OrchestratorNetworkDestinationsTests
{
    private static (BackupOrchestrator Orchestrator, ConfigStore Config, InMemoryBackupEngine Engine, int[] Watchdogs) Setup(
        TempWorkspace workspace, Backup backup, params Destination[] destinations)
    {
        var config = new ConfigStore(); config.Load();
        var secrets = new SecretsStore();
        File.WriteAllText(Path.Combine(backup.SourcePaths[0], "fixture.txt"), "network destinations proof");
        config.Update(c =>
        {
            c.Backups.Add(backup); foreach (var d in destinations) c.Destinations.Add(d);
            c.Notifications.OnSuccess = new(); c.Notifications.OnSkipped = new(); c.Notifications.OnFailure = new();
        });
        var engine = new InMemoryBackupEngine();
        var watchdogs = new int[1];
        var orchestrator = new BackupOrchestrator(config, secrets, engine, new LogStore(),
            new HealthcheckService(config, secrets), new MailService(config, secrets), new NotificationService(config), new BackupProgressService())
        {
            MeteredWatchdogFactory = () =>
            {
                Interlocked.Increment(ref watchdogs[0]);
                return new MeteredNetworkWatchdog((_, token) => Task.Delay(Timeout.Infinite, token));
            },
        };
        return (orchestrator, config, engine, watchdogs);
    }

    [Theory]
    [InlineData(true, false, "unmetered", "Waits for an unmetered connection")]
    [InlineData(false, true, "connection", "Waits for a network connection")]
    public async Task On_a_metered_connection_or_offline_the_local_destination_runs_and_the_cloud_waits(bool metered, bool offline, string waitingFor, string summary)
    {
        using var workspace = new TempWorkspace();
        var drive = new Destination { Name = "Drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub("drive") };
        // Reached by a UNC path, so it needs the network as a share or a cloud
        // would, without an account to sign in to.
        var cloud = new Destination { Name = "Cloud", Kind = DestinationKind.LocalFolder, PathOrSubpath = @"\\?\" + workspace.Sub("cloud") };
        var backup = new Backup { Name = "Mixed", UseVss = false, VssDisabledAcknowledged = true, SourcePaths = { workspace.Sub("source") },
            Targets = { new() { DestinationId = drive.Id }, new() { DestinationId = cloud.Id } } };
        var (orchestrator, _, engine, _) = Setup(workspace, backup, drive, cloud);
        orchestrator.MeteredOverride = () => metered;
        orchestrator.NetworkAvailableOverride = () => !offline;

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var record = await orchestrator.RunBackupAsync(backup, deadline.Token);

        var local = Assert.Single(record.Cells, c => c.DestinationName == "Drive");
        Assert.Equal(BackupRunStatus.Success, local.Status);
        Assert.Null(local.WaitingFor);
        var waiting = Assert.Single(record.Cells, c => c.DestinationName == "Cloud");
        Assert.Equal(BackupRunStatus.Skipped, waiting.Status);
        Assert.Equal(waitingFor, waiting.WaitingFor);
        Assert.Equal(cloud.Id, waiting.DestinationId);
        Assert.Equal(summary, waiting.Summary);
        // The local part was really backed up; the cloud was never touched.
        Assert.NotEmpty(engine.Calls);
        // Not a full success: the cloud part is still to do. The summary says
        // which and why, not "1 warning", and alerts stay as quiet as for a
        // skipped run (audit, 12 November 2026).
        Assert.Equal(BackupRunStatus.Warning, record.Status);
        Assert.Contains("Cloud " + summary.ToLowerInvariant(), record.Summary);
        Assert.DoesNotContain("warning", record.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.True(BackupOrchestrator.OnlyNetworkWaits(record));
    }

    /// <summary>U438: in the background service a NAS that was off, or that
    /// refused the saved password, failed the whole run, leaving the disk or
    /// cloud beside it without a backup, a check or a cleanup. Off, its part
    /// waits; refused, its part alone fails, saying what to enter.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_share_the_service_cannot_use_never_keeps_the_other_destinations_from_their_copy(bool off)
    {
        PlatformTest.WindowsOnly("the Windows service signs in to shares itself");
        using var workspace = new TempWorkspace();
        var drive = new Destination { Name = "Drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub("drive") };
        var nas = new Destination { Name = "NAS", Kind = DestinationKind.NetworkShare, PathOrSubpath = @"\\u438.invalid\backups\pc" };
        var backup = new Backup { Name = "Mixed", UseVss = false, VssDisabledAcknowledged = true, SourcePaths = { workspace.Sub("source") },
            // The NAS first: it used to be all that mattered.
            Targets = { new() { DestinationId = nas.Id }, new() { DestinationId = drive.Id } } };
        var (orchestrator, _, engine, _) = Setup(workspace, backup, drive, nas);
        orchestrator.MeteredOverride = () => false;
        orchestrator.NetworkAvailableOverride = () => true;
        const string message = "The network share «NAS» can't be used now.";
        BackupOrchestrator.ShareProblem = d => d.Id == nas.Id ? (message, off) : null;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60) * TestTime.Slowness);
            var record = await orchestrator.RunBackupAsync(backup, deadline.Token);
            Assert.Equal(BackupRunStatus.Success, Assert.Single(record.Cells, c => c.DestinationName == "Drive").Status);
            var share = Assert.Single(record.Cells, c => c.DestinationName == "NAS");
            Assert.Equal(off ? BackupRunStatus.Skipped : BackupRunStatus.Failed, share.Status);
            Assert.Equal(off ? "reachable" : null, share.WaitingFor);
            Assert.Equal(message, share.LastError);
            Assert.Equal(!off, record.Errors.Any(e => e.Contains(message, StringComparison.Ordinal)));

            // Asked for by the owner: they don't wait for a first run without a failure.
            BackupOrchestrator.ChecksStartedByOwner.Value = true;
            foreach (var maintenance in new[] { false, true })
            {
                record = maintenance ? await orchestrator.RunPruneAsync(backup, deadline.Token) : await orchestrator.RunCheckAsync(backup, deadline.Token);
                Assert.Equal(BackupRunStatus.Success, Assert.Single(record.Cells, c => c.DestinationName == "Drive").Status);
                share = Assert.Single(record.Cells, c => c.DestinationName == "NAS");
                Assert.Equal(off ? BackupRunStatus.Skipped : BackupRunStatus.Failed, share.Status);
                Assert.Equal(off, share.DestinationUnavailable);
                if (!off || maintenance) Assert.Contains(message, share.Summary);
            }
            // The engine was never sent to the share.
            Assert.DoesNotContain(engine.Calls, c => c.ToString()!.Contains("u438.invalid", StringComparison.Ordinal));
        }
        finally { BackupOrchestrator.ShareProblem = null; BackupOrchestrator.ChecksStartedByOwner.Value = false; }
    }

    /// <summary>U226 (owner: "manual runs should never be stopped if user has
    /// specifically confirmed at the start he wanted to bypass the conditions"):
    /// "Run now anyway" backs up the cloud on a metered connection, with no
    /// watch on the connection; the same run without it leaves the cloud waiting.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Run_now_anyway_backs_up_the_cloud_on_a_metered_connection_and_nothing_stops_it(bool waived)
    {
        using var workspace = new TempWorkspace();
        var drive = new Destination { Name = "Drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub("drive") };
        var cloud = new Destination { Name = "Cloud", Kind = DestinationKind.LocalFolder, PathOrSubpath = @"\\?\" + workspace.Sub("cloud") };
        var backup = new Backup { Name = "Mixed " + Guid.NewGuid().ToString("N")[..8], UseVss = false, VssDisabledAcknowledged = true, SourcePaths = { workspace.Sub("source") },
            WaitForUnmeteredNetwork = true, AbortOnMeteredNetwork = true,
            Targets = { new() { DestinationId = drive.Id }, new() { DestinationId = cloud.Id } } };
        var (orchestrator, _, _, watchdogs) = Setup(workspace, backup, drive, cloud);
        orchestrator.MeteredOverride = () => true;
        orchestrator.NetworkAvailableOverride = () => true;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        BackupOrchestrator.ConditionsWaived.Value = new(false, waived);
        RunRecord record;
        try { record = await orchestrator.RunBackupAsync(backup, deadline.Token); }
        finally { BackupOrchestrator.ConditionsWaived.Value = default; }
        var cloudCell = Assert.Single(record.Cells, c => c.DestinationName == "Cloud");
        Assert.True(cloudCell.Status != BackupRunStatus.Failed, cloudCell.Summary + " | " + cloudCell.LastError);
        Assert.Equal(waived ? BackupRunStatus.Success : BackupRunStatus.Skipped, cloudCell.Status);
        Assert.Equal(waived ? null : "unmetered", cloudCell.WaitingFor);
        Assert.Equal(waived ? BackupRunStatus.Success : BackupRunStatus.Warning, record.Status);
        if (waived) Assert.Equal(0, watchdogs[0]);
        // The run says why it used the metered connection, in its record and
        // in each part's log; a run without it says nothing (U226).
        // The orchestrator's own log of each part (the engine keeps its own too).
        var partLogs = Directory.GetFiles(AppPaths.LogDirForBackup(backup), "*.log").Select(File.ReadAllText)
            .Where(l => l.StartsWith(ConsoleLogParser.HeaderMarker, StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(partLogs);
        if (waived)
        {
            Assert.Equal(new[] { WaivedConditions.MeteredNote }, record.Notes);
            Assert.All(partLogs, log => Assert.Contains("[backspace] " + WaivedConditions.MeteredNote, log));
        }
        else
        {
            Assert.Null(record.Notes);
            Assert.All(partLogs, log => Assert.DoesNotContain("at your request", log));
        }
    }

    /// <summary>U226: what the background service's worker receives.</summary>
    [Theory]
    [InlineData(false, false, "")]
    [InlineData(true, false, "battery")]
    [InlineData(false, true, "metered")]
    [InlineData(true, true, "battery,metered")]
    public void Waived_conditions_reach_the_worker_as_written(bool battery, bool metered, string encoded)
    {
        var waived = new WaivedConditions(battery, metered);
        Assert.Equal(encoded, waived.Encode());
        Assert.Equal(waived, WaivedConditions.Decode(encoded));
        // The former "1" (metered only) and anything unknown waive nothing.
        Assert.Equal(default, WaivedConditions.Decode("1"));
        Assert.Equal(default, WaivedConditions.Decode(null));
    }

    [Fact]
    public async Task Offline_a_check_checks_the_local_destination_and_the_cloud_waits_for_the_next_backup_there()
    {
        using var workspace = new TempWorkspace();
        var drive = new Destination { Name = "Drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub("drive") };
        var cloud = new Destination { Name = "Cloud", Kind = DestinationKind.LocalFolder, PathOrSubpath = @"\\?\" + workspace.Sub("cloud") };
        var backup = new Backup { Name = "Mixed", UseVss = false, VssDisabledAcknowledged = true, SourcePaths = { workspace.Sub("source") },
            Targets = { new() { DestinationId = drive.Id }, new() { DestinationId = cloud.Id } } };
        var (orchestrator, _, _, _) = Setup(workspace, backup, drive, cloud);
        orchestrator.MeteredOverride = () => false;
        orchestrator.NetworkAvailableOverride = () => true;
        await orchestrator.RunBackupAsync(backup, CancellationToken.None);
        orchestrator.NetworkAvailableOverride = () => false;
        var record = await orchestrator.RunCheckAsync(backup, new BackupCheck { Kind = CheckKind.Structure }, CancellationToken.None);
        Assert.Equal(BackupRunStatus.Success, Assert.Single(record.Cells, c => c.DestinationName == "Drive").Status);
        var waiting = Assert.Single(record.Cells, c => c.DestinationName == "Cloud");
        Assert.Equal(BackupRunStatus.Skipped, waiting.Status);
        Assert.True(waiting.DestinationUnavailable);
        Assert.StartsWith("Waits for a network connection", waiting.Summary);
    }

    [Fact]
    public async Task On_an_unmetered_connection_both_run()
    {
        using var workspace = new TempWorkspace();
        var drive = new Destination { Name = "Drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub("drive") };
        // Reached by a UNC path, so it needs the network as a share or a cloud
        // would, without an account to sign in to.
        var cloud = new Destination { Name = "Cloud", Kind = DestinationKind.LocalFolder, PathOrSubpath = @"\\?\" + workspace.Sub("cloud") };
        var backup = new Backup { Name = "Mixed", UseVss = false, VssDisabledAcknowledged = true, SourcePaths = { workspace.Sub("source") },
            Targets = { new() { DestinationId = drive.Id }, new() { DestinationId = cloud.Id } } };
        var (orchestrator, _, _, _) = Setup(workspace, backup, drive, cloud);
        orchestrator.MeteredOverride = () => false;
        orchestrator.NetworkAvailableOverride = () => true;
        var record = await orchestrator.RunBackupAsync(backup, CancellationToken.None);
        Assert.All(record.Cells, c => { Assert.True(c.Status == BackupRunStatus.Success, c.DestinationName + ": " + c.Status + " " + c.Summary + " | " + c.LastError); Assert.Null(c.WaitingFor); });
        Assert.Equal(BackupRunStatus.Success, record.Status);
    }

    [Fact]
    public async Task A_backup_to_local_folders_only_runs_on_a_metered_connection_and_never_watches_it()
    {
        using var workspace = new TempWorkspace();
        var drive = new Destination { Name = "Drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub("drive") };
        var backup = new Backup { Name = "Local", UseVss = false, VssDisabledAcknowledged = true, AbortOnMeteredNetwork = true, WaitForUnmeteredNetwork = true,
            SourcePaths = { workspace.Sub("source") }, Targets = { new() { DestinationId = drive.Id } } };
        var (orchestrator, _, _, watchdogs) = Setup(workspace, backup, drive);
        orchestrator.MeteredOverride = () => true;
        orchestrator.NetworkAvailableOverride = () => false;
        var record = await orchestrator.RunBackupAsync(backup, CancellationToken.None);
        Assert.Equal(BackupRunStatus.Success, record.Status);
        Assert.Equal(0, watchdogs[0]);
    }

    [Fact]
    public void The_waiting_destinations_are_reported_by_their_keys()
    {
        var record = new RunRecord { Kind = RunKind.Backup, Cells =
        {
            new CellOutcome { DestinationName = "Drive", Status = BackupRunStatus.Success },
            new CellOutcome { DestinationName = "Cloud", DestinationId = "c1", StorageName = "Default", Status = BackupRunStatus.Skipped, WaitingFor = "unmetered" },
        } };
        // Outside a schedule run nothing listens; the key is what the schedule keeps.
        ScheduledRuns.ReportWaiting(record);
        Assert.Equal("c1/default", Backup.TargetKey("c1", "Default"));
        var copy = ScheduledRuns.ForTargets(new Backup { Targets = { new() { DestinationId = "d1" }, new() { DestinationId = "c1", StorageName = "Default" } } }, ["c1/default"]);
        Assert.Equal("c1", Assert.Single(copy.Targets).DestinationId);
    }
}
