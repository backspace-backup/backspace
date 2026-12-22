using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
public sealed class E49_TestRestoreProgress : BackupE2EBase
{
    public E49_TestRestoreProgress(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E49-test-restore-progress";
    [AvaloniaFact] public Task Run_E49() => Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        var source = Path.Combine(ctx.SourcesDir, "Family files");
        var random = new Random(49013); var bytes = new byte[64 * 1024];
        for (var i = 0; i < 300; i++)
        {
            var path = Path.Combine(source, "folder-" + i % 10, $"file-{i:000}.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!); random.NextBytes(bytes); File.WriteAllBytes(path, bytes);
        }
        var destination = new Destination { Name = "Local test archive", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ctx.MakeLocalDestination("repo"), Encrypted = true,
            StoragePasswordRef = ServiceLocator.Secrets.PutNew("e49", Guid.NewGuid().ToString("N")) };
        var backup = new Backup { Name = "Family files", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            PruneSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(destination); c.Backups.Add(backup); });
        using var vm = new MainWindowViewModel();
        var main = ctx.Driver.Show(new MainWindow { DataContext = vm, Width = 1024, Height = 768 });
        var backupsView = main.GetVisualDescendants().OfType<BackupsView>().Single();
        // Small packs (4 MiB, restic's least): a sample spans several, so its
        // progress moves in steps everywhere. With two 16 MiB packs downloaded
        // side by side, it could jump from nothing to all (seen on Linux).
        var packSize = Environment.GetEnvironmentVariable("RESTIC_PACK_SIZE");
        Environment.SetEnvironmentVariable("RESTIC_PACK_SIZE", "4");
        try { Assert.Equal(BackupRunStatus.Success, (await RunBackupViaUiAsync(ctx, backup, backupsView, default)).Status); }
        finally { Environment.SetEnvironmentVariable("RESTIC_PACK_SIZE", packSize); }
        // 19 MB in 4 MiB packs: at least four. Two would mean the pack size
        // never reached restic, and the sample's progress could jump (U331).
        var packs = Directory.GetFiles(Path.Combine(destination.PathOrSubpath, "data"), "*", SearchOption.AllDirectories);
        Assert.True(packs.Length >= 4, $"{packs.Length} packs: " + string.Join(", ", packs.Select(f => new FileInfo(f).Length.ToString("N0"))));
        await ctx.Driver.PumpAsync(200);
        // A backup without check entries (U179) says so on its card.
        var label = main.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "No checks set up");
        Assert.True(label.Bounds.Width >= label.TextLayout.WidthIncludingTrailingWhitespace - 1);
        Assert.True(label.Bounds.Height >= label.TextLayout.Height - 1);
        ctx.Snapshot(main, "readable-status-at-1024", "No checks set up is fully visible at a 1024 × 768 window size; the text can wrap instead of being cropped.");
        // The backup's own limit slows the test restores' reads (restic's
        // --limit-download), so their progress can be seen.
        ServiceLocator.Config.Update(c => c.Backups.Single(b => b.Id == backup.Id).BandwidthLimitKBps = 1024);
        using var deadline = TestHelpers.TestTime.Deadline(TimeSpan.FromMinutes(4));

