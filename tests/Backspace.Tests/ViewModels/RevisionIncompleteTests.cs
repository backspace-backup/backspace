using System;
using System.Linq;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>
/// U403: a revision whose backup could not read some files or folders says
/// so in Restore. The count comes from the snapshot itself (restic's summary
/// "errors", patch 0010), so any computer sees it. Runs on every system.
/// </summary>
public class RevisionIncompleteTests
{
    [Fact]
    public void The_count_is_read_from_the_snapshot_summary()
    {
        using var json = JsonDocument.Parse("""
            [
              {"id":"1111111111111111111111111111111111111111111111111111111111111111","time":"2026-12-14T10:00:00Z","paths":["C:\\docs"],
               "summary":{"total_files_processed":10,"total_bytes_processed":100,"errors":3}},
              {"id":"2222222222222222222222222222222222222222222222222222222222222222","time":"2026-12-14T11:00:00Z","paths":["C:\\docs"],
               "summary":{"total_files_processed":12,"total_bytes_processed":120}},
              {"id":"3333333333333333333333333333333333333333333333333333333333333333","time":"2026-12-14T12:00:00Z","paths":["C:\\docs"]}
            ]
            """);
        var listed = ResticEngine.ParsePlanSnapshots(json.RootElement);
        Assert.Equal(new long[] { 3, 0, 0 }, listed.Select(s => s.Errors));
    }

    [Fact]
    public void A_complete_revision_has_no_words()
    {
        var complete = new RevisionSummary(4, DateTime.UtcNow, 10, 100);
        Assert.False(complete.IsIncomplete);
        Assert.Equal("", complete.IncompleteLabel);
        Assert.Equal("", complete.IncompleteHelp);
    }

    [Fact]
    public void An_incomplete_revision_says_how_many_and_what_it_means()
    {
        var when = new DateTime(2026, 12, 14, 9, 30, 0, DateTimeKind.Utc);
        var one = new RevisionSummary(3, when, 10, 100) { NotRead = 1 };
        Assert.True(one.IsIncomplete);
        Assert.Equal("Incomplete: 1 not saved", one.IncompleteLabel);
        Assert.StartsWith("Revision #3 (", one.IncompleteHelp);
        Assert.Contains("1 file or folder couldn't be saved", one.IncompleteHelp);
        Assert.Contains("another program had it open, or Backspace wasn't allowed to read it. This revision lacks it, or holds only part of it", one.IncompleteHelp);
        var many = new RevisionSummary(3, when, 10, 100) { NotRead = 1234 };
        Assert.Equal("Incomplete: 1,234 not saved", many.IncompleteLabel);
        Assert.Contains("1,234 files or folders couldn't be saved", many.IncompleteHelp);
    }

    [AvaloniaFact]
    public void Restore_marks_the_incomplete_row_and_explains_it_once_chosen()
    {
        using var vm = new RestoreViewModel { CurrentStep = RestoreViewModel.Step.PickRevision };
        vm.Revisions.Add(new RevisionSummary(2, DateTime.UtcNow, 10, 100) { SnapshotId = "b" });
        vm.Revisions.Add(new RevisionSummary(1, DateTime.UtcNow.AddDays(-1), 10, 100) { SnapshotId = "a", NotRead = 2 });
        vm.SelectedRevision = vm.Revisions[0];
        var view = new RestoreView { DataContext = vm };
        var window = new Window { Width = 1100, Height = 820, Content = view };
        window.Show();
        try
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var note = view.FindControl<Border>("IncompleteRevisionNote")!;
            Assert.False(note.IsEffectivelyVisible);
            var marks = window.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && t.Text == "Incomplete: 2 not saved").ToList();
            Assert.Single(marks);

            vm.SelectedRevision = vm.Revisions[1];
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(note.IsEffectivelyVisible);
            Assert.Contains("2 files or folders couldn't be saved", note.GetVisualDescendants().OfType<TextBlock>().Single().Text);

            // Several sources at once: the note belongs to the single-source list.
            vm.MultiSourceMode = true;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(vm.SelectedRevisionIncomplete);
        }
        finally { window.Close(); }
    }
}
