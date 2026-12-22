using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>
/// U363–U365: a restore check of every file, compared with today's
/// originals, with the real restic. One file changed with its date kept (a
/// real difference: the check fails), one edited after the backup (newer
/// date: not compared, never a failure) and, on Windows, one held open by
/// another program that lets nobody read it (not compared) and one open for
/// writing by a program that shares it, like the owner's crafty.sqlite (it
/// is compared). The log lists each file to look at with the backup's and
/// today's date and size.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E76_RestoreCheckProblemList(ITestOutputHelper output) : BackupE2EBase(output)
{
    protected override string ScenarioName => "E76-restore-check-problem-list";
    [AvaloniaFact] public Task Run_E76() => Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        using var deadline = TestHelpers.TestTime.Deadline(TimeSpan.FromMinutes(6));
        var source = ctx.MakeSource("documents", 7601, 200_000);
        string Put(string name, string text)
        {
            var path = Path.Combine(source, name);
            File.WriteAllText(path, text);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
            return path;
        }
        var silentlyChanged = Put("invoice-2026.txt", "Total: 1200 EUR");
        var editedLater = Put("notes.txt", "first draft");
        var lockedOut = Put("locked.db", new string('x', 4096));
        var sharedDb = Put("crafty.sqlite", new string('d', 8192));

        var dest = new Destination { Name = "Local encrypted archive", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ctx.MakeLocalDestination("repo"), Encrypted = true,
            StoragePasswordRef = ServiceLocator.Secrets.PutNew("e76", Guid.NewGuid().ToString("N")) };
        var check = new BackupCheck { Kind = CheckKind.TestRestore, SamplePercent = 100, MaximumBytes = 0, CompareOriginals = true,
            Schedule = new() { Frequency = ScheduleFrequency.Monthly } };
        var backup = new Backup { Name = "Documents", UseVss = false, VssDisabledAcknowledged = true, AbortOnMeteredNetwork = false,
            SourcePaths = { source }, Targets = { new() { DestinationId = dest.Id } }, PruneSchedule = new(), Checks = { check } };
        ServiceLocator.Config.Update(c => { c.Backups.Add(backup); c.Destinations.Add(dest); });
        using var mainVm = new MainWindowViewModel();
        var main = ctx.Driver.Show(new MainWindow { DataContext = mainVm, Width = 1280, Height = 860 });
        var view = main.GetVisualDescendants().OfType<BackupsView>().Single();
        Assert.Equal(BackupRunStatus.Success, (await RunBackupViaUiAsync(ctx, backup, view, deadline.Token)).Status);

        // After the backup: same size and date, other bytes (only a real
        // difference looks like this), and an edit with today's date.
        var stamp = File.GetLastWriteTimeUtc(silentlyChanged);
        File.WriteAllText(silentlyChanged, "Total: 1800 EUR"); File.SetLastWriteTimeUtc(silentlyChanged, stamp);
        File.WriteAllText(editedLater, "second draft, longer");
        var onWindows = OperatingSystem.IsWindows();
        using var exclusive = onWindows ? new FileStream(lockedOut, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        using var writer = new FileStream(sharedDb, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        var saved = ServiceLocator.Config.Current.Backups.Single();
        var run = await ServiceLocator.Orchestrator.RunCheckAsync(saved, saved.Checks.Single(c => c.Kind == CheckKind.TestRestore), deadline.Token);
        exclusive?.Dispose(); writer.Dispose();
        Assert.Equal(BackupRunStatus.Failed, run.Status);
        var log = File.ReadAllText(run.LogPath);
        Assert.True(log.Contains("=== 1 file failed the check ==="), log);
        // Every file was checked (100%, no limit): never called a sample, and the
        // result line says what failed rather than repeating the check's name.
        Assert.DoesNotContain("This checks a sample", log);
        Assert.DoesNotMatch(@"after [^:\n]*: Restore check \(", log);
        Assert.Contains("1 differs from today's original", log);
        Assert.DoesNotContain("did not pass: Restore check", run.Summary);
        Assert.Contains("invoice-2026.txt", log);
        Assert.Contains("In the backup:", log);
        Assert.Contains("Today's original:", log);
        Assert.Contains(onWindows ? "=== 2 files were not compared" : "=== 1 file was not compared", log);
        Assert.Contains("notes.txt", log);
        if (onWindows) Assert.Contains("locked.db", log);
        // The shared database is compared like any file: it is in neither list.
        Assert.Contains("[file] OK · Local encrypted archive / crafty.sqlite", log);

        AppNavigator.OpenRun(backup.Id, run.Id);
        Assert.True(ctx.Driver.WaitFor(() => mainVm.Logs.SelectedRun?.Id == run.Id, 10_000), "Activity must open the check's log.");
        await ctx.Driver.PumpAsync(300);
        var logs = main.GetVisualDescendants().OfType<LogsView>().Single();
        var scroll = logs.FindControl<ScrollViewer>("LogScroll")!;
        // Show the lists themselves, starting at their first heading.
        async Task ShowFrom(string marker)
        {
            var items = logs.FindControl<ItemsControl>("LogLines")!;
            // The run's log is read after it is opened: on GitHub's Windows
            // machine its lines came later than 300 ms.
            int Index() => mainVm.Logs.DisplayLines.ToList().FindIndex(l => l.Text.Contains(marker));
            Assert.True(ctx.Driver.WaitFor(() => Index() >= 0, 10_000), "The log shows: " + marker);
            var index = Index();
            items.ScrollIntoView(index); await ctx.Driver.PumpAsync(300);
            var row = items.ContainerFromIndex(index);
            Assert.NotNull(row);
            var top = row!.TranslatePoint(new Point(0, 0), (Control)scroll.Content!)!.Value.Y;
            scroll.Offset = new Vector(0, Math.Max(0, top - 8)); await ctx.Driver.PumpAsync(300);
        }
        await ShowFrom("file failed the check ===");
        ctx.Snapshot(main, "failed-check-lists-each-file",
            "The failed check's log lists the file that failed (invoice-2026.txt: same date and size in the backup and today, other bytes) " +
            "and, apart, the files not compared because they changed after the backup or another program kept them closed, each with both dates and sizes.");

        // U365: with the invoice back as it was, nothing differs. The edited
        // notes.txt is still newer than the backup: not a failure, a warning
        // that lists it, even though every file was asked for.
        File.WriteAllText(silentlyChanged, "Total: 1200 EUR"); File.SetLastWriteTimeUtc(silentlyChanged, stamp);
        var again = await ServiceLocator.Orchestrator.RunCheckAsync(ServiceLocator.Config.Current.Backups.Single(),
            saved.Checks.Single(c => c.Kind == CheckKind.TestRestore), deadline.Token);
        Assert.Equal(BackupRunStatus.Warning, again.Status);
        var second = File.ReadAllText(again.LogPath);
        Assert.DoesNotContain("failed the check ===", second);
        Assert.Contains("=== 1 file was not compared", second);
        Assert.Contains("notes.txt", second);
        Assert.True(ServiceLocator.Config.Current.Backups.Single().LastVerifyPass);
        AppNavigator.OpenRun(backup.Id, again.Id);
        Assert.True(ctx.Driver.WaitFor(() => mainVm.Logs.SelectedRun?.Id == again.Id, 10_000), "Activity must open the second check's log.");
        await ctx.Driver.PumpAsync(300);
        await ShowFrom("not compared with today's originals (not failures");
        ctx.Snapshot(main, "changed-file-is-a-warning",
            "The same 100% check once nothing differs: it ends with a warning (amber), not a failure. The log lists notes.txt, edited after the backup, " +
            "with the backup's date and size and today's, as not compared.");

        ctx.Report.RecordNote("Restore check with changed and locked originals",
            $"{run.Summary} The database open for writing in another program (shared, like crafty.sqlite) was compared and passed.");
    }
}