        async Task<ActiveRestoreSession> Start(bool full)
        {
            vm.SelectedNav = NavItem.Backups; await ctx.Driver.PumpAsync(200);
            var button = main.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible &&
                b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Verify"));
            Click(main, button);
            // U213: Verify's window, a test restore once.
            Assert.True(ctx.Driver.WaitFor(() => main.OwnedWindows.OfType<VerifyWindow>().Any(w => w.IsVisible)), "The Verify window must open.");
            var dialog = main.OwnedWindows.OfType<VerifyWindow>().Single(w => w.IsVisible);
            foreach (var c in ((VerifyViewModel)dialog.DataContext!).Own.Concat(((VerifyViewModel)dialog.DataContext!).Other)) c.IsSelected = c.Title == "Restore check";
            ctx.Driver.Pump();
            dialog.GetVisualDescendants().OfType<NumericUpDown>().Single(b => b.Name == "Percentage").Value = 25;
            if (full) Click(dialog, dialog.GetVisualDescendants().OfType<RadioButton>().Single(b => b.Name == "FullChoice"));
            else ctx.Snapshot(dialog, "choose-sample-or-every-file", "The Verify window with a test restore once: it defaults to a sample, explains percentage and download budget, and offers every-file recovery.");
            Click(dialog, dialog.FindControl<Button>("RunButton")!);
            await vm.Backups.TestRestoreCommand.ExecutionTask!;
            // U203, U205: it runs as a check, on the card, not in Restores.
            ActiveRestoreSession? session = null;
            while ((session = ServiceLocator.ActiveRestores.RunningTestFor(backup.Id)) is null) { await Task.Delay(50, deadline.Token); ctx.Driver.Pump(); }
            Assert.DoesNotContain(ServiceLocator.ActiveRestores.Sessions, s => s.IsTestRestore);
            return session;
        }
        // The Verify run around it ends once its record is saved.
        async Task Settled()
        {
            var card = vm.Backups.Cards.Single(c => c.Id == backup.Id);
            while (card.IsRunning || card.IsVerifying) { await Task.Delay(50, deadline.Token); ctx.Driver.Pump(); }
        }
        var downloadingShown = false;
        async Task Intermediate(ActiveRestoreSession session)
        {
            // What was seen, and when: on GitHub's Windows machines this check
            // failed twice in three runs with nothing in between (U331).
            var seen = new System.Collections.Generic.List<string>();
            void Note()
            {
                var now = $"{session.BytesRestored:N0}/{session.TotalBytes:N0}";
                if (seen.Count == 0 || !seen[^1].EndsWith(" " + now, StringComparison.Ordinal))
                    seen.Add($"{(DateTime.UtcNow - session.StartedUtc).TotalSeconds:0.0}s {now}");
            }
            // Planned (total known) and still running. Restic downloads whole parts
            // of the backup before writing any file, so the bytes can stay at 0 for
            // most of the check (U357): that shows as downloading, not 0%.
            while (session.IsRunning && (session.TotalBytes == 0 || session.BytesRestored >= session.TotalBytes))
            { Note(); await Task.Delay(10, deadline.Token); ctx.Driver.Pump(); }
            Note();
            if (!session.IsRunning)
            {
                // What restic itself reported, from the check's log (U331).
                await Settled();
                var record = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Where(r => r.Kind == RunKind.Check).MaxBy(r => r.StartedUtc);
                var lines = record?.LogPath is { } log && File.Exists(log)
                    ? File.ReadAllLines(log).Where(l => l.Contains("[progress]", StringComparison.Ordinal) || l.Contains("restore", StringComparison.OrdinalIgnoreCase)).Take(40)
                    : ["(no log)"];
                seen.Add("\nthe check's log:\n" + string.Join("\n", lines));
            }
            Assert.True(session.IsRunning, $"Ended after {(DateTime.UtcNow - session.StartedUtc).TotalSeconds:0.0} s, {session.BytesRestored:N0} of {session.TotalBytes:N0} bytes seen: "
                + (session.ErrorMessage ?? session.Detail) + "; progress seen: " + string.Join(", ", seen));
            if (session.BytesRestored == 0 && session.DownloadTotal > 0)
            {
                // Backspace's restic says what it has downloaded (patch 0006, U357):
                // a real bar and the amounts, on the card too.
                Assert.False(session.IsProgressIndeterminate);
                var card = vm.Backups.Cards.Single(c => c.Id == backup.Id);
                ctx.Driver.WaitFor(() => card.RunningActivityStep.StartsWith("Downloading the files to check · ") || session.BytesRestored > 0 || !session.IsRunning, 400);
                if (session.BytesRestored == 0 && session.IsRunning && session.BytesDownloaded < session.DownloadTotal)
                {
                    Assert.StartsWith("Downloading the files to check · ", card.RunningActivityStep);
                    Assert.Contains(" of ", card.RunningActivityStep);
                    Assert.True(card.RunningActivityPercent >= 0, "The bar shows how much has arrived, not a moving bar.");
                    if (!downloadingShown) ctx.Snapshot(main, "check-downloading", "Before restic has written anything, the card says Downloading the files to check · how much of how much has arrived, with a real bar (U357).");
                    downloadingShown = true;
                }
            }
            else if (session.BytesRestored == 0)
            {
                Assert.True(session.IsDownloadingFirstData && session.IsProgressIndeterminate);
                // The card follows the session on its next update.
                var card = vm.Backups.Cards.Single(c => c.Id == backup.Id);
                var downloading = "Downloading the files to check…";
                // Once everything has arrived and before restic writes the first file,
                // the card rightly says it prepares the files: on a fast machine that
                // comes within the card's one-second update (U331, GitHub Windows).
                // The card follows the session as it changes, not that update: it shows
                // the session's step well within half a second (U331).
                ctx.Driver.WaitFor(() => card.RunningActivityStep == downloading || session.BytesRestored > 0 || !session.IsRunning || !session.IsDownloading, 400);
                if (session.BytesRestored == 0 && session.IsRunning && session.IsDownloading)
                {
                    Assert.Equal(downloading, card.RunningActivityStep);
                    Assert.Equal(-1, card.RunningActivityPercent);
                    if (!downloadingShown) ctx.Snapshot(main, "check-downloading", "Before restic has written anything, the card says Downloading the files to check… with a moving bar, not 0% (U357).");
                    downloadingShown = true;
                }
            }
            else Assert.InRange(session.PercentComplete, 0.00001, 0.99999);
        }
        TestRestoreJournal Latest() => Directory.GetFiles(TestRestoreService.RootFolder, "*.json")
            .Where(p => Guid.TryParseExact(Path.GetFileNameWithoutExtension(p), "N", out _)).Select(p => TestRestoreJournal.Load(p))
            .Where(j => j.BackupId == backup.Id).OrderByDescending(j => j.StartedUtc).First();

