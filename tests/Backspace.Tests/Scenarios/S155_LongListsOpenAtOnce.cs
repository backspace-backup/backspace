using System;
using System.Collections.Generic;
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
/// U438: a backup that runs every hour has thousands of runs in its activity
/// and thousands of revisions to mount. Both windows built every row before
/// showing any, on the window's own thread. Now only the rows in sight are
/// built, and the end of the list is still reached by scrolling.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S155_LongListsOpenAtOnce : ScenarioBase
{
    protected override string ScenarioName => "S155-long-lists-open-at-once";
    [AvaloniaFact] public async Task Run_S155() => await Run();

    private const int Hours = 2_000;

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var now = DateTime.UtcNow;
        var backup = new Backup { Name = "local_c", SourcePaths = { @"C:\Users\me\Documents" } };
        var runs = Enumerable.Range(0, Hours).Select(i => new RunRecord
        {
            BackupId = backup.Id, BackupName = backup.Name, Kind = RunKind.Backup, Status = BackupRunStatus.Success,
            StartedUtc = now.AddHours(-i).AddMinutes(-2), EndedUtc = now.AddHours(-i), Summary = i == Hours - 1 ? "The first run" : "Completed in 2m",
        }).ToList();
        var history = new BackupHistoryWindow { DataContext = new BackupHistoryViewModel(backup, runs, checks: false), Width = 800, Height = 600 };
        ctx.Driver.Show(history);
        await ctx.Driver.PumpAsync(200);
        Assert.Equal(Hours, ((BackupHistoryViewModel)history.DataContext!).Rows.Count);
        int Rows() => history.GetVisualDescendants().OfType<Border>().Count(b => b.Classes.Contains("history-row"));
        Assert.InRange(Rows(), 3, 40);
        ctx.Snapshot(history, "activity-of-2000-runs", "The activity of a backup with 2,000 runs: the newest first, with a scroll bar for the rest.");
        await ScrollToEnd(ctx, history);
        Assert.Contains(history.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "The first run");
        Assert.InRange(Rows(), 3, 40);
        history.Close();

        var revisions = Enumerable.Range(0, Hours).Select(i => new RevisionSummary(Hours - i, now.AddHours(-i), 100, 1_000_000) { SnapshotId = "snapshot-" + i }).ToList();
        var picker = new MountRevisionPickerWindow(new MountRevisionPickerViewModel(backup, (_, _) => Task.FromResult<IReadOnlyList<RevisionSummary>>(revisions)));
        ctx.Driver.Show(picker);
        var model = (MountRevisionPickerViewModel)picker.DataContext!;
        for (var i = 0; i < 50 && !model.ShowList; i++) await ctx.Driver.PumpAsync(50);
        await ctx.Driver.PumpAsync(200);
        int Boxes() => picker.GetVisualDescendants().OfType<CheckBox>().Count(b => b.DataContext is MountRevisionRow);
        Assert.InRange(Boxes(), 3, 60);
        await ScrollToEnd(ctx, picker);
        Assert.Contains(picker.GetVisualDescendants().OfType<CheckBox>(), b => b.IsEffectivelyVisible && ReferenceEquals(b.DataContext, model.Groups[^1].Rows[^1]));
        Assert.InRange(Boxes(), 3, 60);
        ctx.Snapshot(picker, "the-oldest-of-2000-revisions", "The revisions to mount, scrolled to the oldest of 2,000.");
        picker.Close();
    }

    /// <summary>Rows not built yet have an estimated height, so the end moves
    /// as it is approached: scroll until it no longer does.</summary>
    private static async Task ScrollToEnd(ScenarioContext ctx, Window window)
    {
        var scroll = window.GetVisualDescendants().OfType<ScrollViewer>().Where(s => s.IsEffectivelyVisible).MaxBy(s => s.Extent.Height)!;
        for (var i = 0; i < 20; i++)
        {
            var before = scroll.Offset.Y;
            scroll.ScrollToEnd();
            await ctx.Driver.PumpAsync(60);
            if (i > 2 && Math.Abs(scroll.Offset.Y - before) < 1) return;
        }
    }
}
