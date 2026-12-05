using System;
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
/// U309 (owner, 5 December 2026): "Add Boot, WebCache, and top-level TEMP
/// and Logs". A backup of C:\ saved with the earlier list is offered the four
/// new rules in Filters → Recommended, ticked; using them adds exactly those.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S127_NewRecommendedExclusions : ScenarioBase
{
    protected override string ScenarioName => "S127-new-recommended-exclusions";
    [AvaloniaFact] public Task Run_S127() => Run();

    private static readonly string[] Added =
    {
        "?:/Boot/", "?:/TEMP/", "?:/Logs/", "?:/Users/*/AppData/Local/Microsoft/Windows/WebCache/",
    };

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        if (!OperatingSystem.IsWindows()) ctx.Skip("Windows only: drive and AppData rules");
        string[] sources = { @"C:\" };
        // The rules as 1.1.86 saved them: today's block without the four.
        var current = RecommendedFilters.RenderBlock(true, true, Array.Empty<RecommendedFilters.CloudSyncFolder>(), sources).Replace("\r\n", "\n");
        foreach (var rule in Added) Assert.Contains("\n" + rule + "\n", current + "\n");
        var before = string.Join("\n", current.Split('\n').Where(l => !Added.Contains(l.Trim())));
        var backup = new Backup { Name = "local_c", FiltersText = before };
        backup.SourcePaths.AddRange(sources);

        var vm = new BackupEditorViewModel(backup, isNew: false);
        Assert.True(vm.HasRecommendationUpdate);
        Assert.Equal(Added.OrderBy(p => p), vm.RecommendedAdditions.Select(c => c.Pattern).OrderBy(p => p));
        Assert.All(vm.RecommendedAdditions, c => Assert.True(c.IsSelected));
        Assert.Empty(vm.RecommendedRemovals);

        var win = new BackupEditorWindow { DataContext = vm, Width = 1000, Height = 900 };
        ctx.Driver.Show(win);
        Assert.True(ctx.Driver.WaitFor(() => win.GetVisualDescendants().OfType<TabControl>().Any()));
        win.GetVisualDescendants().OfType<TabControl>().First(t => t.Classes.Contains("editor-tabs")).SelectedIndex = 2;
        await ctx.Driver.PumpAsync(300);
        ctx.Snapshot(win, "four new rules offered",
            "Edit «local_c» (C:\\) › Filters › Recommended: under 'New filter suggestions', To add (4), all ticked: ?:/Boot/, ?:/TEMP/, ?:/Logs/ and AppData/Local/Microsoft/Windows/WebCache/, with 'Use ticked suggestions'.");

        win.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "Use ticked suggestions").Command!.Execute(null);
        await ctx.Driver.PumpAsync(200);
        Assert.False(vm.HasRecommendationUpdate);
        var after = vm.FiltersText!.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).ToList();
        foreach (var rule in Added) Assert.Contains(rule, after);
        // Nothing else changed.
        Assert.Equal(before.Split('\n').Count(l => l.Trim().Length > 0) + Added.Length, after.Count(l => l.Length > 0));
        win.Close();
    }
}
