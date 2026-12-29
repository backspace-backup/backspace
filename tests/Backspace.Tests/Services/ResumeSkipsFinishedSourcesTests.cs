using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U314 (owner, 5 December 2026): "skip finished sources on resume
/// ... If the backup had not been interrupted those changed files wouldn't
/// have been re-backed up either." A run cut short after C:\ finished goes on
/// with D:\ alone; the run after that backs up both again.</summary>
public sealed class ResumeSkipsFinishedSourcesTests
{
    [Fact]
    public async Task A_run_cut_short_goes_on_with_the_sources_it_had_not_finished()
    {
        using var workspace = new TempWorkspace();
        var config = new ConfigStore(); config.Load();
        var secrets = new SecretsStore(); var logs = new LogStore();
        var destination = new Destination { Name = "Resume repository", Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub("repository") };
        var c = workspace.Sub("c"); var d = workspace.Sub("d");
        var backup = new Backup { Name = "Two drives", AbortOnMeteredNetwork = false, UseVss = false, VssDisabledAcknowledged = true,
            SourcePaths = { c, d }, Targets = { new() { DestinationId = destination.Id } } };
        config.Update(cfg => { cfg.Backups.Add(backup); cfg.Destinations.Add(destination);
            cfg.Notifications.OnSuccess = new(); cfg.Notifications.OnSkipped = new(); cfg.Notifications.OnFailure = new(); });
        var engine = DispatchProxy.Create<IBackupEngine, SourceEngine>();
        var sources = (SourceEngine)(object)engine;
        using var http = new HttpClient();
        var orchestrator = new BackupOrchestrator(config, secrets, engine, logs, new HealthcheckService(config, secrets, http),
            new MailService(config, secrets), new NotificationService(config), new BackupProgressService());

        // 1. C:\ is backed up, then the run is cut short before D:\.
        using (var cut = new CancellationTokenSource())
        {
            sources.After = _ => cut.Cancel();
            await orchestrator.RunBackupAsync(config.Current.Backups.Single(), cut.Token);
        }
        Assert.Equal(new[] { c }, sources.Called);
        Assert.NotNull(BackupOrchestrator.ContinuedPass(config.Current.Backups.Single(), DateTime.UtcNow));

        // 2. The next run goes on with D:\ only; C:\ counts as backed up.
        sources.Called.Clear(); sources.After = null;
        var resumed = await orchestrator.RunBackupAsync(config.Current.Backups.Single(), CancellationToken.None);
        Assert.Equal(new[] { d }, sources.Called);
        Assert.Equal(BackupRunStatus.Success, resumed.Status);
        var skipped = resumed.Cells.Single(x => x.SourcePath == c);
        Assert.Equal(BackupRunStatus.Success, skipped.Status);
        Assert.StartsWith("Already backed up at ", skipped.Summary);
        Assert.Equal(2, resumed.Cells.Count);
        // Every source counts from when it was backed up, not from this run's start (U463).
        Assert.True(skipped.BackedUpUtc < resumed.StartedUtc);
        Assert.Null(resumed.Cells.Single(x => x.SourcePath == d).BackedUpUtc);
        Assert.All(resumed.Cells, x => Assert.False(string.IsNullOrEmpty(x.DestinationId)));
        Assert.Equal(skipped.BackedUpUtc, BackupTiming.LastComplete(config.Current.Backups.Single(), [resumed]));
        // The pass is complete: nothing is continued any more.
        Assert.Null(BackupOrchestrator.ContinuedPass(config.Current.Backups.Single(), DateTime.UtcNow));

        // 3. The run after that backs up both again.
        sources.Called.Clear();
        await orchestrator.RunBackupAsync(config.Current.Backups.Single(), CancellationToken.None);
        Assert.Equal(new[] { c, d }, sources.Called);

        // 4. A drive unplugged while it was read, then a run cut short: plugged
        // in again, it is read, not "already backed up" (U463).
        using (var cut = new CancellationTokenSource())
        {
            sources.Called.Clear();
            (sources.Away, sources.After) = (c, s => { if (s == d) cut.Cancel(); });
            await orchestrator.RunBackupAsync(config.Current.Backups.Single(), cut.Token);
        }
        sources.Called.Clear(); (sources.Away, sources.After) = (null, null);
        await orchestrator.RunBackupAsync(config.Current.Backups.Single(), CancellationToken.None);
        Assert.Equal(c, sources.Called[0]);

        // 5. The destination now in another folder, which holds nothing of what
        // the run cut short backed up: both are read again (U463).
        async Task CutAfterC()
        {
            using var cut = new CancellationTokenSource();
            sources.Called.Clear(); sources.After = _ => cut.Cancel();
            await orchestrator.RunBackupAsync(config.Current.Backups.Single(), cut.Token);
            Assert.Equal(new[] { c }, sources.Called);
            sources.Called.Clear(); sources.After = null;
        }
        await CutAfterC();
        config.Update(cfg => cfg.Destinations.Single(x => x.Id == destination.Id).PathOrSubpath = workspace.Sub("bigger disk"));
        await orchestrator.RunBackupAsync(config.Current.Backups.Single(), CancellationToken.None);
        Assert.Equal(new[] { c, d }, sources.Called);

        // 6. Its storage erased, or a new backup accepted on a replaced drive.
        await CutAfterC();
        MaintenanceRecords.ForgetPass(backup.Id);
        await orchestrator.RunBackupAsync(config.Current.Backups.Single(), CancellationToken.None);
        Assert.Equal(new[] { c, d }, sources.Called);
    }

