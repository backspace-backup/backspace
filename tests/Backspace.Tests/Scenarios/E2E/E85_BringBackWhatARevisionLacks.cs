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
/// revision #2 lacks it and names it (patch 0010, error_items). Restore lists
/// it under revision #2, offers to bring it back from earlier revisions (off
/// by default), and with the option ticked restores revision #2 plus the
/// copy revision #1 holds. Restoring again into a folder that already has the
/// file leaves that file as it is.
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
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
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
        Assert.Equal(new[] { "/accounts.xlsx" }, revisions[0].NotReadItems); // #2 names what it lacks
        Assert.Equal(1, revisions[0].NotRead);

        // 1. Into an empty folder, with the option ticked: revision #2, and
        // accounts.xlsx as revision #1 holds it.
        var target = ctx.MakeRestoreTarget("with-earlier-copies");
        var (vm, view, window) = await OpenAtTarget(revisions, target);
        try
        {
            var note = view.FindControl<Border>("IncompleteRevisionNote")!;
            var option = view.FindControl<CheckBox>("BringBackMissingOption")!;
            Assert.True(option.IsEffectivelyVisible);
            Assert.False(option.IsChecked);   // off by default
            Assert.False(vm.BringBackMissing);
            var help = view.FindControl<TextBlock>("BringBackMissingHelp")!;
            Assert.Equal("Only what revision #2 holds is restored: the 1 file or folder it lacks stays missing.", help.Text);
            await Toggle(window, option);
            Assert.True(vm.BringBackMissing);
            Assert.StartsWith("Backspace also looks for the 1 file or folder revision #2 lacks in the revisions before it", help.Text);
            ctx.Snapshot(window, "1-option-ticked", "The last step for revision #2: below Keep the files' permissions, «Bring back what this revision lacks from earlier revisions», ticked by hand (it starts unticked), and below it what that does now: Backspace also looks for the 1 file or folder revision #2 lacks in the revisions before it and restores the newest copy, never over a file already there.");
            await Press(window, vm.NextFromTargetCommand);
            await Until(() => vm.CurrentStep == RestoreViewModel.Step.Summary);
            Assert.Equal("a letter, edited", File.ReadAllText(Path.Combine(target, "letter.txt")));
            Assert.Equal("ACCOUNTS IN REVISION 1", File.ReadAllText(Path.Combine(target, "accounts.xlsx")));
            var details = view.FindControl<TextBlock>("RestoreSummaryDetails")!;
            await Until(() => details.Text?.Contains("brought back from earlier revisions: 1 of 1") == true
                && vm.ProgressLog.Contains("accounts.xlsx: brought back from revision #1"));
            Assert.Contains("Missing from revision #2 and brought back from earlier revisions: 1 of 1.", details.Text);
            await ctx.Driver.PumpAsync(180);
            ctx.Snapshot(window, "2-brought-back", "The restore of revision #2 finished: the summary adds «Missing from revision #2 and brought back from earlier revisions: 1 of 1», and the log says «accounts.xlsx: brought back from revision #1 (date)». The folder holds letter.txt as revision #2 has it and accounts.xlsx as revision #1 has it.");
        }
        finally { window.Close(); vm.Dispose(); }

        // 2. Unticked (the default): revision #2 only, accounts.xlsx stays missing.
        var plain = ctx.MakeRestoreTarget("default-off");
        (vm, view, window) = await OpenAtTarget(revisions, plain);
        try
        {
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
        (vm, view, window) = await OpenAtTarget(revisions, occupied);
        try
        {
            await Toggle(window, view.FindControl<CheckBox>("BringBackMissingOption")!);
            await Press(window, vm.NextFromTargetCommand);
            await Until(() => vm.CurrentStep == RestoreViewModel.Step.Summary);
            await Until(() => vm.ProgressLog.Contains("accounts.xlsx: in revision #1, but already there"));
            Assert.Equal("THE PERSON'S OWN COPY", File.ReadAllText(Path.Combine(occupied, "accounts.xlsx")));
            Assert.Contains("brought back from earlier revisions: 0 of 1", view.FindControl<TextBlock>("RestoreSummaryDetails")!.Text);
        }
        finally { window.Close(); vm.Dispose(); }
        ctx.Report.RecordNote("Real engine", "Revision #2 (accounts.xlsx held open without sharing) names /accounts.xlsx in its summary; revision #1 names nothing. Ticked: the restore of #2 brought accounts.xlsx back as revision #1 holds it. Default (unticked): it stays missing. Ticked into a folder that already had accounts.xlsx: that file kept its contents, and the summary says 0 of 1.");

        async Task<(RestoreViewModel, RestoreView, Window)> OpenAtTarget(System.Collections.Generic.IReadOnlyList<RevisionSummary> list, string folder)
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
            Assert.Single(model.AllFiles); // letter.txt: accounts.xlsx is not in revision #2
            foreach (var file in model.AllFiles) file.IsSelected = true;
            await Press(shown, model.NextFromFilesCommand);
            Assert.Equal(RestoreViewModel.Step.PickTarget, model.CurrentStep);
            model.TargetOriginalSource = false;
            model.CustomTargetPath = folder;
            await ctx.Driver.PumpAsync(200);
            return (model, restoreView, shown);
        }
        async Task Toggle(Window shown, CheckBox control)
        {
            control.BringIntoView(); await ctx.Driver.PumpAsync(100); control.Focus();
            shown.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            shown.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            await ctx.Driver.PumpAsync(100);
        }
        async Task Press(Window shown, System.Windows.Input.ICommand command)
        {
            var button = shown.GetVisualDescendants().OfType<Button>().First(b => b.Command == command && b.IsVisible);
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
