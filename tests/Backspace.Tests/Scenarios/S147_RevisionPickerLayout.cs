using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>U405 (owner, 15 December 2026): "To pick revision, it shows huge
/// list with way too much spacing between them for nothing ... no pointer
/// cursor when picking a revision ... the Next: pick files to restore button
/// is at the far bottom, requires huge scrolling! ... this button is greyed
/// out for no reason! I can't even restore the selected revision!" A backup
/// with 120 revisions, some incomplete, picked with the mouse.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class S147_RevisionPickerLayout : ScenarioBase
{
    protected override string ScenarioName => "S147-revision-picker-layout";

    [AvaloniaFact] public async Task Run_S147() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var dest = new Destination { Name = "Dropbox", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("d") };
        var backup = new Backup { Name = "Documents", SourcePaths = { ctx.MakeSource("docs", seed: 3, targetBytes: 1000) } };
        backup.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });

        var vm = new RestoreViewModel { SelectedBackup = backup, SelectedDestination = dest,
            SelectedSourcePath = backup.SourcePaths[0], MultiSourceMode = false };
        var now = new DateTime(2026, 12, 15, 21, 0, 0, DateTimeKind.Utc);
        for (var n = 120; n >= 1; n--)
        {
            var revision = new RevisionSummary(n, now.AddHours(-(120 - n) * 6), 0, 0) { SnapshotId = "s" + n };
            if (n == 120) revision = revision with { NotRead = 2, NotReadItems = ["/Finance/accounts.xlsx", "/Mail/outlook.pst"] };
            if (n == 117) revision = revision with { NotRead = 1, NotReadItems = ["/Mail/outlook.pst"] };
            vm.Revisions.Add(revision);
        }
        vm.SelectedRevision = vm.Revisions[0];
        vm.CurrentStep = RestoreViewModel.Step.PickRevision;
        var view = new RestoreView { DataContext = vm };
        var window = ctx.Driver.Show(new Window { Width = 1100, Height = 800, Content = view });
        await ctx.Driver.PumpAsync(200);
        ctx.Snapshot(window, "revision step", "120 revisions; the latest is incomplete and selected.");

        var list = view.FindControl<ListBox>("RevisionList")!;
        var rows = list.GetVisualDescendants().OfType<ListBoxItem>().ToList();
        var next = view.FindControl<Button>("NextFromRevisionButton")!;
        double Bottom(Control c) => (c.TranslatePoint(default, window)?.Y ?? double.MaxValue) + c.Bounds.Height;
        ctx.Report.RecordNote("Layout", $"{rows.Count} rows drawn of 120, each {rows[0].Bounds.Height:F0} px high; the list is {list.Bounds.Height:F0} px high; Next ends at {Bottom(next):F0} px in an 800 px window.");
        // Before U405: every row drawn (120), 55 px each, the list 6,600 px
        // high and Next 6,910 px down.
        Assert.InRange(rows[0].Bounds.Height, 20, 40);
        Assert.True(rows.Count < 60, $"The list draws only the rows in view, not {rows.Count}.");
        Assert.True(Bottom(next) <= window.Bounds.Height, $"Next must be in view: it ends at {Bottom(next):F0} px.");
        Assert.True(Bottom(view.FindControl<Border>("IncompleteRevisionNote")!) <= window.Bounds.Height);
        Assert.NotNull(rows[3].Cursor); // the hand: before U405 a revision row kept the arrow
        Assert.True(next.IsEffectivelyEnabled);

        var row = rows[3];
        var pt = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window) ?? default;
        window.MouseMove(pt);
        window.MouseDown(pt, MouseButton.Left);
        window.MouseUp(pt, MouseButton.Left);
        await ctx.Driver.PumpAsync(200);
        Assert.Equal(117, vm.SelectedRevision?.Number);
        Assert.True(next.IsEffectivelyEnabled);
        Assert.True(vm.NextFromRevisionCommand.CanExecute(null));
        ctx.Snapshot(window, "after picking a revision", "Revision #117 picked with the mouse: highlighted, its note below the list says what it lacks, Next in view and enabled.");

        // After Next, while the revision's files are read, the button is
        // greyed: it now says why, beside it.
        vm.Reading = RestoreReading.Files;
        await ctx.Driver.PumpAsync(100);
        var loading = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Loading files…" && t.IsEffectivelyVisible);
        Assert.True(Bottom(loading) <= window.Bounds.Height);
        ctx.Snapshot(window, "reading the revision's files", "After Next, while the revision's files are read: Loading files… beside the buttons.");
        vm.Reading = RestoreReading.None;
        window.Close();
    }
}
