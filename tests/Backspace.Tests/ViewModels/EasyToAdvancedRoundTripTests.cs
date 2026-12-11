using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>U370: only looking at a backup in Advanced, from the Easy steps,
/// changes none of its settings. "Keep this backup's lists up to date
/// automatically" was turned off by the click on Advanced alone.</summary>
public class EasyToAdvancedRoundTripTests
{
    private static Backup EasyBackup(string source, Destination dest)
    {
        var b = new Backup
        {
            Name = "Documents", SnapshotIdSeed = "Documents", SourcePaths = { source }, LastEditMode = BackupEditMode.Easy,
            AutoApplyRecommendations = true, UseVss = false, VssDisabledAcknowledged = true,
            Targets = { new BackupTarget { DestinationId = dest.Id, StorageName = "target-" + dest.Id[..8] } },
        };
        BackupMaintenanceDefaults.ApplyTo(b);
        b.Schedule.Frequency = ScheduleFrequency.Daily;
        b.FiltersText = OnboardingViewModel.EasyFilters(b, skipJunk: true);
        return b;
    }

    private static Backup Clone(Backup b) => JsonSerializer.Deserialize<Backup>(JsonSerializer.Serialize(b))!;

    /// <summary>Each setting that differs, by its JSON path.</summary>
    private static List<string> Differences(Backup a, Backup b, params string[] ignored)
    {
        var diffs = new List<string>();
        void Walk(JsonNode? x, JsonNode? y, string path)
        {
            if (ignored.Contains(path)) return;
            if (x is JsonObject ox && y is JsonObject oy)
            {
                foreach (var key in ox.Select(p => p.Key).Union(oy.Select(p => p.Key)))
                    Walk(ox[key], oy[key], path.Length == 0 ? key : path + "." + key);
                return;
            }
            if (!JsonNode.DeepEquals(x, y)) diffs.Add($"{path}: {x?.ToJsonString()} → {y?.ToJsonString()}");
        }
        Walk(JsonSerializer.SerializeToNode(a), JsonSerializer.SerializeToNode(b), "");
        return diffs;
    }

    private static (Destination Dest, string Source) Setup()
    {
        if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
        var dest = new Destination { Name = "Local", Kind = DestinationKind.LocalFolder, PathOrSubpath = System.IO.Path.GetTempPath() };
        ServiceLocator.Config.Update(c => { c.Backups.Clear(); c.Destinations.Clear(); c.Destinations.Add(dest); });
        return (dest, System.IO.Path.Combine(System.IO.Path.GetTempPath(), "u370-documents"));
    }

    [Fact]
    public void Advanced_from_the_Easy_steps_changes_no_setting_when_saved_untouched()
    {
        var (dest, source) = Setup();
        var original = EasyBackup(source, dest);
        ServiceLocator.Config.Update(c => c.Backups.Add(Clone(original)));
        var easy = new OnboardingViewModel(Clone(original));
        var snapshot = easy.BuildSnapshot();
        using var editor = new BackupEditorViewModel(snapshot, isNew: false, openedFromEasy: true);
        Assert.True(editor.AutoApplyRecommendations);
        var saved = editor.CommitToWorking();
        Assert.NotNull(saved);
        // The edit mode is remembered on purpose; nothing else may change.
        Assert.Empty(Differences(original, saved!, "LastEditMode"));
    }

    [Fact]
    public void Advanced_opened_directly_changes_no_setting_when_saved_untouched()
    {
        var (dest, source) = Setup();
        var original = EasyBackup(source, dest);
        ServiceLocator.Config.Update(c => c.Backups.Add(Clone(original)));
        using var editor = new BackupEditorViewModel(Clone(original), isNew: false);
        var saved = editor.CommitToWorking();
        Assert.NotNull(saved);
        Assert.Empty(Differences(original, saved!, "LastEditMode"));
    }

    [Fact]
    public void Back_to_Easy_from_Advanced_changes_no_setting()
    {
        var (dest, source) = Setup();
        var original = EasyBackup(source, dest);
        ServiceLocator.Config.Update(c => c.Backups.Add(Clone(original)));
        using var editor = new BackupEditorViewModel(Clone(original), isNew: false, openedFromEasy: true);
        var easy = new OnboardingViewModel(editor.BuildSnapshot());
        var snapshot = easy.BuildSnapshot();
        Assert.Empty(Differences(original, snapshot, "LastEditMode"));
        Assert.Equal(original.FiltersText, OnboardingViewModel.EasyFilters(snapshot, skipJunk: true));
    }

    [Fact]
    public void Only_a_hand_edit_inside_the_recommended_block_turns_automatic_updates_off()
    {
        var (dest, source) = Setup();
        var original = EasyBackup(source, dest);
        using var editor = new BackupEditorViewModel(Clone(original), isNew: false, openedFromEasy: true);
        var before = editor.FiltersText;
        editor.RecExcludeCachesAndJunk = !editor.RecExcludeCachesAndJunk;
        Assert.True(editor.AutoApplyRecommendations);
        editor.RecExcludeCachesAndJunk = !editor.RecExcludeCachesAndJunk;
        // Rules of its own above and below the block: updates never touch them.
        editor.FiltersText = "*.bak\n" + before + "\n*.old\n";
        Assert.True(editor.AutoApplyRecommendations);
        var rules = Backspace.Services.RecommendedFilters.BlockRules(before);
        Assert.NotEmpty(rules);
        var edited = string.Join("\n", before.Replace("\r\n", "\n").Split('\n').Where(l => l.Trim() != rules[0]));
        editor.FiltersText = edited;
        Assert.False(editor.AutoApplyRecommendations);
        editor.FiltersText = before;
        Assert.True(editor.AutoApplyRecommendations);
        editor.FiltersText = edited;
        Assert.False(editor.AutoApplyRecommendations);
        editor.AutoApplyRecommendations = true; // ticked again by the person
        editor.FiltersText = "*.bak\n" + edited;
        Assert.True(editor.AutoApplyRecommendations);
        Assert.True(editor.CommitToWorking()!.AutoApplyRecommendations);
    }
}