    [Fact]
    public async Task A_run_cut_short_is_not_continued_past_the_next_scheduled_time()
    {
        using var workspace = new TempWorkspace();
        var backup = new Backup { Name = "Daily at 8 PM", Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = TimeSpan.FromHours(20) } };
        var started = DateTime.UtcNow;
        MaintenanceRecords.PassStarted(backup.Id, started);
        MaintenanceRecords.PassCellDone(backup.Id, "c|x/default", started.AddMinutes(30));
        var next = SchedulePlanner.NextAfter(backup.Schedule, started.AddMinutes(30))!.Value;
        Assert.NotNull(BackupOrchestrator.ContinuedPass(backup, next.AddMinutes(-1)));
        Assert.Null(BackupOrchestrator.ContinuedPass(backup, next.AddMinutes(1))); // the scheduled run backs up everything
        // Automatic backups off: a day after it stopped.
        backup.Enabled = false;
        Assert.NotNull(BackupOrchestrator.ContinuedPass(backup, started.AddHours(24)));
        Assert.Null(BackupOrchestrator.ContinuedPass(backup, started.AddHours(25)));
        // A completed pass is never continued.
        MaintenanceRecords.PassCompleted(backup.Id, started.AddHours(1));
        Assert.Null(BackupOrchestrator.ContinuedPass(backup, started.AddMinutes(61)));
        await Task.CompletedTask;
    }

    /// <summary>U315 (owner, 5 December 2026): a first backup knows neither
    /// source's size (nothing measured, nothing estimated in this process, as
    /// in the background service). The sizes are counted while it runs, so the
    /// card shows the whole backup's line, not the running source's.</summary>
    [Fact]
    public async Task A_first_backup_counts_its_sources_for_the_whole_backup_s_line()
    {
        using var workspace = new TempWorkspace();
        var config = new ConfigStore(); config.Load();
        var secrets = new SecretsStore(); var logs = new LogStore();
        var destination = new Destination { Name = "Sizes repository", Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub("repository") };
        var c = workspace.Sub("first"); var d = workspace.Sub("second");
        System.IO.File.WriteAllBytes(System.IO.Path.Combine(c, "a.bin"), new byte[3000]);
        System.IO.File.WriteAllBytes(System.IO.Path.Combine(d, "b.bin"), new byte[9000]);
        var backup = new Backup { Name = "First backup", AbortOnMeteredNetwork = false, UseVss = false, VssDisabledAcknowledged = true,
            SourcePaths = { c, d }, Targets = { new() { DestinationId = destination.Id } } };
        config.Update(cfg => { cfg.Backups.Add(backup); cfg.Destinations.Add(destination);
            cfg.Notifications.OnSuccess = new(); cfg.Notifications.OnSkipped = new(); cfg.Notifications.OnFailure = new(); });
        var engine = DispatchProxy.Create<IBackupEngine, SourceEngine>();
        var progress = new BackupProgressService();
        string? whole = null;
        ((SourceEngine)(object)engine).After = source =>
        {
            if (source != c) return;
            // While the first source runs, the line of the whole appears.
            for (var i = 0; i < 200 && string.IsNullOrEmpty(whole = progress.Snapshot(backup.Id)?.Whole); i++) Thread.Sleep(50);
        };
        using var http = new HttpClient();
        var orchestrator = new BackupOrchestrator(config, secrets, engine, logs, new HealthcheckService(config, secrets, http),
            new MailService(config, secrets), new NotificationService(config), progress);
        await orchestrator.RunBackupAsync(config.Current.Backups.Single(), CancellationToken.None);
        Assert.False(string.IsNullOrEmpty(whole), "no line for the whole backup");
        Assert.Contains(" KB", whole); // both sources counted: 3,000 and 9,000 bytes
    }

    public class SourceEngine : DispatchProxy
    {
        private readonly InMemoryBackupEngine _other = new();
        public List<string> Called { get; } = new();
        public Action<string>? After { get; set; }
        public string? Away { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != nameof(IBackupEngine.BackupPruneCheckAsync)) return method.Invoke(_other, args);
            var source = (string)args![1]!;
            Called.Add(source);
            After?.Invoke(source);
            if (Away == source) return Task.FromResult(new RunRecord { Status = BackupRunStatus.Warning, Summary = "It was away", SourceAway = true });
            return Task.FromResult(new RunRecord { Status = BackupRunStatus.Success, Summary = "Backed up " + source });
        }
    }
}
