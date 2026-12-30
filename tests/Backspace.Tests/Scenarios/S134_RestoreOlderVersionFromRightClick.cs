using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U351 (owner, 8 December 2026): "Restore an older version" from the
/// right-click menu opened "Bring files back", asking to pick a backup from
/// Backups. "Right click to restore an older version should open backspace's
/// restore menu for the selected item (file or folder), with the snapshot
/// selector, so then people can quickly restore the file they need, in place
/// of existing, or somewhere else or with a different name (to not override
/// existing file)."
///
/// Drives the window as the right-click does (the forwarded
/// <c>--restore-prompt</c> arguments), for a file with three backups (two of
/// them the same version) and for a folder, and restores beside, elsewhere
/// and in place, checking each file's content on disk.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S134_RestoreOlderVersionFromRightClick : ScenarioBase
{
    protected override string ScenarioName => "S134-restore-older-version-from-right-click";

    [AvaloniaFact] public async Task Run_S134() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var source = Directory.CreateDirectory(Path.Combine(ctx.RootDir, "Documents")).FullName;
        var notes = Directory.CreateDirectory(Path.Combine(source, "notes")).FullName;
        var report = Path.Combine(notes, "report.txt");
        File.WriteAllText(Path.Combine(notes, "other.txt"), "other");
        var dest = new Destination { Name = "Backup disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("repo") };
        // Its own name: run logs outlive a scenario, and S71 and S76 pick "Documents" by name.
        var backup = new Backup { Name = "S134 right-click", Enabled = true, SourcePaths = { source } };
        backup.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });

        async Task Version(string text, DateTime modified, int backups)
        {
            File.WriteAllText(report, text);
            File.SetLastWriteTime(report, modified);
            for (var i = 0; i < backups; i++)
            {
                var run = await ServiceLocator.Orchestrator.RunBackupAsync(ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id), default);
                Assert.True(run.Status is BackupRunStatus.Success or BackupRunStatus.Warning, run.Summary);
            }
        }
        var first = DateTime.Today.AddDays(-3).AddHours(9);
        var second = DateTime.Today.AddDays(-1).AddHours(14).AddMinutes(2);
        await Version("version one", first, 1);
        await Version("version two, longer", second, 2); // backed up twice: one version
        File.WriteAllText(report, "the current version, three");

        using var main = new MainWindowViewModel();
        var window = ctx.Driver.Show(new MainWindow { Width = 1100, Height = 820, DataContext = main });
        await ctx.Driver.PumpAsync(300);

        async Task<ItemVersionsViewModel> RightClick(string path)
        {
            window.HandleForwardedArgs(["--restore-prompt", path]);
            await ctx.Driver.PumpAsync(100);
            var restore = main.Restore;
            Assert.Equal(RestoreViewModel.Step.ItemVersions, restore.CurrentStep);
            var item = restore.ItemVersions!;
            for (var i = 0; i < 200 && item.Loading; i++) await ctx.Driver.PumpAsync(50);
            Assert.False(item.Loading);
            Assert.Null(item.LoadError);
            await ctx.Driver.PumpAsync(200);
            return item;
        }
        async Task Restore(ItemVersionsViewModel item)
        {
            await item.RestoreCommand.ExecuteAsync(null);
            for (var i = 0; i < 200 && main.Restore.CurrentStep != RestoreViewModel.Step.Summary; i++) await ctx.Driver.PumpAsync(50);
            Assert.Equal(RestoreViewModel.Step.Summary, main.Restore.CurrentStep);
            Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(item.ItemPath)!, ItemPlacement.Prefix + "*"));
        }

        // The file: its versions straight away, not "pick a backup".
        var item = await RightClick(report);
        Assert.Same(main.Restore, main.CurrentPage);
        Assert.Equal("Restore an older version", main.Restore.PageTitle);
        Assert.Equal("Older versions of “report.txt”", item.Title);
        // Three backups, two versions: the second is in two backups.
        Assert.Equal(2, item.Versions.Count);
        Assert.Contains("unchanged in 1 later backup", item.Versions[0].Detail);
        Assert.Contains("19 B", item.Versions[0].Detail);
        Assert.Equal(HumanFormat.When(second), item.Versions[0].WhenLabel);
        Assert.Equal(HumanFormat.When(first), item.Versions[1].WhenLabel);

        // U463: the network drops while the versions are read. The two backups
        // that couldn't be read stay listed as such; with none read, that is
        // the message, not "no backup holds this file".
        var engine = (Backspace.Tests.TestHelpers.InMemoryBackupEngine)ServiceLocator.Engine;
        engine.Unreadable = revision => revision > 1;
        await item.LoadAsync();
        Assert.Null(item.LoadError);
        Assert.Equal(new[] { 3, 2, 1 }, item.Versions.Select(v => v.Revision.Number));
        Assert.Equal(new[] { true, true, false }, item.Versions.Select(v => v.Unread));
        Assert.Equal(1, item.SelectedVersion!.Revision.Number);
        engine.Unreadable = _ => true;
        await item.LoadAsync();
        await ctx.Driver.PumpAsync(200);
        Assert.NotNull(item.LoadError);
        Assert.NotNull(item.LoadErrorAction);
        Assert.Empty(item.Versions);
        Assert.False(item.ShowNoVersions);
        ctx.Snapshot(window, "no version could be read", "The network dropped while the versions were read: Backspace says it couldn't read the backups on Backup disk, with Try again, not that no backup holds the file.");
        engine.Unreadable = _ => false;
        await item.LoadAsync();
        await ctx.Driver.PumpAsync(200);
        Assert.Equal(2, item.Versions.Count);
        Assert.Contains("11 B", item.Versions[1].Detail);
        // The newest version that differs from the current file is picked.
        Assert.Same(item.Versions[0], item.SelectedVersion);
        Assert.Equal(ItemPlacementChoice.Beside, item.Choice);
        var besideName = $"report ({second:yyyy-MM-dd HH.mm}).txt";
        Assert.Equal(besideName, item.BesideName);
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "ItemVersionsList");
        Assert.True(list.IsEffectivelyVisible);
        Assert.Equal("Restore a copy", item.RestoreLabel);
        ctx.Snapshot(window, "versions of a file",
            "Restore an older version: \"Older versions of “report.txt”\", two versions, each named by when the file was changed (yesterday 14:02, 19 B, unchanged in 1 later backup, selected; three days ago 09:00, 11 B), each with when it was backed up, and \"Beside it, as “report (…).txt”\" chosen, with Replace and another folder under it.");

        // Read again, as Try again does: the version picked stays picked, also after a
        // time the destination couldn't be read. It moved to the newest one (U463).
        item.SelectedVersion = item.Versions[1];
        engine.Unreadable = _ => true;
        await item.LoadAsync();
        engine.Unreadable = _ => false;
        await item.LoadAsync();
        await ctx.Driver.PumpAsync(100);
        Assert.Same(item.Versions[1], item.SelectedVersion);
        item.SelectedVersion = item.Versions[0];

        // Beside it, under a new name: both files are there.
        await Restore(item);
        Assert.Equal("version two, longer", File.ReadAllText(Path.Combine(notes, besideName)));
        Assert.Equal("the current version, three", File.ReadAllText(report));
        Assert.StartsWith($"Restored as “{besideName}” in {notes}", main.Restore.SummaryLine);
        ctx.Snapshot(window, "copy restored beside",
            "Restore complete: \"Restored as “report (…).txt” in …\\notes\". The current report.txt is unchanged.");

        // Another folder: the oldest version, under its own name.
        item = await RightClick(report);
        var elsewhere = Directory.CreateDirectory(Path.Combine(ctx.RootDir, "Elsewhere")).FullName;
        item.SelectedVersion = item.Versions[1];
        item.Choice = ItemPlacementChoice.Elsewhere;
        Assert.False(item.CanRestore); // No folder yet.
        item.OtherFolder = elsewhere;
        Assert.True(item.CanRestore);
        await ctx.Driver.PumpAsync(100);
        ctx.Snapshot(window, "another folder chosen",
            "The oldest version selected and \"In another folder\" chosen, its folder filled in, and the line under it says report.txt goes into that folder.");
        await Restore(item);
        Assert.Equal("version one", File.ReadAllText(Path.Combine(elsewhere, "report.txt")));
        // Taken: a number is added, nothing replaced.
        item = await RightClick(report);
        item.SelectedVersion = item.Versions[1];
        item.Choice = ItemPlacementChoice.Elsewhere;
        item.OtherFolder = elsewhere;
        await Restore(item);
        Assert.Equal("version one", File.ReadAllText(Path.Combine(elsewhere, "report (2).txt")));
        Assert.Equal("version one", File.ReadAllText(Path.Combine(elsewhere, "report.txt")));

        // In place: the current file is replaced by the version picked.
        item = await RightClick(report);
        item.SelectedVersion = item.Versions[1];
        item.Choice = ItemPlacementChoice.Replace;
        Assert.Equal("Replace report.txt", item.RestoreLabel);
        await Restore(item);
        Assert.Equal("version one", File.ReadAllText(report));
        Assert.Equal("other", File.ReadAllText(Path.Combine(notes, "other.txt")));

        // A folder: every backup that holds it, and a copy beside it.
        item = await RightClick(notes);
        Assert.True(item.IsFolder);
        Assert.Equal(3, item.Versions.Count);
        var folderCopy = Path.Combine(source, $"notes ({item.SelectedVersion!.NameTime:yyyy-MM-dd HH.mm})");
        Assert.Equal(Path.GetFileName(folderCopy), item.BesideName);
        ctx.Snapshot(window, "versions of a folder",
            "\"Older versions of “notes”\": the three backups holding the folder, the newest selected, and \"Beside it, as “notes (…)”\".");
        await Restore(item);
        Assert.Equal("version two, longer", File.ReadAllText(Path.Combine(folderCopy, "report.txt")));
        Assert.Equal("other", File.ReadAllText(Path.Combine(folderCopy, "other.txt")));
        Assert.Equal("version one", File.ReadAllText(report));

        // The backup's own folder (right-click on its background): every
        // backup, with its file count, and a copy of the whole folder beside it.
        item = await RightClick(source);
        Assert.Equal("", item.RelativePath);
        Assert.Equal(3, item.Versions.Count);
        Assert.Contains("2 files", item.Versions[0].Detail);
        var sourceCopy = Path.Combine(ctx.RootDir, item.BesideName);
        await Restore(item);
        Assert.Equal("version two, longer", File.ReadAllText(Path.Combine(sourceCopy, "notes", "report.txt")));

        // In the backup's folder but never backed up: said plainly, and no
        // place to choose or button under it (U409).
        var fresh = Path.Combine(source, "new since.txt");
        File.WriteAllText(fresh, "new");
        item = await RightClick(fresh);
        Assert.Empty(item.Versions);
        Assert.True(item.ShowNoVersions);
        Assert.False(item.ShowPlacement);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<RadioButton>(), r => r.Name == "ItemBesideRadio" && r.IsEffectivelyVisible);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, item.RestoreLabel));
        ctx.Snapshot(window, "file never backed up",
            "\"Older versions of “new since.txt”\": \"No backup on this destination holds this file yet.\" and only \"Browse all files of this backup\" under it: no place to choose, no Restore button.");
        File.Delete(fresh);

        // Outside every backup: said plainly, nothing to pick.
        var outside = Path.Combine(ctx.RootDir, "Elsewhere", "report.txt");
        window.HandleForwardedArgs(["--restore-prompt", outside]);
        await ctx.Driver.PumpAsync(200);
        Assert.Equal(RestoreViewModel.Step.PickBackup, main.Restore.CurrentStep);
        Assert.Null(main.Restore.ItemVersions);
        Assert.StartsWith("No backup keeps older versions of ", main.Restore.PickBackupNoticeText);
        window.Close();
    }
}