        var first = await Start(false);
        // Every step of the first check's progress, kept in the output (U331).
        var steps = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var sampler = Task.Run(async () =>
        {
            long last = -1;
            while (first.IsRunning)
            {
                if (first.BytesRestored != last) { last = first.BytesRestored; steps.Enqueue($"{(DateTime.UtcNow - first.StartedUtc).TotalSeconds:0.0}s {last:N0}/{first.TotalBytes:N0}"); }
                await Task.Delay(20);
            }
        });
        await Intermediate(first);
        Assert.Equal(NavItem.Backups, vm.SelectedNav);
        var firstCard = vm.Backups.Cards.Single(c => c.Id == backup.Id);
        Assert.True(firstCard.ShowsCheckProgress);
        Assert.True(main.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "StopButton").IsEffectivelyVisible);
        ctx.Snapshot(main, "real-sample-progress", "The test restore runs on the card: under Backup health with its bar and step below the sources, and Stop. Restores doesn't list it.");
        await first.Completion.WaitAsync(deadline.Token); await Settled(); await ctx.Driver.PumpAsync(150);
        await sampler;
        Output.WriteLine("The first check's progress: " + string.Join(", ", steps));
        Assert.True(first.Status == RestoreTerminalStatus.Success, $"{first.Status}: {string.Join(" | ", Latest().Cells.Single().Results.Where(r => r.Status != FileVerifyStatus.Recovered).Take(3).Select(r => r.Path + ": " + r.Detail))}");
        var firstJournal = Latest();
        Assert.Equal(75, firstJournal.Cells.Single().Results.Count);
        Assert.All(firstJournal.Cells.Single().Results, r => Assert.Equal(FileVerifyStatus.Recovered, r.Status));
        Assert.True(ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id).LastVerifyWasSample);
        ctx.Snapshot(main, "sample-result-with-scope", "75 of 300 files were recovered and validated by restic; comparison with today's originals was not requested. The result explicitly says this was a sample.");

        // U425: the history lives in this computer's working folder, and a file
        // no longer in the latest revision is forgotten at the next check.
        var historyPath = Path.Combine(TestRestoreService.RootFolder, "history-" + TestRestoreContext.Hash(backup.Id) + ".json");
        var history = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(historyPath))!;
        Assert.Equal(75, history.Count);
        history["no-longer-backed-up"] = DateTime.UtcNow.AddDays(-3);
        File.WriteAllText(historyPath, JsonSerializer.Serialize(history));
        Assert.DoesNotContain("\"Files\"", File.ReadAllText(Directory.GetFiles(TestRestoreService.RootFolder, firstJournal.Id + ".json").Single()));

        var second = await Start(false);
        await second.Completion.WaitAsync(deadline.Token); await Settled(); await ctx.Driver.PumpAsync(150);
        Assert.True(second.Status == RestoreTerminalStatus.Success, $"{second.Status}: {second.ErrorMessage ?? second.Detail}");
        var secondJournal = Latest();
        history = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(historyPath))!;
        Assert.DoesNotContain("no-longer-backed-up", history.Keys);
        Assert.Equal(150, history.Count);
        Assert.Empty(firstJournal.Cells.Single().Files.Select(f => f.Path).Intersect(secondJournal.Cells.Single().Files.Select(f => f.Path)));
        Assert.All(secondJournal.Cells.Single().Results, r => Assert.Equal(FileVerifyStatus.Recovered, r.Status));
        ctx.Report.RecordNote("Rotating samples", "Two real 25% checks recovered 75 files each. The second sample contained none of the files checked by the first. Restic validated the recovered data; neither check compared it with today's originals.");

        var completedVerification = ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id).LastVerifyUtc;
        var cancel = await Start(true);
        await Intermediate(cancel);
        // Stopped with the card's Stop (U205).
        var stop = main.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "StopButton" && b.IsEffectivelyVisible);
        var atStop = $"{(DateTime.UtcNow - cancel.StartedUtc).TotalSeconds:0.0} s in, {cancel.BytesRestored:N0} of {cancel.TotalBytes:N0} bytes, running {cancel.IsRunning}";
        var stopAt = stop.TranslatePoint(new Point(stop.Bounds.Width / 2, stop.Bounds.Height / 2), main)!.Value;
        var hit = main.InputHitTest(stopAt) as Avalonia.Visual;
        atStop += $", the click lands on {hit?.GetType().Name} {(hit as Control)?.Name} (in the Stop button: {hit is not null && (ReferenceEquals(hit, stop) || hit.GetVisualAncestors().Contains(stop))})";
        Click(main, stop);
        await cancel.Completion.WaitAsync(deadline.Token); await Settled(); await ctx.Driver.PumpAsync(150);
        Assert.True(cancel.Status == RestoreTerminalStatus.Cancelled, $"{cancel.Status} after Stop at {atStop}; then {cancel.Detail} | {cancel.ErrorMessage}");
        Assert.Equal("cancelled", Latest().State);
        Assert.False(ServiceLocator.ActiveRestores.HasRunning);
        var afterCancel = ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id);
        Assert.True(afterCancel.LastVerifyPass);
        Assert.Equal(completedVerification, afterCancel.LastVerifyUtc);
        // Stopped by you: not a result, not a warning (U242); earlier proof remains saved.
        Assert.Equal("ok", vm.Backups.HealthClass);
        ctx.Snapshot(main, "stopped-test-is-not-success", "The card's Stop button stopped a live full test restore. The card says it was stopped by you, not Done, with the last completed check under it; the saved record prevents automatic resumption.");
        vm.SelectedNav = NavItem.Backups;
        vm.Backups.Refresh(); ctx.Driver.Pump(); main.UpdateLayout();
        Assert.Equal("ok", vm.Backups.HealthClass);
        var stoppedCard = vm.Backups.Cards.Single(c => c.Id == backup.Id);
        Assert.StartsWith("Restore check stopped by you · ", stoppedCard.VerifyLabel);
        Assert.Equal("ok", stoppedCard.VerifyClass);
        Assert.Equal("stopped", stoppedCard.VerifyIconClass);
        Assert.StartsWith("Restore check", stoppedCard.CheckCompletedLabel);
        Assert.Contains("passed", stoppedCard.CheckCompletedLabel);
        ctx.Snapshot(main, "cancelled-check-warning-survives-refresh", "After returning to Backups and refreshing the cards, the card still says the restore check was stopped by you, with the stop sign, the tile still green, and the last completed check under it with its check mark (U242).");
        var restart = new TestRestoreService(ServiceLocator.Config, ServiceLocator.Verifier);
        await restart.ResumeInterruptedAsync(); ctx.Driver.Pump();
        Assert.False(restart.IsRunning(backup.Id));
        Assert.False(ServiceLocator.ActiveRestores.HasRunning);
        Assert.Equal(300, Directory.GetFiles(source, "*", SearchOption.AllDirectories).Length);
        ctx.Report.RecordNote("Negative cases", "A stopped run is not restarted by the same recovery entry point used at app startup. The original 300 files remain present. Real process-crash recovery is recorded separately; this scenario does not simulate a crash.");

        void Click(Window window, Control control)
        {
            control.BringIntoView(); ctx.Driver.Pump(); window.UpdateLayout();
            Screenshots.ScreenshotDiffTests.SettleInitialTransitions(window);
            var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); ctx.Driver.Pump();
        }
    }
}
