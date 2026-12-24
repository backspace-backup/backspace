using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>U442 (GitHub issue #2, 24 December 2026), with the real engine and
/// the window's own Restore button: a folder on a second drive or under C:\
/// gives an ordinary account "Modify", and was refused with "Backspace can't
/// write there". Then a file goes back to its original place in a backup of a
/// whole drive, whose top takes no files; and a folder that really is closed
/// is still said before anything starts.
///
/// Windows only: the rights are Windows'. The folders are made with rights for
/// this account alone, so the test fails without the fix as an administrator
/// too. The new folder under the system drive tells only without
/// administrator rights, as the person ran it.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class E91_RestoreWhereYouMayWrite : BackupE2EBase
{
    public E91_RestoreWhereYouMayWrite(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E91-restore-where-you-may-write";
    [AvaloniaFact] public async Task Run_E91() => await Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var deadline = TestTime.Deadline(TimeSpan.FromMinutes(6));
        var ct = deadline.Token;
        async Task Until(Func<bool> ready) { while (!ready()) { ct.ThrowIfCancellationRequested(); await ctx.Driver.PumpAsync(30); } await ctx.Driver.PumpAsync(60); }

        // The backup's source is a "drive" whose top takes folders but no
        // files from this account, as C:\ does.
        var drive = FolderWithRights.LikeSystemDrive(Path.Combine(ctx.SourcesDir, "Drive"));
        var me = FolderWithRights.Own(Path.Combine(drive, "me"));
        Directory.CreateDirectory(Path.Combine(me, "Letters"));
        File.WriteAllText(Path.Combine(me, "Letters", "one.txt"), "letter one");
        File.WriteAllText(Path.Combine(me, "notes.txt"), "notes");
        var destination = new Destination { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("disk"),
            Encrypted = true, StoragePasswordRef = ServiceLocator.Secrets.PutNew("e91", Guid.NewGuid().ToString("N")) };
        var backup = new Backup { Name = "E91 Drive", SourcePaths = { drive }, UseVss = false, VssDisabledAcknowledged = true,
            CheckSchedule = new BackupSchedule(), PruneSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(destination); c.Backups.Add(backup); });
        Assert.Equal(BackupRunStatus.Success, (await fixture.Engine.BackupPruneCheckAsync(backup, drive, destination, "default", ct)).Status);

        async Task Restored(string what, Action<RestoreViewModel> where, Action check, string shows)
        {
            var vm = new RestoreViewModel { SelectedBackup = backup, SelectedDestination = destination, SelectedSourcePath = drive, SelectedStorageName = "default" };
            var window = ctx.Driver.Show(new Window { Width = 1100, Height = 800, Content = new RestoreView { DataContext = vm } });
            try
            {
                vm.NextFromDestinationCommand.Execute(null);
                await Until(() => !vm.LoadingRevisions && vm.CanContinueFromRevision);
                await vm.NextFromRevisionCommand.ExecuteAsync(null);
                await Until(() => vm.CurrentStep == RestoreViewModel.Step.PickFiles && vm.FileTree is { IsComplete: true });
                vm.SelectAllCommand.Execute(null);
                if (what == "in place")
                {
                    // The one file, not the whole drive.
                    vm.ClearSelectionCommand.Execute(null);
                    var row = vm.FileTree!.Rows.Single(r => r.Path == "me");
                    if (!row.IsExpanded) row.ToggleExpandCommand.Execute(null);
                    await Until(() => vm.FileTree!.Rows.Any(r => r.Path == "me/notes.txt"));
                    vm.FileTree!.Rows.Single(r => r.Path == "me/notes.txt").IsChecked = true;
                }
                await vm.NextFromFilesCommand.ExecuteAsync(null);
                await Until(() => vm.CurrentStep == RestoreViewModel.Step.PickTarget);
                where(vm);
                await ctx.Driver.PumpAsync(100);
                var restore = window.GetVisualDescendants().OfType<Button>().Single(b => ReferenceEquals(b.Command, vm.NextFromTargetCommand) && b.IsEffectivelyVisible);
                restore.BringIntoView();
                await ctx.Driver.PumpAsync(60);
                var p = restore.TranslatePoint(new Point(restore.Bounds.Width / 2, restore.Bounds.Height / 2), window)!.Value;
                window.MouseDown(p, MouseButton.Left); window.MouseUp(p, MouseButton.Left);
                await Until(() => vm.CurrentStep == RestoreViewModel.Step.Summary);
                Assert.True(vm.SummaryHeading == "Restore complete", $"{what}: {vm.SummaryHeading}. {vm.SummaryDetails}");
                check();
                ctx.Snapshot(window, what, shows);
            }
            finally { window.Close(); vm.Dispose(); }
        }
        void InPlaceWithin(string target)
        {
            Assert.Equal("notes", File.ReadAllText(Path.Combine(target, "me", "notes.txt")));
            Assert.Equal("letter one", File.ReadAllText(Path.Combine(target, "me", "Letters", "one.txt")));
            Assert.Equal(new[] { "me" }, Directory.EnumerateFileSystemEntries(target).Select(Path.GetFileName));
        }

        // 1. A folder that gives Modify; and again, replacing what is there.
        var modify = FolderWithRights.Modifiable(Path.Combine(ctx.MakeRestoreTarget("second drive"), "restoretest"));
        for (var time = 0; time < 2; time++)
        {
            await Restored(time == 0 ? "folder with Modify" : "replaced there", vm => { vm.TargetOriginalSource = false; vm.CustomTargetPath = modify; },
                () => InPlaceWithin(modify), "Restored to a folder where this account may change files but has no full control: Restore complete.");
            File.WriteAllText(Path.Combine(modify, "me", "notes.txt"), "changed");
        }

        // 2. The reporter's own places: a new folder under the system drive.
        var underDrive = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "backspace-e91-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            // Typed, not there yet; then there, as Explorer makes it.
            for (var time = 0; time < 2; time++)
                await Restored(time == 0 ? "new folder under C" : "folder under C", vm => { vm.TargetOriginalSource = false; vm.CustomTargetPath = underDrive; },
                    () => InPlaceWithin(underDrive), $"Restored to {underDrive}, directly under the system drive: Restore complete.");
        }
        finally { if (Directory.Exists(underDrive)) Directory.Delete(underDrive, recursive: true); }

        // 3. One file back to its place in a backup of a whole drive.
        File.Delete(Path.Combine(me, "notes.txt"));
        await Restored("in place", vm => { vm.TargetOriginalSource = true; vm.OverwriteExisting = false; },
            () =>
            {
                Assert.Equal("notes", File.ReadAllText(Path.Combine(me, "notes.txt")));
                Assert.Equal(new[] { "Letters", "notes.txt" }, Directory.EnumerateFileSystemEntries(me).Select(Path.GetFileName).Order());
            }, "One file restored to its original place, in a backup of a whole drive whose top takes no files: Restore complete.");

        // 4. Closed: said in a window before anything starts.
        var closed = FolderWithRights.ReadOnly(Path.Combine(ctx.MakeRestoreTarget("closed"), "look only"));
        Assert.Equal(closed, RestoreAccess.Closed(closed));
        Assert.Contains($"Backspace can't write to «{closed}»: your account isn't allowed to add files there", RestoreViewModel.CannotWriteMessage(closed));
    }
}
