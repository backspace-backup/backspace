using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

[Collection(ScenarioCollection.Name)]
public sealed class E52_RestorePauseAndCancel(ITestOutputHelper output) : BackupE2EBase(output)
{
    protected override string ScenarioName => "E52-restore-pause-and-cancel";
    [AvaloniaFact] public Task Run_E52() => Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        using var deadline = TestHelpers.TestTime.Deadline(TimeSpan.FromMinutes(5));
        // U207 (owner go-ahead, 13 November 2026): it hung once for 30 minutes,
        // past this deadline. Past 2 minutes a watchdog thread, independent of
        // the test's own waits, records what was running and in which state,
        // then cancels the test instead of letting the full run hang.
        var step = "setup";
        var watchdogDone = new ManualResetEventSlim();
        var watchdog = new Thread(() =>
        {
            if (watchdogDone.Wait(Watchdog)) return;
            var report = new System.Text.StringBuilder();
            report.AppendLine($"E52 still running after {Watchdog.TotalMinutes} min, at step: {step}");
            foreach (var session in ServiceLocator.ActiveRestores.RunningSessions)
                report.AppendLine($"restore session {session.Id}: running={session.IsRunning} paused={session.IsPaused} cancelling={session.IsCancelling} control={session.Control?.State} files={session.RestoredCount}/{session.TotalFiles}");
            foreach (var process in System.Diagnostics.Process.GetProcessesByName("restic"))
                try { report.AppendLine($"restic pid {process.Id} started {process.StartTime:HH:mm:ss}"); } catch { }
            report.AppendLine($"maintenance readers={ServiceLocator.Maintenance.HasReaders} active={ServiceLocator.Maintenance.IsActive}");
            try { File.WriteAllText(Path.Combine(Path.GetDirectoryName(ctx.ScreenshotsDir)!, "hang-diagnostics.txt"), report.ToString()); } catch { }
            output.WriteLine(report.ToString());
            try { deadline.Cancel(); } catch { }
        }) { IsBackground = true, Name = "E52 watchdog" };
        watchdog.Start();
        using var stopWatchdog = new Disposable(() => watchdogDone.Set());
        var source = Path.Combine(ctx.SourcesDir, "documents"); Directory.CreateDirectory(source);
        var original = RandomNumberGenerator.GetBytes(2 * 1024 * 1024);
        File.WriteAllBytes(Path.Combine(source, "photo.bin"), original);
        var dest = new Destination { Name = "Disposable archive", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ctx.MakeLocalDestination("archive"), Encrypted = true,
            StoragePasswordRef = ServiceLocator.Secrets.PutNew("e52", Guid.NewGuid().ToString("N")) };
        var backup = new Backup { Name = "Pause and cancel", UseVss = false, VssDisabledAcknowledged = true,
            SourcePaths = { source }, Targets = { new() { DestinationId = dest.Id } }, PruneSchedule = new(), CheckSchedule = new() };
        ServiceLocator.Config.Update(c => { c.Backups.Add(backup); c.Destinations.Add(dest); });
        Assert.Equal(BackupRunStatus.Success, (await fixture.Engine.BackupPruneCheckAsync(backup, source, dest, "default", deadline.Token)).Status);
        var snapshot = (await fixture.Engine.ListSnapshotsAsync(backup, source, dest, "default", deadline.Token))[0];
        backup.BandwidthLimitKBps = 128;
        ServiceLocator.Config.Update(c => c.Backups.Single().BandwidthLimitKBps = 128);
        using var model = new MainWindowViewModel();
        var main = ctx.Driver.Show(new MainWindow { DataContext = model, Width = 1024, Height = 768 });
        try
        {
        var target = ctx.MakeRestoreTarget("recovered");
        File.WriteAllText(Path.Combine(target, "photo.bin"), "USER ORIGINAL");
        File.WriteAllText(Path.Combine(target, "unrelated.txt"), "UNRELATED");
        step = "restore started";
        var run = await StartWizard(target);
        await Until(() => Directory.GetDirectories(target, ".backspace-restore-*").Any());
        step = "pausing the restore";
        await Click("Pause");
        await Until(() => model.Restore.IsRestorePaused);
        Assert.True(ServiceLocator.ActiveRestores.HasRunning);
        Assert.True(ServiceLocator.Maintenance.HasReaders);
        Assert.Equal("USER ORIGINAL", File.ReadAllText(Path.Combine(target, "photo.bin")));
        var before = StagedHashes(target); await ctx.Driver.PumpAsync(350); Assert.Equal(before, StagedHashes(target));
        ctx.Snapshot(main, "ordinary-restore-paused", "The actual Pause button stopped the transfer. Resume and Cancel are separate, and the page explains that a file restore resumes while Backspace stays open.");

        // U154: the running restore names its real staging folder, and Open
        // folder opens exactly that folder.
        var stagingDir = Directory.GetDirectories(target, ".backspace-restore-*").Single();
        Assert.True(model.Restore.HasStagingFolder);
        Assert.Equal(Path.GetFullPath(stagingDir), Path.GetFullPath(model.Restore.StagingFolder!));
        var wizardSession = ServiceLocator.ActiveRestores.Sessions.Single(s => s.IsRunning && s.TargetPath == target);
        Assert.Equal(model.Restore.StagingFolder, wizardSession.StagingPath);
        var opened = new System.Collections.Generic.List<string>();
        FolderLauncher.LaunchOverride = opened.Add;
        try { await Click("Open folder"); } finally { FolderLauncher.LaunchOverride = null; }
        Assert.Equal(new[] { model.Restore.StagingFolder }, opened);
        ctx.Snapshot(main, "staging-folder-while-restoring", "U154: the paused, still-running restore says restored files arrive in a temporary folder until it finishes, names .backspace-restore-… inside the target, offers Open folder, and warns the folder is deleted on cancel.");
        var restoresNavButton = main.GetVisualDescendants().OfType<RadioButton>().Single(b => b.IsEffectivelyVisible &&
            b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Restores"));
        ClickControl(restoresNavButton); await ctx.Driver.PumpAsync(100);
        Assert.Same(model.ActiveRestores, model.CurrentPage);
        Assert.True(wizardSession.HasStagingFolder);
        ctx.Snapshot(main, "staging-folder-on-restores-card", "U154: the Restores page card for the same paused restore shows the temporary folder path with its own Open folder button.");
        model.SelectedNav = NavItem.Restore; await ctx.Driver.PumpAsync(100);
        // A new revision must not replace the snapshot selected before Pause.
        File.WriteAllBytes(Path.Combine(source, "photo.bin"), RandomNumberGenerator.GetBytes(original.Length));
        backup.BandwidthLimitKBps = 0;
        Assert.Equal(BackupRunStatus.Success, (await fixture.Engine.BackupPruneCheckAsync(backup, source, dest, "default", deadline.Token)).Status);
        backup.BandwidthLimitKBps = 128;
        await Click("Resume"); await run.WaitAsync(deadline.Token); await ctx.Driver.PumpAsync(100);
        Assert.Equal("Restore complete", model.Restore.SummaryHeading);
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(target, "photo.bin")));
        Assert.Equal("UNRELATED", File.ReadAllText(Path.Combine(target, "unrelated.txt")));
        Assert.Empty(Directory.GetDirectories(target, ".backspace-*"));
        Assert.False(model.Restore.HasStagingFolder);
        Assert.Null(model.Restore.StagingFolder);
        Assert.False(wizardSession.HasStagingFolder);
        Assert.Null(wizardSession.StagingPath);
        Assert.DoesNotContain(main.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, "Open folder"));
        ctx.Snapshot(main, "original-snapshot-restored", "Resume recovered exactly the original selected snapshot, even though a newer snapshot was created while paused.");

        var cancelTarget = ctx.MakeRestoreTarget("cancelled");
        File.WriteAllText(Path.Combine(cancelTarget, "photo.bin"), "KEEP THIS ORIGINAL");
        var cancelRun = await StartWizard(cancelTarget);
        await Until(() => Directory.GetDirectories(cancelTarget, ".backspace-restore-*").Any());
        step = "pausing the cancelled restore";
        await Click("Pause"); await Until(() => model.Restore.IsRestorePaused);
        await Click("Cancel"); await cancelRun.WaitAsync(deadline.Token); await ctx.Driver.PumpAsync(100);
        Assert.Equal("KEEP THIS ORIGINAL", File.ReadAllText(Path.Combine(cancelTarget, "photo.bin")));
        Assert.Empty(Directory.GetDirectories(cancelTarget, ".backspace-*"));
        Assert.Equal("Restore cancelled", model.Restore.SummaryHeading);
        Assert.False(model.Restore.HasStagingFolder);
        Assert.DoesNotContain(ServiceLocator.ActiveRestores.Sessions, s => s.HasStagingFolder);
        Assert.False(ServiceLocator.Maintenance.HasReaders);
        ctx.Snapshot(main, "cancelled-restores-no-files", "Cancel from Paused ended the restore, removed its staging folder, and kept the pre-existing original file.");

        var restoresNav = main.GetVisualDescendants().OfType<RadioButton>().Single(b => b.IsEffectivelyVisible &&
            b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Restores"));
        ClickControl(restoresNav); await ctx.Driver.PumpAsync(50);
        Assert.Same(model.ActiveRestores, model.CurrentPage);
        // U205: a test restore isn't listed in Restores; it is stopped from
        // its card (here, its session's own stop, which the card calls).
        var test = ServiceLocator.TestRestores.Start(ServiceLocator.Config.Current.Backups.Single(), new TestRestoreOptions(Full: true));
        step = "restore check running";
        await Until(() => test.IsRunning && test.TotalFiles > 0);
        Assert.DoesNotContain(model.ActiveRestores.Sessions, s => s.IsTestRestore);
        var journalDir = TestRestoreService.RootFolder;
        var journalPath = Directory.GetFiles(journalDir, "*.json").Single(p => Guid.TryParseExact(Path.GetFileNameWithoutExtension(p), "N", out _) &&
            JsonSerializer.Deserialize<TestRestoreJournal>(File.ReadAllText(p))!.BackupId == backup.Id);
        var pausedJournal = JsonSerializer.Deserialize<TestRestoreJournal>(File.ReadAllText(journalPath))!;
        Assert.Equal("running", pausedJournal.State);
        pausedJournal.State = "paused"; // As an earlier version saved a paused one.
        ctx.Snapshot(main, "test-restore-not-in-restores", "A test restore runs, and Restores lists only the earlier file restores (U205).");
        test.Cancel(); await test.Completion.WaitAsync(deadline.Token); await ctx.Driver.PumpAsync(100);
        Assert.Equal(RestoreTerminalStatus.Cancelled, test.Status);
        Assert.Equal("cancelled", JsonSerializer.Deserialize<TestRestoreJournal>(File.ReadAllText(journalPath))!.State);
        Assert.False(Directory.Exists(BackupVerifier.VerifyRoot) && Directory.GetDirectories(BackupVerifier.VerifyRoot).Length > 0);

        // Exercise startup recovery with the saved paused journal, after the
        // prior owner has fully stopped. This is a fresh service, not a forced
        // process crash; the separate process acceptance check covers that.
        pausedJournal.Id = Guid.NewGuid().ToString("N");
        var restartPath = Path.Combine(journalDir, pausedJournal.Id + ".json");
        TestRestoreContext.WriteAtomic(restartPath, pausedJournal);
        var recovery = new TestRestoreService(ServiceLocator.Config, ServiceLocator.Verifier);
        await recovery.ResumeInterruptedAsync(); await ctx.Driver.PumpAsync(200);
        // Pause is gone with the Restores entry (U205): a test restore an
        // earlier version saved as paused continues, and Stop ends it.
        var restoredPause = recovery.FindRunning(backup.Id)!;
        Assert.NotNull(restoredPause); Assert.False(restoredPause.IsPaused);
        Assert.DoesNotContain(model.ActiveRestores.Sessions, s => s.IsTestRestore);
        restoredPause.Cancel(); await restoredPause.Completion.WaitAsync(deadline.Token);
        Assert.Equal("cancelled", JsonSerializer.Deserialize<TestRestoreJournal>(File.ReadAllText(restartPath))!.State);
        Assert.False(ServiceLocator.ActiveRestores.HasRunning);
        ctx.Report.RecordNote("Adversarial checks", "Actual headless clicks paused/resumed/cancelled real restic transfers. A newer snapshot created while paused was not substituted. Cancellation preserved an existing original and removed staging. A fresh service loaded saved Paused state without downloading; this is not a simulated reboot or a real process crash. Publication rollback and concurrent user edits are also covered by focused filesystem tests.");
        }
        catch (Exception ex) { output.WriteLine(ex.ToString()); throw; }
        finally
        {
            ServiceLocator.ActiveRestores.CancelAll();
            var cleanupDeadline = DateTime.UtcNow.AddSeconds(30);
            while (ServiceLocator.ActiveRestores.HasRunning && DateTime.UtcNow < cleanupDeadline)
                await ctx.Driver.PumpAsync(50);
        }

        async Task<Task> StartWizard(string folder)
        {
            model.SelectedNav = NavItem.Restore;
            var vm = model.Restore; vm.RestartWizard();
            vm.SelectedBackup = backup; vm.SelectedSourcePath = source; vm.SelectedDestination = dest;
            vm.CurrentStep = RestoreViewModel.Step.PickRevision; vm.Revisions.Clear(); vm.Revisions.Add(snapshot); vm.SelectedRevision = snapshot;
            await vm.NextFromRevisionCommand.ExecuteAsync(null);
            await Until(() => vm.CurrentStep == RestoreViewModel.Step.PickFiles && vm.FileTree is { Rows.Count: > 0 });
            vm.SelectAllCommand.Execute(null);
            await vm.NextFromFilesCommand.ExecuteAsync(null); vm.TargetOriginalSource = false; vm.CustomTargetPath = folder;
            var operation = vm.NextFromTargetCommand.ExecuteAsync(null);
            await Until(() => vm.IsRunning && ServiceLocator.ActiveRestores.HasRunning);
            await ctx.Driver.PumpAsync(100); return operation;
        }
        async Task Until(Func<bool> ready)
        { while (!ready()) { deadline.Token.ThrowIfCancellationRequested(); await ctx.Driver.PumpAsync(50); } }
        // A button is clicked once it can be: Pause became clickable a moment
        // after the restore's staging folder appeared on GitHub's Windows machine.
        async Task Click(string label)
        {
            Button? button = null;
            await Until(() =>
            {
                main.UpdateLayout();
                button = main.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => b.IsEffectivelyVisible && Equals(b.Content, label));
                return button is { IsEnabled: true };
            });
            ClickControl(button!);
        }
        void ClickControl(Control button)
        {
            Assert.True(button.IsEnabled); button.BringIntoView(); ctx.Driver.Pump(); main.UpdateLayout();
            var position = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), main)!.Value;
            main.MouseDown(position, MouseButton.Left); main.MouseUp(position, MouseButton.Left); ctx.Driver.Pump();
        }
        static string[] StagedHashes(string folder) => Directory.GetDirectories(folder, ".backspace-restore-*")
            .SelectMany(d => Directory.GetFiles(d, "*", SearchOption.AllDirectories)).OrderBy(p => p)
            .Select(p => p + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))).ToArray();
    }

    /// <summary>2 minutes; BACKSPACE_E52_WATCHDOG_SECONDS shortens it to check the watchdog itself.</summary>
    internal static TimeSpan Watchdog = double.TryParse(Environment.GetEnvironmentVariable("BACKSPACE_E52_WATCHDOG_SECONDS"), out var s) ? TimeSpan.FromSeconds(s) : TimeSpan.FromMinutes(2);

    private sealed class Disposable(Action dispose) : IDisposable { public void Dispose() => dispose(); }
}
