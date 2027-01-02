using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>
/// U468 with the real restic: with App caches and temporary files ticked, a
/// folder marked by a CACHEDIR.TAG file is left out but for the mark; the
/// editor says so first among the group's rules, Left out names it, and the
/// box unticked in the editor and saved, the next backup holds it all. Each
/// time the files Backspace lists and measures are the ones restic backed up.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E93_MarkedCachesFollowTheirBox(ITestOutputHelper output) : BackupE2EBase(output)
{
    protected override string ScenarioName => "E93-marked-caches-follow-their-box";

    [AvaloniaFact] public async Task Run_E93() => await Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        var source = MarkedCachesTests.Tree(Directory.CreateDirectory(Path.Combine(ctx.SourcesDir, "models")).FullName);
        var dest = new Destination
        {
            Name = "Local", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("caches"),
            Encrypted = true, StoragePasswordRef = ServiceLocator.Secrets.PutNew("e93", $"e93-{Guid.NewGuid():N}"),
        };
        var backup = new Backup
        {
            Name = "Models (E93)", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            CheckSchedule = new BackupSchedule(), PruneSchedule = new BackupSchedule(), Threads = 2,
            FiltersText = MarkedCachesTests.Ticked(source),
            Targets = { new BackupTarget { DestinationId = dest.Id, StorageName = "default" } },
        };
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });
        var view = new BackupsView { DataContext = new BackupsViewModel() };
        ctx.Driver.Show(new Window { Width = 1100, Height = 760, Content = view });

        async Task<string[]> BackUp()
        {
            var saved = ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id);
            var run = await RunBackupViaUiAsync(ctx, saved, view, CancellationToken.None);
            Assert.True(run.Status == BackupRunStatus.Success, run.Summary + " | " + string.Join(" | ", run.Errors));
            var revision = (await ServiceLocator.Revisions.ListRevisionsAsync(saved, source, dest, "default", CancellationToken.None)).MaxBy(r => r.Number)!;
            var held = (await ServiceLocator.Revisions.ListFilesAsync(saved, source, dest, "default", revision.Number, CancellationToken.None))
                .Select(f => SnapshotPaths.Slashes(f.Path)).Order(StringComparer.Ordinal).ToArray();
            var rules = SourceSizeRules.For(saved, source);
            Assert.Equal(held, ChangePlan.List(source, rules, TimeSpan.FromMinutes(1), CancellationToken.None)!.Select(f => f.Path).Order(StringComparer.Ordinal));
            Assert.Equal(held.Length, (await new SourceSizeProbe().GetOrComputeAsync(source, CancellationToken.None, rules: rules)).FileCount);
            return held;
        }

        // ---- ticked ----
        var first = await BackUp();
        Assert.Contains("hub/CACHEDIR.TAG", first);
        Assert.DoesNotContain("hub/model.bin", first);
        Assert.DoesNotContain("hub/inner/CACHEDIR.TAG", first);
        Assert.Contains("fake/kept.txt", first); // a tag without the signature marks nothing

        var editor = new BackupEditorWindow(ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id), isNew: false) { Width = 1100, Height = 900 };
        ctx.Driver.Show(editor);
        var vm = (BackupEditorViewModel)editor.DataContext!;
        editor.ShowFilterSuggestions();
        await ctx.Driver.PumpAsync(200);
        var box = editor.FindControl<CheckBox>("CachesGroup")!;
        Assert.True(box.IsChecked);
        var toggle = ((Avalonia.Visual)box.Parent!.Parent!).GetVisualDescendants().OfType<ToggleButton>().Single(t => t.Classes.Contains("rules-toggle"));
        Assert.Equal($"Show its {vm.CachesState.Rules.Count + 1} rules", vm.CachesState.RulesShowText); // the special rule counts
        toggle.IsChecked = true;
        await ctx.Driver.PumpAsync(100);
        var special = editor.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "SpecialRule" && p.IsEffectivelyVisible);
        var patterns = ((Avalonia.Visual)special.Parent!).GetVisualDescendants().OfType<SelectableTextBlock>().Single();
        Assert.True(special.TranslatePoint(default, editor)!.Value.Y < patterns.TranslatePoint(default, editor)!.Value.Y);
        box.BringIntoView(); await ctx.Driver.PumpAsync(50);
        ctx.Snapshot(editor, "special-rule-first",
            "Edit > Filters > Recommended: App caches and temporary files is ticked and its rules are open. First, above the patterns, 'Special rule: folders marked as caches' says what a CACHEDIR.TAG file does and that only unticking the group backs such folders up.");

        editor.FindControl<TabControl>("FiltersSubTabs")!.SelectedItem = editor.FindControl<TabItem>("AdvancedFiltersTab");
        editor.FindControl<TabControl>("AdvancedSubTabs")!.SelectedItem = editor.FindControl<TabItem>("LeftOutTab");
        await vm.RunLeftOutCommand.ExecuteAsync(null);
        await ctx.Driver.PumpAsync(150);
        Assert.Contains(editor.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "folders marked as caches (CACHEDIR.TAG)");
        Assert.DoesNotContain(editor.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Content as string == "Keep this");
        ctx.Snapshot(editor, "left-out-names-it",
            "Filters > Advanced > Left out: the marked folder models\\hub is one row with its 4 files, left out by 'folders marked as caches (CACHEDIR.TAG)', without a Keep this button (an exception can't bring it back).");
        vm.HighlightRuleCommand.Execute(vm.LeftOutRows.OfType<LeftOutRow>().Single().Rule);
        Assert.Equal(RecommendedFilters.CachesHeading, vm.FiltersText.Split('\n')[vm.HighlightedRuleLine].Trim());

        // ---- unticked, saved ----
        vm.RecExcludeCachesAndJunk = false;
        ServiceLocator.Config.Update(c => c.Backups.Single(b => b.Id == backup.Id).FiltersText = vm.FiltersText);
        editor.Close();
        var second = await BackUp();
        Assert.Contains("hub/model.bin", second);
        Assert.Contains("hub/inner/model.bin", second);
        Assert.Equal(9, second.Length);

        // ---- Easy mode: the same size beside the source, before anything is saved ----
        // Opened on an existing backup it said "Estimating size…" for good.
        var easy = new OnboardingViewModel(ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id));
        var chip = easy.SourceChips.Single();
        easy.ApplyRecommendedExclusions = false;
        Assert.True(ctx.Driver.WaitFor(() => chip.SizeReady && chip.SizeLabel.Contains("9 files"), 20_000), chip.SizeLabel);
        easy.Working.FiltersText = ""; // as in a new backup: "Skip junk for me" writes its rules on Save
        easy.ApplyRecommendedExclusions = true;
        var written = OnboardingViewModel.EasyFilters(new Backup { SourcePaths = { source } }, skipJunk: true);
        Assert.True(ctx.Driver.WaitFor(() => chip.SizeReady && chip.SizeLabel.Contains("5 files"), 20_000), chip.SizeLabel + " | "
            + string.Join(" ; ", LeftOutAnalyzer.Analyze(new LeftOutRequest([source], written, null, false), new LeftOutCounters(), CancellationToken.None).Items.Select(i => i.Path + " by " + i.Rule)));
    }
}
