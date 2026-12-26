using System;
using System.IO;
using System.Linq;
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
public sealed class E42_StreamingRestoreProgress : BackupE2EBase
{
    public E42_StreamingRestoreProgress(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E42-streaming-restore-progress";
    [AvaloniaFact] public async Task Run_E42() => await Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        var source = Path.Combine(ctx.SourcesDir, "source [2026]");
        var selected = new[] { "left/picked[1].bin", "right/picked[2].bin" };
        var allFiles = selected.Concat(new[] { "left/pickedX1Y.bin", "right/unselected.bin" }).ToArray();
        var random = new Random(42026);
        var bytes = new byte[16 * 1024 * 1024];
        foreach (var file in allFiles)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(source, file))!);
            random.NextBytes(bytes);
            File.WriteAllBytes(Path.Combine(source, file), bytes);
        }
        var dest = new Destination { Name = "Disposable local repository", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ctx.MakeLocalDestination("repo"), Encrypted = true,
            StoragePasswordRef = ServiceLocator.Secrets.PutNew("e42", Guid.NewGuid().ToString("N")) };
        var backup = new Backup { Name = "Selected files · live progress", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            PruneSchedule = new BackupSchedule(), CheckSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = dest.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(dest); c.Backups.Add(backup); });
        var view = new BackupsView { DataContext = new BackupsViewModel() };
        ctx.Driver.Show(new Window { Width = 1100, Height = 760, Content = view });
        // restic downloads a whole pack, then writes its blobs: progress moves
        // a pack at a time. Small packs (4 MiB, restic's least) make the
        // restore's progress move in steps; with 16 MiB packs downloaded side
        // by side under the limit, it could jump from nothing to all
        // (GitHub's Windows machine, 7 December 2026).
        var packSize = Environment.GetEnvironmentVariable("RESTIC_PACK_SIZE");
        Environment.SetEnvironmentVariable("RESTIC_PACK_SIZE", "4");
        try { Assert.Equal(BackupRunStatus.Success, (await RunBackupViaUiAsync(ctx, backup, view, default)).Status); }
        finally { Environment.SetEnvironmentVariable("RESTIC_PACK_SIZE", packSize); }
        var revision = (await ServiceLocator.Revisions.ListRevisionsAsync(backup, source, dest, "default", default))[0].Number;
        backup.BandwidthLimitKBps = 1024; // The production per-backup limit, not a synthetic progress source.
        var main = ctx.Driver.Show(new MainWindow { DataContext = new MainWindowViewModel { SelectedNav = NavItem.ActiveRestores } });
        using var deadline = TestHelpers.TestTime.Deadline(TimeSpan.FromMinutes(4));

        // What restic reported, per restore, as Backspace parsed it: a failure
        // says whether restic was silent or Backspace did not show its report.
        var reported = new System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentQueue<string>>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var held = new HoldWatch();
        string? percentageSeen = null;
        RestoreRequest Request(string target) => new() { Backup = backup, SourcePath = source, Destination = dest,
            StorageName = "default", Revision = revision, Files = selected, IncludePatterns = selected, TargetPath = target,
            ProgressObserver = p =>
            {
                var lines = reported.GetOrAdd(target, _ => new());
                var line = $"{p.BytesRestored:N0}/{p.TotalBytes:N0} downloaded {p.BytesDownloaded:N0}/{p.DownloadTotal:N0}";
                if (lines.IsEmpty || !lines.Last().EndsWith(" " + line, StringComparison.Ordinal))
                    lines.Enqueue($"{clock.Elapsed.TotalSeconds:0.0}s {line}");
            } };
        var target = ctx.MakeRestoreTarget("selected-files");
        File.WriteAllText(Path.Combine(target, "existing.txt"), "Keep the original");
        // On a failed assertion the restores still running are cancelled and
        // awaited, so no later test (the main-window screenshot) sees them.
        var started = new System.Collections.Generic.List<Task<RestoreOutcome>>();
        Task<RestoreOutcome> Start(string output)
        {
            var task = ServiceLocator.Restore.RunAsync(Request(output), deadline.Token);
            started.Add(task);
            return task;
        }
        try
        {
        var run = Start(target);
        var live = await WaitForProgress(run, target);
        var liveAt = clock.Elapsed.TotalSeconds;
        var states = new System.Collections.Generic.HashSet<string>();
        var restoreIcon = main.GetVisualDescendants().OfType<PathIcon>()
            .Single(icon => icon.Classes.Contains("active-restore-icon"));
        var offsets = new System.Collections.Generic.List<double>();
        // Up to 20 seconds of frames (the restore lasts about 32 at 1 MiB/s):
        // GitHub's busy Windows machines can take seconds to start the animation.
        // Until the restore ends: one run there needed more than 20 seconds.
        var animationDeadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < animationDeadline && !run.IsCompleted && (offsets.Count < 40 || offsets.Max() - offsets.Min() <= 1))
        {
            // Slept here, not awaited: a waited-for delay needs a free worker
            // thread, and GitHub's loaded Windows machine gave this loop two
            // frames in 20 seconds (26 December 2026). Pump runs what is due.
            deadline.Token.ThrowIfCancellationRequested();
            Thread.Sleep(25);
            // Eight animation ticks per frame: the animation clock moves only on a
            // tick, and one busy GitHub Windows run managed 5 frames in 19 seconds.
            held.Step("drawing", () => AvaloniaHeadlessPlatform.ForceRenderTimerTick(8));
            held.Step("the window's work", () => ctx.Driver.Pump());
            offsets.Add(restoreIcon.RenderTransform?.Value.M32 ?? 0);
            states.Add(Shown(live));
        }
        Assert.True(offsets.Max() - offsets.Min() > 1, $"The real restore must animate the sidebar arrow: {offsets.Count} frames, offsets {offsets.Min():F2} to {offsets.Max():F2}, restore ended: {run.IsCompleted}, seen: {string.Join("; ", states)}; seen running at {liveAt:0.0}s, now {clock.Elapsed.TotalSeconds:0.0}s; {held}; restic reported: {(reported.TryGetValue(target, out var animationLines) ? string.Join(", ", animationLines.Take(12)) : "nothing")}.");
        ctx.Report.RecordNote("Actual restore icon motion", "A real, bandwidth-limited restore produced rendered vertical offsets from " +
            offsets.Min().ToString("F2") + " to " + offsets.Max().ToString("F2") + " pixels across " + offsets.Count + " frames.");
        ctx.Report.RecordNote("What held the test up", held.ToString());
        ctx.Snapshot(main, "selected files restore in progress", "Two scattered files restored with the production 1 MiB/s limit. The bar and its words come from real restic output: how much has arrived of how much while restic downloads (patch 0006), then the percentage.");
        while (!run.IsCompleted) { states.Add(Shown(live)); await Task.Delay(50, deadline.Token); ctx.Driver.Pump(); }
        // Backspace's restic says what it has downloaded (patch 0006).
        Assert.True(states.Any(s => s.StartsWith("downloading ", StringComparison.Ordinal)),
                $"No download state shown; seen: {string.Join("; ", states)} ({percentageSeen}); restic reported (test clock {clock.Elapsed.TotalSeconds:0.0}s): "
                + (reported.TryGetValue(target, out var heard) ? string.Join(", ", heard.Take(20)) : "nothing"));
        ctx.Report.RecordNote("What the restore showed", "While restic downloaded, the bar showed how much had arrived and the line said "
            + $"\"Downloading from {dest.Name} · … of …\"; then the percentage (U357). Seen: " + string.Join("; ", states.Distinct()));
        var result = await run;
        Assert.True(result.TerminalStatus == RestoreTerminalStatus.Success, result.ErrorMessage);
        foreach (var file in selected)
            Assert.Equal(File.ReadAllBytes(Path.Combine(source, file)), File.ReadAllBytes(Path.Combine(target, file)));
        Assert.False(File.Exists(Path.Combine(target, "left/pickedX1Y.bin")));
        Assert.False(File.Exists(Path.Combine(target, "right/unselected.bin")));
        Assert.Equal("Keep the original", File.ReadAllText(Path.Combine(target, "existing.txt")));
        Assert.Equal(3, Directory.GetFiles(target, "*", SearchOption.AllDirectories).Length);
        Assert.Equal(32L * 1024 * 1024, result.TotalBytes);
        Assert.Equal(result.TotalBytes, result.BytesRestored);
        ctx.Driver.Pump();
        Assert.Equal(1, live.PercentComplete);

        var cancelledTarget = ctx.MakeRestoreTarget("cancelled-selected-files");
        Directory.CreateDirectory(Path.Combine(cancelledTarget, "left"));
        var original = Path.Combine(cancelledTarget, selected[0]);
        File.WriteAllText(original, "Existing content survives Cancel");
        var cancelledRun = Start(cancelledTarget);
        var cancelling = await WaitForProgress(cancelledRun, cancelledTarget);
        var stop = main.GetVisualDescendants().OfType<Button>().Single(b =>
            Equals(b.Content, "Cancel") && ReferenceEquals(b.CommandParameter, cancelling));
        stop.BringIntoView();
        ctx.Driver.Pump();
        var point = stop.TranslatePoint(new Point(stop.Bounds.Width / 2, stop.Bounds.Height / 2), main)!.Value;
        main.MouseMove(point);
        main.MouseDown(point, MouseButton.Left);
        main.MouseUp(point, MouseButton.Left);
        ctx.Driver.Pump();
        var cancelled = await cancelledRun;
        Assert.Equal(RestoreTerminalStatus.Cancelled, cancelled.TerminalStatus);
        Assert.Equal("Existing content survives Cancel", File.ReadAllText(original));
        Assert.Empty(Directory.GetDirectories(cancelledTarget, ".backspace-restore-*"));
        Assert.False(ServiceLocator.ActiveRestores.HasRunning);
        Assert.False(ServiceLocator.Maintenance.HasReaders);
        await Task.Delay(500, deadline.Token);
        ctx.Driver.Pump();
        ctx.Snapshot(main, "completed and stopped selected restores", "The first restore recovered exactly the selected contents. Clicking Cancel cancelled the second and preserved the existing file.");
        Assert.DoesNotContain("active-restore-icon", restoreIcon.Classes);
        for (var frame = 0; frame < 8; frame++)
        {
            await Task.Delay(25, deadline.Token);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            ctx.Driver.Pump();
            Assert.InRange(Math.Abs(restoreIcon.RenderTransform?.Value.M32 ?? 0), 0, 0.01);
        }
        var mainVm = (MainWindowViewModel)main.DataContext!;
        var secondCard = main.GetVisualDescendants().OfType<Button>().Single(button =>
            ReferenceEquals(button.DataContext, cancelling) && button.Classes.Contains("card"));
        secondCard.BringIntoView();ctx.Driver.Pump();
        var cardPoint = secondCard.TranslatePoint(new Point(secondCard.Bounds.Width / 2, secondCard.Bounds.Height / 2), main)!.Value;
        main.MouseDown(cardPoint, MouseButton.Left);main.MouseUp(cardPoint, MouseButton.Left);ctx.Driver.Pump();
        Assert.Same(cancelling, mainVm.ActiveRestores.SelectedSession);
        Assert.NotSame(live, mainVm.ActiveRestores.SelectedSession);
        Assert.DoesNotContain(main.GetVisualDescendants().OfType<Button>(), button =>
            button.IsEffectivelyVisible && button.Command == mainVm.ActiveRestores.OpenSessionCommand);
        ctx.Snapshot(main, "cancelled card opens its own result", "Clicking the second actual restore opens its cancelled result alone. The successful first restore is not selected or duplicated above it.");
        var backToList = main.GetVisualDescendants().OfType<Button>().Single(button =>
            button.IsEffectivelyVisible && Equals(button.Content, "← All restores"));
        backToList.BringIntoView();ctx.Driver.Pump();
        var backPoint = backToList.TranslatePoint(new Point(backToList.Bounds.Width / 2, backToList.Bounds.Height / 2), main)!.Value;
        main.MouseDown(backPoint, MouseButton.Left);main.MouseUp(backPoint, MouseButton.Left);
        ctx.Driver.Pump();Assert.Null(mainVm.ActiveRestores.SelectedSession);
        Assert.Equal(2, mainVm.ActiveRestores.Sessions.Count);

        // A real restic error must not turn temporary/preallocated output into
        // recovered data. Corrupt only large content packs in this disposable
        // test repository; tree metadata remains available for browsing.
        var dataRoot = Path.Combine(dest.PathOrSubpath, "data");
        var packs = Directory.GetFiles(dataRoot, "*", SearchOption.AllDirectories)
            .Where(p => new FileInfo(p).Length > 1024 * 1024).ToArray();
        Assert.NotEmpty(packs);
        foreach (var pack in packs)
        {
            Assert.StartsWith(Path.GetFullPath(dest.PathOrSubpath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                Path.GetFullPath(pack), StringComparison.OrdinalIgnoreCase);
            PlatformTest.Overwrite(pack, new byte[] { 1, 2, 3 });
        }
        var failedTarget = ctx.MakeRestoreTarget("failed-selected-files");
        foreach (var file in selected)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(failedTarget, file))!);
            File.WriteAllText(Path.Combine(failedTarget, file), "Original survives a damaged repository");
        }
        var failed = await Start(failedTarget);
        Assert.Equal(RestoreTerminalStatus.Error, failed.TerminalStatus);
        Assert.Equal(0, failed.RestoredCount);
        foreach (var file in selected)
            Assert.Equal("Original survives a damaged repository", File.ReadAllText(Path.Combine(failedTarget, file)));
        Assert.Empty(Directory.GetDirectories(failedTarget, ".backspace-restore-*"));
        Assert.False(ServiceLocator.Maintenance.HasReaders);
        ctx.Driver.Pump();
        ctx.Report.RecordNote("Real failure control", "After the successful/cancelled cases, the fixture deliberately damaged the large content packs in its own disposable repository. Restic reported an error, zero files were promoted, both existing target files stayed unchanged, and the repository read lease was released only after the process stopped.");
        ctx.Report.RecordNote("Scope", "The bundled restic, run directly (U175), created the encrypted snapshot and restored the scattered selection with a per-backup limit. Every selected file matched; an overmatching bracket sibling and another unselected file were excluded. A real headless pointer click on Cancel cancelled the second run. No live cloud account was used.");
        }
        catch
        {
            deadline.Cancel();
            foreach (var task in started)
                try { await task; } catch { /* the failure being reported matters, not this one */ }
            ctx.Driver.Pump();
            throw;
        }

        // What the session shows, checked each time (U357): restic downloads
        // whole parts of the backup before writing any file, so before its
        // first bytes the bar moves and says it is downloading, never 0%;
        // after them it shows the written percentage.
        string Shown(ActiveRestoreSession s)
        {
            if (!s.IsRunning || s.IsPaused || s.TransferFinished) return "finished";
            // Backspace's restic reports what it has downloaded (patch 0006): the
            // bar is real and says how much of how much (U357).
            if (s.DownloadTotal > 0 && s.BytesDownloaded < s.DownloadTotal)
            {
                Assert.False(s.IsProgressIndeterminate);
                Assert.StartsWith($"Downloading from {s.DestinationName} · ", s.StatusLabel);
                Assert.Contains(" of ", s.StatusLabel);
                return $"downloading {s.BytesDownloaded:N0} of {s.DownloadTotal:N0} bytes, bar at {s.PercentComplete:P0}";
            }
            // The official restic (Windows on ARM) does not: a moving bar.
            if (s.TotalBytes > 0 && s.BytesRestored == 0 && s.DownloadTotal == 0)
            {
                Assert.True(s.IsProgressIndeterminate);
                Assert.Equal($"Downloading from {s.DestinationName}…", s.StatusLabel);
                return "downloading (moving bar)";
            }
            if (s.TotalBytes > 0)
            {
                Assert.False(s.IsProgressIndeterminate);
                Assert.StartsWith("Restoring ", s.StatusLabel);
                // What the session held then: a failure says whether restic's
                // download counts reached it (seen only on GitHub's Windows).
                percentageSeen ??= $"first percentage at {clock.Elapsed.TotalSeconds:0.0}s with {s.BytesRestored:N0}/{s.TotalBytes:N0} restored, downloaded {s.BytesDownloaded:N0}/{s.DownloadTotal:N0}";
                return "percentage";
            }
            return "preparing";
        }

        async Task<ActiveRestoreSession> WaitForProgress(Task<RestoreOutcome> task, string output)
        {
            // Restic has planned the restore (its total is known) and is still
            // running: downloading, or already writing. Either is shown honestly.
            var seen = new System.Collections.Generic.List<string>();
            var started = DateTime.UtcNow;
            while (!task.IsCompleted)
            {
                held.Step("the window's work", () => ctx.Driver.Pump());
                var session = ServiceLocator.ActiveRestores.Sessions.FirstOrDefault(s => s.TargetPath == output);
                if (session is { IsRunning: true, TotalBytes: > 0 } && session.BytesRestored < session.TotalBytes) { Shown(session); return session; }
                var now = session is null ? "no session" : $"{session.BytesRestored:N0}/{session.TotalBytes:N0}";
                if (seen.Count == 0 || !seen[^1].EndsWith(" " + now, StringComparison.Ordinal))
                    seen.Add($"{(DateTime.UtcNow - started).TotalSeconds:0.0}s {now}");
                await Task.Delay(10, deadline.Token);
            }
            var outcome = await task;
            var heard = reported.TryGetValue(output, out var l) ? string.Join(", ", l.Take(12)) : "nothing";
            throw new Xunit.Sdk.XunitException($"The restore ended before it was seen running with its total known: {outcome.TerminalStatus}, {outcome.ErrorMessage}; seen: {string.Join(", ", seen)}; {held}; restic reported (test clock {clock.Elapsed.TotalSeconds:0.0}s): {heard}");
        }
    }
}
