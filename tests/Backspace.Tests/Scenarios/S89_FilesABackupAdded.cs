using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U143 (5 November 2026): in a backup's activity, "Files added" shows the files
/// that backup added or changed, as a map of their folders sized by bytes
/// (like WinDirStat) and a list of the largest, from its snapshot and the one
/// before. No Verbose needed.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S89_FilesABackupAdded : ScenarioBase
{
    protected override string ScenarioName => "S89-files-a-backup-added";

    [AvaloniaFact] public async Task Run_S89() => await Run();

    private static void Write(string root, string relative, int bytes, int seed)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = new byte[bytes];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(path, data);
    }

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var source = ctx.MakeSource("profile", targetBytes: 4_000);
        Write(source, "Documents/notes.txt", 20_000, 1);
        Write(source, "Photos/2025/beach.jpg", 400_000, 2);
        Write(source, "Projects/app/README.md", 3_000, 3);
        var destination = new Destination { Name = "Google Drive - backspace", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("drive") };
        var backup = new Backup { Name = "local_c", SourcePaths = { source } };
        backup.Targets.Add(new BackupTarget { DestinationId = destination.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(destination); cfg.Backups.Add(backup); });
        var engine = ServiceLocator.Engine;
        await engine.BackupPruneCheckAsync(backup, source, destination, "default", CancellationToken.None);

        // Between the two backups: new photos, a video, a project's build
        // output and a changed note. The README is unchanged.
        for (var i = 0; i < 6; i++) Write(source, $"Photos/2026/IMG_{i:000}.jpg", 300_000 + i * 40_000, 10 + i);
        Write(source, "Videos/holiday.mp4", 2_500_000, 20);
        for (var i = 0; i < 12; i++) Write(source, $"Projects/app/bin/Debug/part{i}.dll", 60_000 + i * 5_000, 30 + i);
        Write(source, "Documents/notes.txt", 26_000, 4);
        File.SetLastWriteTimeUtc(Path.Combine(source, "Documents/notes.txt"), DateTime.UtcNow.AddMinutes(1));
        await engine.BackupPruneCheckAsync(backup, source, destination, "default", CancellationToken.None);
        var snapshots = await engine.ListSnapshotsAsync(backup, source, destination, "default", CancellationToken.None);
        var latest = snapshots[0].SnapshotId!;

        // The run as the history keeps it, with the recap its log ends with.
        var log = Path.Combine(ctx.RootDir, "cell.log");
        // With Verbose, each file says what it uploaded (U298).
        File.WriteAllText(log, "[file] New · " + Path.Combine(source, "Videos", "holiday.mp4") + " · 2.4 MB uploaded\n[progress] 100.0% · Backing up\n[recap] Backup complete: 23 files (6.0 MB) checked · 19 new, 1 changed, 3 unchanged · 5.9 MB added to the storage · took 4s · snapshot " + latest + "\n");
        var run = new RunRecord
        {
            BackupId = backup.Id, BackupName = backup.Name, Kind = RunKind.Backup, Status = BackupRunStatus.Success,
            StartedUtc = DateTime.UtcNow.AddMinutes(-2), EndedUtc = DateTime.UtcNow, Summary = "Completed in 4s",
            FilesNew = 19, FilesModified = 1, BytesUploaded = 5_900_000,
            Cells = { new CellOutcome { SourcePath = source, DestinationName = destination.Name, Status = BackupRunStatus.Success, LogPath = log } },
        };
        Assert.Equal(latest, RunChanges.SnapshotOf(run, run.Cells[0]));

        // Clicked from the backup's activity.
        // A backup the day before with no file new or changed (U299).
        var quiet = new RunRecord
        {
            BackupId = backup.Id, BackupName = backup.Name, Kind = RunKind.Backup, Status = BackupRunStatus.Success,
            StartedUtc = DateTime.UtcNow.AddDays(-1), EndedUtc = DateTime.UtcNow.AddDays(-1).AddMinutes(2), Summary = "Completed in 2m",
            FilesNew = 0, FilesModified = 0, BytesUploaded = 293,
        };
        var history = new BackupHistoryWindow { DataContext = new BackupHistoryViewModel(backup, new[] { run, quiet }, checks: false), Width = 800, Height = 600 };
        ctx.Driver.Show(history);
        await ctx.Driver.PumpAsync(200);
        Assert.Contains(history.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "No file changed");
        var button = history.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "Files added"); // the newest run
        Assert.True(button.IsEffectivelyVisible);
        ctx.Snapshot(history, "activity row", "Two backups in the activity: the latest with 'Files added' beside Open log; the day before, with no file changed, says only 'No file changed'.");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var window = history.OwnedWindows.OfType<RunChangesWindow>().Single();
        var vm = (RunChangesViewModel)window.DataContext!;
        window.Width = 1080; window.Height = 720;
        Assert.True(ctx.Driver.WaitFor(() => !vm.IsLoading, 20_000), "The file lists were never read: " + vm.Status);
        await ctx.Driver.PumpAsync(300);

        // The files' sizes, then what the storage received (U298).
        Assert.Equal("19 new · 1 changed · 5.7 MB of files (5.6 MB uploaded)", vm.Summary);
        Assert.Equal("holiday.mp4", vm.LargestFiles[0].Name);
        Assert.EndsWith("(2.4 MB uploaded)", vm.LargestFiles[0].Size);
        Assert.DoesNotContain("uploaded", vm.LargestFiles.Single(f => f.Name == "notes.txt").Size); // not named in the log
        Assert.Equal("new", vm.LargestFiles[0].Change);
        Assert.Contains(vm.LargestFiles, f => f.Name == "notes.txt" && f.Change == "changed");
        // Unchanged files are not listed.
        Assert.DoesNotContain(vm.LargestFiles, f => f.Name is "README.md" or "beach.jpg");
        // The map opens where the changes branch out: the source's folders.
        Assert.Equal(new[] { "Documents", "Photos", "Projects", "Videos" }, vm.Current!.Children.Select(c => c.Name).OrderBy(n => n));
        ctx.Snapshot(window, "map of the changes",
            "What this backup added: the source's folders as boxes sized by the bytes added (Videos 2.4 MB, Photos 2.3 MB, Projects 1.0 MB, Documents 25 KB), Photos showing its 2026 folder inside; the largest files on the right, holiday.mp4 first; '19 new · 1 changed · 5.7 MB of files (5.6 MB uploaded)'; holiday.mp4 shows (2.4 MB uploaded) after its size.");

        // The pointer over a box outlines it without drawing the map again (U463).
        var map = window.GetVisualDescendants().OfType<ChangeTreemap>().Single();
        Assert.Null(map.Outlined);
        window.UpdateLayout();
        var drawn = map.Drawn;
        window.MouseMove(map.TranslatePoint(new Point(map.Bounds.Width * 0.25, map.Bounds.Height * 0.25), window)!.Value);
        await ctx.Driver.PumpAsync(100);
        var outlined = map.Outlined;
        Assert.NotNull(outlined);
        Assert.NotEqual("", vm.HoverText);
        window.MouseMove(map.TranslatePoint(new Point(map.Bounds.Width * 0.9, map.Bounds.Height * 0.9), window)!.Value);
        await ctx.Driver.PumpAsync(100);
        Assert.NotEqual(outlined, map.Outlined);
        Assert.Equal(drawn, map.Drawn);
        ctx.Snapshot(window, "a box under the pointer", "The box under the pointer, at the bottom right of the map, has a dark outline.");

        // Clicking a folder opens it; Up goes back.
        vm.Open(vm.Current.Children.Single(c => c.Name == "Projects"));
        await ctx.Driver.PumpAsync(200);
        Assert.Equal(Path.Combine("profile", "Projects", "app", "bin", "Debug"), vm.Location); // through the single-folder chain
        Assert.True(vm.CanGoUp);
        vm.Hover(vm.Current!.Children.First());
        await ctx.Driver.PumpAsync(100);
        ctx.Snapshot(window, "a folder opened",
            "Projects opened: through app, bin and Debug (one folder each) straight to the 12 build files; the line below names the box under the pointer with its size and file count.");
        vm.UpCommand.Execute(null);
        Assert.False(vm.CanGoUp);
        window.Close();
        history.Close();

        // ---- U297: after a backup that could not read every file ----
        // A third backup misses the video (in use, as after a shadow copy
        // Windows deleted); a fourth reads everything and adds one new file.
        // What the fourth added is only that file: the video was backed up before.
        var video = Path.Combine(source, "Videos", "holiday.mp4");
        // (This engine stands in for restic: the video is out of reach while
        // the third backup reads, then back as it was.)
        var aside = Path.Combine(ctx.RootDir, "holiday.mp4");
        File.Move(video, aside);
        await engine.BackupPruneCheckAsync(backup, source, destination, "default", CancellationToken.None);
        File.Move(aside, video);
        Write(source, "Documents/letter.docx", 9_000, 50);
        await engine.BackupPruneCheckAsync(backup, source, destination, "default", CancellationToken.None);
        snapshots = await engine.ListSnapshotsAsync(backup, source, destination, "default", CancellationToken.None);
        RunRecord Recorded(RevisionSummary snapshot, BackupRunStatus status, string name)
        {
            var path = Path.Combine(ctx.RootDir, name + ".log");
            File.WriteAllText(path, "[recap] Backup complete: 1 files checked · 1 new, 0 changed, 0 unchanged · 9 KB added to the storage · took 1s · snapshot " + snapshot.SnapshotId + "\n");
            return new RunRecord { BackupId = backup.Id, BackupName = backup.Name, Kind = RunKind.Backup, Status = status,
                StartedUtc = snapshot.CreatedUtc, EndedUtc = snapshot.CreatedUtc.AddSeconds(5), Summary = "",
                Cells = { new CellOutcome { SourcePath = source, DestinationName = destination.Name, Status = status, LogPath = path } } };
        }
        var fourth = Recorded(snapshots[0], BackupRunStatus.Success, "fourth");
        var partial = Recorded(snapshots[1], BackupRunStatus.Warning, "third");
        var after = new RunChangesViewModel(backup, fourth, new[] { fourth, partial });
        await after.LoadAsync(engine);
        Assert.Equal(new[] { "letter.docx" }, after.LargestFiles.Select(f => f.Name));
        // Without knowing the third missed files, the video looked new.
        var naive = new RunChangesViewModel(backup, fourth);
        await naive.LoadAsync(engine);
        Assert.Contains(naive.LargestFiles, f => f.Name == "holiday.mp4" && f.Change == "new");
    }
}
