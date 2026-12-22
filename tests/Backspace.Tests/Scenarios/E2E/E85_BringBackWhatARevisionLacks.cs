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

/// <summary>
/// U403 (owner, 14 December 2026): "Is there no way to store the list of
/// skipped files in the revision itself ... This would make it possible to
/// offer to restore them from an earlier revision that has them (optionally
/// only, not by default)." With the real restic: revision #1 holds
/// accounts.xlsx; the file is then edited and held open without sharing, so
/// revision #2 lacks it and names it (patch 0010, error_items). U403 (owner,
/// 15 December 2026): "seamlessly show them the missing files in the revision
/// where they pick them": the list of files of revision #2 shows it first,
/// unticked; ticked, it is restored from revision #1 beside the rest, never
/// over a file already there, and it can be ticked alone.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E85_BringBackWhatARevisionLacks : BackupE2EBase
{
    public E85_BringBackWhatARevisionLacks(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E85-bring-back-what-a-revision-lacks";
    [AvaloniaFact] public async Task Run_E85() => await Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        // Only Windows lets a program keep others from reading a file without
        // changing its permissions; RevisionIncompleteTests covers the list and
        // the choice of what to bring back on every system.
        if (!OperatingSystem.IsWindows()) ctx.Skip("Windows only: a file held open without sharing");
        using var deadline = TestHelpers.TestTime.Deadline(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        var source = Path.Combine(ctx.SourcesDir, "documents");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "letter.txt"), "a letter");
        var locked = Path.Combine(source, "accounts.xlsx");
        File.WriteAllText(locked, "ACCOUNTS IN REVISION 1");
        var dest = new Destination { Name = "Local test repository", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ctx.MakeLocalDestination("repo"), Encrypted = true,
            StoragePasswordRef = ServiceLocator.Secrets.PutNew("e85", Guid.NewGuid().ToString("N")) };
        var backup = new Backup { Name = "Documents", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            PruneSchedule = new BackupSchedule(), CheckSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = dest.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(dest); c.Backups.Add(backup); });

        Assert.Equal(BackupRunStatus.Success, (await fixture.Engine.BackupPruneCheckAsync(backup, source, dest, "default", ct)).Status);
        await Task.Delay(1100, ct);
        File.WriteAllText(locked, "ACCOUNTS EDITED SINCE");
        File.WriteAllText(Path.Combine(source, "letter.txt"), "a letter, edited");
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(BackupRunStatus.Warning, (await fixture.Engine.BackupPruneCheckAsync(backup, source, dest, "default", ct)).Status);

        var revisions = await fixture.Engine.ListSnapshotsAsync(backup, source, dest, "default", ct);
        Assert.Equal(2, revisions.Count);
        Assert.Empty(revisions[1].NotReadItems);                        // #1 read everything
        // #2 names what it lacks in a file of its own (U421), read when the
        // revision's files are shown below.
        Assert.Empty(revisions[0].NotReadItems);
        Assert.Equal(1, revisions[0].NotRead);

        // 1. Into an empty folder: in the tree, accounts.xlsx comes first in
        // its folder, marked "Not saved", unticked; ticked, it comes back
        // as revision #1 holds it, beside revision #2's letter.txt.
        var target = ctx.MakeRestoreTarget("with-earlier-copies");
        var (vm, view, window) = await OpenAtFiles(revisions);
        try
        {
            var note = view.FindControl<Border>("MissingFilesNote")!;
            Assert.True(note.IsEffectivelyVisible);
            Assert.Equal("When revision #2 was made, 1 file or folder couldn't be saved: another program had it open, or Backspace wasn't allowed to read it. This revision lacks it; it is shown in its folder, marked Not saved. Ticked, it comes from the newest earlier revision that has it, and never replaces a file already there.",
                note.GetVisualDescendants().OfType<TextBlock>().First().Text);
            var tree = vm.FileTree!;
            Assert.Equal(new[] { "/accounts.xlsx" }, revisions[0].NotReadItems); // read from its file
            var missing = Assert.Single(tree.Rows, r => r.IsMissing);
            Assert.Equal("accounts.xlsx", missing.Path);
            Assert.False(missing.IsChecked);             // never by default
            Assert.Same(missing, tree.Rows[0]);          // first in its folder
            // Select all ticks everything, the missing file too (owner, 16
            // December 2026); the count says how many come from earlier revisions.
            vm.SelectAllCommand.Execute(null);
            Assert.True(missing.IsChecked);
            Assert.Equal(1, vm.SelectedFilesCount);      // letter.txt, of revision #2
            Assert.EndsWith("selected (1 from earlier revisions)", tree.SelectionLabel);
            var all = view.FindControl<CheckBox>("AllMissingCheckBox")!;
            Assert.True(all.IsEffectivelyVisible);
            Assert.True(all.IsChecked);
            await Toggle(window, all);                   // the note's box unticks them all
            Assert.False(missing.IsChecked);
            Assert.DoesNotContain("earlier", tree.SelectionLabel);
            await Toggle(window, RowCheckBox(window, missing));
            Assert.True(missing.IsChecked);
            Assert.True(all.IsChecked);
            // «Show them» lists only what the revision lacks.
            view.FindControl<Button>("ShowNotSaved")!.Command!.Execute(null);
            await ctx.Driver.PumpAsync(100);
            Assert.Equal(new[] { "accounts.xlsx" }, tree.Hits.Select(h => h.Path));
            Assert.Equal("1 item revision #2 couldn't save", tree.SearchStatus);
            tree.ShowTreeCommand.Execute(null);
            await ctx.Driver.PumpAsync(100);
            ctx.Snapshot(window, "1-missing-listed-first", "The files of revision #2 as a tree: above it, an orange note says that when revision #2 was made 1 file couldn't be saved (another program had it open, or access was denied), that it is shown in its folder marked Not saved, and that ticked it comes from the newest earlier revision; under it a ticked box «Bring it back from an earlier revision» and «Show them». accounts.xlsx comes first, marked «Not saved», ticked; letter.txt below, ticked; the count says «1 file … selected (1 from earlier revisions)».");
            await ToTarget(window, vm, target);
            await Press(window, vm.NextFromTargetCommand);
            await Until(() => vm.CurrentStep == RestoreViewModel.Step.Summary);
            Assert.Equal("a letter, edited", File.ReadAllText(Path.Combine(target, "letter.txt")));
            Assert.Equal("ACCOUNTS IN REVISION 1", File.ReadAllText(Path.Combine(target, "accounts.xlsx")));
            var details = view.FindControl<TextBlock>("RestoreSummaryDetails")!;
            await Until(() => details.Text?.Contains("brought back from earlier revisions: 1 of 1") == true
                && vm.ProgressLog.Contains("accounts.xlsx: brought back from revision #1"));
            Assert.Contains("Not saved in revision #2 and brought back from earlier revisions: 1 of 1.", details.Text);
            await ctx.Driver.PumpAsync(180);
            ctx.Snapshot(window, "2-brought-back", "The restore of revision #2 finished: the summary adds «Not saved in revision #2 and brought back from earlier revisions: 1 of 1», and the log says «accounts.xlsx: brought back from revision #1 (date)». The folder holds letter.txt as revision #2 has it and accounts.xlsx as revision #1 has it.");
        }
        finally { window.Close(); vm.Dispose(); }

        // 2. Unticked (the default): revision #2 only, accounts.xlsx stays missing.
        var plain = ctx.MakeRestoreTarget("default-off");
        (vm, view, window) = await OpenAtFiles(revisions);
        try
        {
            vm.FileTree!.Rows.Single(r => r.Name == "letter.txt").IsChecked = true;
            await ToTarget(window, vm, plain);
            await Press(window, vm.NextFromTargetCommand);
            await Until(() => vm.CurrentStep == RestoreViewModel.Step.Summary);
            Assert.True(File.Exists(Path.Combine(plain, "letter.txt")));
            Assert.False(File.Exists(Path.Combine(plain, "accounts.xlsx")));
            Assert.DoesNotContain("brought back", vm.ProgressLog);
        }
        finally { window.Close(); vm.Dispose(); }

        // 3. Ticked, into a folder that already has accounts.xlsx: the older
        // copy never replaces it.
        var occupied = ctx.MakeRestoreTarget("already-there");
        File.WriteAllText(Path.Combine(occupied, "accounts.xlsx"), "THE PERSON'S OWN COPY");
        (vm, view, window) = await OpenAtFiles(revisions);
        try
        {
            vm.FileTree!.Rows.Single(r => r.Name == "letter.txt").IsChecked = true;
            await Toggle(window, RowCheckBox(window, vm.FileTree.Rows.Single(r => r.IsMissing)));
            await ToTarget(window, vm, occupied);
            await Press(window, vm.NextFromTargetCommand);
            await Until(() => vm.CurrentStep == RestoreViewModel.Step.Summary);
            await Until(() => vm.ProgressLog.Contains("accounts.xlsx: in revision #1, but already there"));
            Assert.Equal("THE PERSON'S OWN COPY", File.ReadAllText(Path.Combine(occupied, "accounts.xlsx")));
            Assert.Contains("brought back from earlier revisions: 0 of 1", view.FindControl<TextBlock>("RestoreSummaryDetails")!.Text);
        }
        finally { window.Close(); vm.Dispose(); }

        // 4. Only the missing file ticked: nothing of revision #2 is restored,
        // accounts.xlsx comes back from revision #1.
        var only = ctx.MakeRestoreTarget("only-the-missing-file");
        (vm, view, window) = await OpenAtFiles(revisions);
        try
        {
            await Toggle(window, RowCheckBox(window, vm.FileTree!.Rows.Single(r => r.IsMissing)));
            await ToTarget(window, vm, only);
            await Press(window, vm.NextFromTargetCommand);
            await Until(() => vm.CurrentStep == RestoreViewModel.Step.Summary);
            await Until(() => vm.ProgressLog.Contains("accounts.xlsx: brought back from revision #1"));
            Assert.Equal("ACCOUNTS IN REVISION 1", File.ReadAllText(Path.Combine(only, "accounts.xlsx")));
            Assert.False(File.Exists(Path.Combine(only, "letter.txt")));
        }
        finally { window.Close(); vm.Dispose(); }

        // 5. Several sources at once (owner, 16 December 2026: "what is the
        // flow if user does want to choose to restore missing files from
        // earlier revisions? It should be made simple"): the source whose
        // revision lacks a file offers to bring it back, unticked; ticked, it
        // comes back from revision #1 beside that source's other files.
        var photos = Path.Combine(ctx.SourcesDir, "photos");
        Directory.CreateDirectory(photos);
        File.WriteAllText(Path.Combine(photos, "beach.jpg"), "a beach");
        var both = new Backup { Name = "Two folders", SourcePaths = { source, photos }, UseVss = false, VssDisabledAcknowledged = true,
            PruneSchedule = new BackupSchedule(), CheckSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = dest.Id, StorageName = "both" } } };
        ServiceLocator.Config.Update(c => c.Backups.Add(both));
        File.WriteAllText(locked, "ACCOUNTS IN REVISION 1");
        Assert.Equal(BackupRunStatus.Success, (await fixture.Engine.BackupPruneCheckAsync(both, source, dest, "both", ct)).Status);
        Assert.Equal(BackupRunStatus.Success, (await fixture.Engine.BackupPruneCheckAsync(both, photos, dest, "both", ct)).Status);
        await Task.Delay(1100, ct);
        File.WriteAllText(locked, "ACCOUNTS EDITED SINCE");
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(BackupRunStatus.Warning, (await fixture.Engine.BackupPruneCheckAsync(both, source, dest, "both", ct)).Status);
        var several = ctx.MakeRestoreTarget("several-sources");
        var msVm = new RestoreViewModel { SelectedBackup = both, SelectedDestination = dest, SelectedStorageName = "both", MultiSourceMode = true };
        msVm.SourcesForBackup.Add(new SourcePickRow(source, msVm));
        msVm.SourcesForBackup.Add(new SourcePickRow(photos, msVm));
        foreach (var path in new[] { source, photos })
            msVm.MultiSourceRevisions.Add(new MultiSourceRevisionRow(path, await fixture.Engine.ListSnapshotsAsync(both, path, dest, "both", ct)));
        msVm.CurrentStep = RestoreViewModel.Step.PickRevision;
        var msView = new RestoreView { DataContext = msVm };
        var msWindow = ctx.Driver.Show(new Window { Width = 1100, Height = 760, Content = msView });
        try
        {
            await ctx.Driver.PumpAsync(150);
            var boxes = msWindow.GetVisualDescendants().OfType<CheckBox>().Where(c => c.Name == "SourceBringBack").ToList();
            var documentsBox = boxes.Single(c => ((MultiSourceRevisionRow)c.DataContext!).SourcePath == source);
            var photosBox = boxes.Single(c => ((MultiSourceRevisionRow)c.DataContext!).SourcePath == photos);
            Assert.True(documentsBox.IsEffectivelyVisible);
            Assert.False(photosBox.IsEffectivelyVisible);   // complete: nothing to offer
            Assert.False(documentsBox.IsChecked);          // never by default
            await Toggle(msWindow, documentsBox);
            Assert.True(msVm.MultiSourceRevisions[0].BringBackMissing);
            ctx.Snapshot(msWindow, "3-several-sources-offer", "Restoring two sources at once: the documents row's revision #2 is marked incomplete, and under it a ticked box «Also bring back the item this revision couldn't save (another program had it open, or access was denied), from an earlier revision». The photos row, complete, has no such box.");
            await Press(msWindow, msVm.NextFromRevisionCommand);
            msVm.TargetOriginalSource = false;
            msVm.CustomTargetPath = several;
            await ctx.Driver.PumpAsync(150);
            await Press(msWindow, msVm.NextFromTargetCommand);
            await Until(() => msVm.CurrentStep == RestoreViewModel.Step.Summary);
            var restoredAccounts = Directory.GetFiles(several, "accounts.xlsx", SearchOption.AllDirectories);
            Assert.Equal("ACCOUNTS IN REVISION 1", File.ReadAllText(Assert.Single(restoredAccounts)));
            Assert.Single(Directory.GetFiles(several, "letter.txt", SearchOption.AllDirectories));
            Assert.Single(Directory.GetFiles(several, "beach.jpg", SearchOption.AllDirectories));
            var msDetails = msView.FindControl<TextBlock>("RestoreSummaryDetails")!;
            await Until(() => msDetails.Text?.Contains("brought back from earlier ones: 1 of 1") == true);
            await ctx.Driver.PumpAsync(180);
            Assert.Equal(3, msVm.RestoredCount);
            ctx.Snapshot(msWindow, "4-several-sources-brought-back", "The restore of both sources finished: the summary adds «Not saved in the revisions and brought back from earlier ones: 1 of 1». The documents folder holds accounts.xlsx as revision #1 has it.");

            // The same window then restores one source (U438): it counts its
            // own file, not those of the restore before it.
            msVm.MultiSourceMode = false;
            msVm.SelectedSourcePath = photos;
            msVm.Revisions.Clear();
            foreach (var revision in await fixture.Engine.ListSnapshotsAsync(both, photos, dest, "both", ct)) msVm.Revisions.Add(revision);
            msVm.SelectedRevision = msVm.Revisions[0];
            msVm.CurrentStep = RestoreViewModel.Step.PickRevision;
            await ctx.Driver.PumpAsync(150);
            await Press(msWindow, msVm.NextFromRevisionCommand);
            await Until(() => msVm.CurrentStep == RestoreViewModel.Step.PickFiles && msVm.FileTree is { IsComplete: true });
            msVm.SelectAllCommand.Execute(null);
            var one = ctx.MakeRestoreTarget("then-one-source");
            await ToTarget(msWindow, msVm, one);
            await Press(msWindow, msVm.NextFromTargetCommand);
            await Until(() => msVm.CurrentStep == RestoreViewModel.Step.Summary);
            Assert.Single(Directory.GetFiles(one, "beach.jpg", SearchOption.AllDirectories));
            Assert.Equal(1, msVm.RestoredCount);
            Assert.Equal(1, msVm.TotalFiles);
        }
        finally { msWindow.Close(); msVm.Dispose(); }
        ctx.Report.RecordNote("Real engine", "Revision #2 (accounts.xlsx held open without sharing) names /accounts.xlsx in its summary; revision #1 names nothing. In the tree of #2, accounts.xlsx comes first in its folder, marked Not saved and unticked; Select all ticks it too, and the note's box unticks or ticks every missing item at once. Ticked: the restore of #2 brought it back as revision #1 holds it. Unticked (the default): it stays missing. Ticked into a folder that already had accounts.xlsx: that file kept its contents, and the summary says 0 of 1. Ticked alone: only accounts.xlsx is restored.");

        async Task<(RestoreViewModel, RestoreView, Window)> OpenAtFiles(System.Collections.Generic.IReadOnlyList<RevisionSummary> list)
        {
            var model = new RestoreViewModel { SelectedBackup = backup, SelectedDestination = dest,
                SelectedSourcePath = source, CurrentStep = RestoreViewModel.Step.PickRevision };
            foreach (var revision in list) model.Revisions.Add(revision);
            model.SelectedRevision = list[0];
            var restoreView = new RestoreView { DataContext = model };
            var shown = ctx.Driver.Show(new Window { Width = 1100, Height = 900, Content = restoreView });
            await ctx.Driver.PumpAsync(100);
            Assert.True(restoreView.FindControl<Border>("IncompleteRevisionNote")!.IsEffectivelyVisible);
            await Press(shown, model.NextFromRevisionCommand);
            await Until(() => model.CurrentStep == RestoreViewModel.Step.PickFiles);
            await Until(() => model.FileTree is { IsComplete: true, HasNotSaved: true });
            // letter.txt, and accounts.xlsx, not in revision #2, where it would be.
            Assert.Equal(new[] { "accounts.xlsx", "letter.txt" }, model.FileTree!.Rows.Select(r => r.Name));
            Assert.Single(model.FileTree.Rows, r => !r.IsMissing);
            await ctx.Driver.PumpAsync(100);
            return (model, restoreView, shown);
        }
        async Task ToTarget(Window shown, RestoreViewModel model, string folder)
        {
            await Press(shown, model.NextFromFilesCommand);
            Assert.Equal(RestoreViewModel.Step.PickTarget, model.CurrentStep);
            model.TargetOriginalSource = false;
            model.CustomTargetPath = folder;
            await ctx.Driver.PumpAsync(200);
        }
        CheckBox RowCheckBox(Window shown, RestoreTreeRow row) =>
            shown.GetVisualDescendants().OfType<CheckBox>().Single(c => ReferenceEquals(c.DataContext, row));
        async Task Toggle(Window shown, CheckBox control)
        {
            control.BringIntoView(); await ctx.Driver.PumpAsync(100); control.Focus();
            shown.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            shown.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            await ctx.Driver.PumpAsync(100);
        }
        async Task Press(Window shown, System.Windows.Input.ICommand command)
        {
            var button = shown.GetVisualDescendants().OfType<Button>().First(b => b.Command == command && b.IsEffectivelyVisible);
            button.BringIntoView(); await ctx.Driver.PumpAsync(100);
            Assert.True(button.IsEffectivelyEnabled); button.Focus();
            shown.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            shown.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            await ctx.Driver.PumpAsync(100);
        }
        async Task Until(Func<bool> ready)
        {
            while (!ready()) { ct.ThrowIfCancellationRequested(); await ctx.Driver.PumpAsync(50); }
        }
    }
}
