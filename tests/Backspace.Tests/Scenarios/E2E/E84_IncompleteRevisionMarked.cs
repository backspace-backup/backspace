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
/// U403 (owner, 14 December 2026): "If a backup ends with warnings with some
/// unsaved files ... and then we want to restore a backup, how can we know a
/// snapshot is incomplete? This seems extremely serious (lack of integrity)."
/// With the real restic: a backup while another program holds a file open
/// without sharing it ends with a warning; the revision it made records that
/// 1 item was not read (patch 0010), and Restore marks that revision and says
/// what it means once it is chosen. The next backup, with the file free, is
/// complete and unmarked.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E84_IncompleteRevisionMarked : BackupE2EBase
{
    public E84_IncompleteRevisionMarked(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E84-incomplete-revision-marked";
    [AvaloniaFact] public async Task Run_E84() => await Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        // Only Windows lets a program keep others from reading a file without
        // changing its permissions; restic's own test counts an unreadable
        // file on every system, and RevisionIncompleteTests shows the marks.
        if (!OperatingSystem.IsWindows()) ctx.Skip("Windows only: a file held open without sharing");
        using var deadline = TestHelpers.TestTime.Deadline(TimeSpan.FromMinutes(4));
        var ct = deadline.Token;
        var source = Path.Combine(ctx.SourcesDir, "documents");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "letter.txt"), "a letter");
        var locked = Path.Combine(source, "accounts.xlsx");
        File.WriteAllText(locked, "the accounts");
        var dest = new Destination { Name = "Google Drive - backups", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ctx.MakeLocalDestination("repo"), Encrypted = true,
            StoragePasswordRef = ServiceLocator.Secrets.PutNew("e84", Guid.NewGuid().ToString("N")) };
        var backup = new Backup { Name = "Documents", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            PruneSchedule = new BackupSchedule(), CheckSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = dest.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(dest); c.Backups.Add(backup); });

        // Another program has the file open and shares it with nobody.
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(BackupRunStatus.Warning, (await fixture.Engine.BackupPruneCheckAsync(backup, source, dest, "default", ct)).Status);
        await Task.Delay(1100, ct);
        File.WriteAllText(Path.Combine(source, "letter.txt"), "a letter, edited");
        Assert.Equal(BackupRunStatus.Success, (await fixture.Engine.BackupPruneCheckAsync(backup, source, dest, "default", ct)).Status);

        var revisions = await fixture.Engine.ListSnapshotsAsync(backup, source, dest, "default", ct);
        Assert.Equal(2, revisions.Count);
        Assert.Equal(0, revisions[0].NotRead);           // the latest, everything read
        Assert.False(revisions[0].IsIncomplete);
        Assert.Equal(1, revisions[1].NotRead);           // the file held open
        Assert.Equal("Incomplete: 1 not saved", revisions[1].IncompleteLabel);
        // The revision names it in a file of its own, read once the revision
        // is picked (U421); its record keeps only the count.
        Assert.Empty(revisions[1].NotReadItems);
        Assert.Empty(revisions[0].NotReadItems);
        // The file is missing from that revision, not saved half-read.
        var older = await fixture.Engine.ListSnapshotFilesAsync(backup, source, dest, "default", revisions[1].Number, ct, revisions[1].SnapshotId);
        Assert.DoesNotContain(older, f => f.Path.EndsWith("accounts.xlsx", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(older, f => f.Path.EndsWith("letter.txt", StringComparison.OrdinalIgnoreCase));

        using var vm = new RestoreViewModel { SelectedBackup = backup, SelectedDestination = dest,
            SelectedSourcePath = source, CurrentStep = RestoreViewModel.Step.PickRevision };
        foreach (var revision in revisions) vm.Revisions.Add(revision);
        vm.SelectedRevision = revisions[0];
        var view = new RestoreView { DataContext = vm };
        var window = ctx.Driver.Show(new Window { Width = 1100, Height = 820, Content = view });
        try
        {
            await ctx.Driver.PumpAsync(100);
            var note = view.FindControl<Border>("IncompleteRevisionNote")!;
            Assert.False(note.IsEffectivelyVisible); // the complete latest: no note
            var marks = window.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && t.Text?.StartsWith("Incomplete:") == true).ToList();
            Assert.Single(marks); // only the older row carries the mark
            // The rows give this computer's time, as the note does, not UTC.
            // Read as a screen reader does: the date may share its text with
            // the name of the computer that made the revision (U367).
            var shown = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible)
                .Select(t => Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(t).GetName().Trim()).ToList();
            Assert.Contains(revisions[1].CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture), shown);
            ctx.Snapshot(window, "1-list-marked", "Two revisions: the latest (#2) has no mark; #1, made while accounts.xlsx was held open by another program, carries an orange «Incomplete: 1 not read» mark.");

            var picker = window.GetVisualDescendants().OfType<ListBox>().Single(b => ReferenceEquals(b.ItemsSource, vm.Revisions));
            var olderRow = (Control)picker.ContainerFromIndex(1)!;
            var point = olderRow.TranslatePoint(new Point(olderRow.Bounds.Width / 2, olderRow.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left);
            await ctx.Driver.PumpAsync(100);
            Assert.Equal(revisions[1].SnapshotId, vm.SelectedRevision!.Value.SnapshotId);
            Assert.True(note.IsEffectivelyVisible);
            // Picked, the revision's list is read and shown below the list.
            string NoteText() => note.GetVisualDescendants().OfType<TextBlock>().Single().Text ?? "";
            for (var waited = 0; waited < 300 && !NoteText().EndsWith("accounts.xlsx", StringComparison.Ordinal); waited++)
                await ctx.Driver.PumpAsync(50);
            // The revision names it, as a path in the source (U403 follow-up).
            Assert.Equal(new[] { "/accounts.xlsx" }, revisions[1].NotReadItems);
            var help = NoteText();
            Assert.StartsWith("Revision #1 (", help);
            Assert.Contains("is incomplete. While it was being made, 1 file or folder couldn't be saved: another program had it open", help);
            Assert.EndsWith("an earlier revision may have it whole:\n• accounts.xlsx", help);
            // The oldest revision: no earlier one to bring it back from, so
            // the note doesn't point to the next step.
            Assert.DoesNotContain("next step", help);
            ctx.Snapshot(window, "2-incomplete-chosen", "Revision #1 chosen: below the list, «Revision #1 (date) is incomplete. While it was being made, 1 file or folder couldn't be saved: another program had it open, or Backspace wasn't allowed to read it. This revision lacks it, or holds only part of it; an earlier revision may have it whole:», then «• accounts.xlsx».");
        }
        finally { window.Close(); }
        ctx.Report.RecordNote("Revisions", "#2 (file free): errors 0, no mark. #1 (accounts.xlsx held open without sharing): the snapshot's summary records errors 1; the file is absent from it, letter.txt present; Restore marks it and explains when chosen.");
    }
}
