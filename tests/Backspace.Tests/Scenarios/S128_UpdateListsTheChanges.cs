using System;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using Backspace.Tests.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U311 (owner, 5 December 2026): "When i updated it didn't show the changes
/// as usual but just a link to the full release notes". An update published
/// with RELEASE-NOTES.md lists its changes in Settings › App updates; the
/// notes GitHub generated for 1.1.85 to 1.1.87 (a "Full Changelog" link) did not.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S128_UpdateListsTheChanges : ScenarioBase
{
    protected override string ScenarioName => "S128-update-lists-the-changes";
    [AvaloniaFact] public Task Run_S128() => Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        if (!OperatingSystem.IsWindows()) ctx.Skip("Windows only: Windows updates");
        App.QuitRequested = false;
        var notes = ReleaseNotesTests.Published();

        // Before: what 1.1.87 was published with.
        var before = await Offer(ctx, "**Full Changelog**: https://github.com/backspace-backup/backspace/compare/v1.1.86...v1.1.87", "v1.1.87",
            "before-only-a-link", "Before (1.1.87's published notes): under Update to 1.1.87, only a 'Full Changelog' link, no change listed.");
        Assert.DoesNotContain("- **", before);

        // After: the notes file published with the release, whichever version it starts with.
        var version = System.Text.RegularExpressions.Regex.Match(notes, @"^## What's new in (\d+\.\d+\.\d+)").Groups[1].Value;
        Assert.NotEmpty(version);
        var after = await Offer(ctx, notes, "v" + version, "after-changes-listed",
            $"After: under Update to {version}, 'What's new in {version}' with its changes, then 'From' each earlier version with theirs.");
        Assert.StartsWith("## What's new in " + version, after);
        Assert.Contains("### From ", after);   // each earlier version kept in the notes (U377 cut them to the latest few)
        Assert.Contains("- **", after);
    }

    private static async Task<string> Offer(ScenarioContext ctx, string body, string tag, string shot, string caption)
    {
        using var http = new HttpClient(new WindowsUpdateTests.ReplyHandler(WindowsUpdateTests.ReleaseJson(tag: tag, body: body)));
        using var updates = new WindowsUpdateViewModel(http, _ => throw new Exception("No restart expected"), true);
        using var settings = new SettingsViewModel(updates);
        var view = new SettingsView { DataContext = settings };
        var window = ctx.Driver.Show(new Window { Width = 920, Height = 1900, Content = view, RequestedThemeVariant = ThemeVariant.Light });
        await ctx.Driver.PumpAsync(200);
        updates.CheckNowCommand.Execute(null);
        for (var i = 0; i < 100 && updates.IsBusy; i++) await ctx.Driver.PumpAsync(50);
        Assert.True(updates.HasUpdate);
        // App updates is the last card: scroll to the end so its notes show.
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(view).OfType<ScrollViewer>().First().ScrollToEnd();
        await ctx.Driver.PumpAsync(300);
        ctx.Snapshot(window, shot, caption);
        var shown = updates.Notes;
        window.Close();
        Dispatcher.UIThread.RunJobs();
        return shown;
    }
}
