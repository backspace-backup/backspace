using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U468 (owner, 1 January 2027): folders marked as caches by a CACHEDIR.TAG
/// file follow the App caches and temporary files box. Ticked, restic gets
/// --exclude-caches and every figure leaves them out; unticked, neither. E93
/// compares the same figures with what the real restic backs up.
/// </summary>
public sealed class MarkedCachesTests
{
    internal const string Mark = "Signature: 8a477f597d28d172789f06886806bc55\n# a cache";

    internal static string Ticked(string source) => RecommendedFilters.WithGroup("", RecommendedFilters.Group.CachesAndJunk, true, [source]);
    /// <summary>A recommended block without the group: another one is ticked.</summary>
    internal static string Unticked(string source) => RecommendedFilters.WithGroup("", RecommendedFilters.Group.Essentials, true, [source]);

    /// <summary>1,111 bytes outside caches with the marks' own, 60,000 in them.</summary>
    internal static string Tree(string source)
    {
        void Put(string path, int bytes, string? text = null)
        {
            var full = Path.Combine(source, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            if (text is null) File.WriteAllBytes(full, new byte[bytes]); else File.WriteAllText(full, text);
        }
        Put("keep.txt", 1_000);
        Put("hub/CACHEDIR.TAG", 0, Mark);
        Put("hub/model.bin", 10_000);
        Put("hub/deep/er/model.bin", 20_000);
        Put("hub/inner/CACHEDIR.TAG", 0, Mark);
        Put("hub/inner/model.bin", 30_000);
        Put("hub2/near.txt", 11); // the name only starts the same
        Put("fake/CACHEDIR.TAG", 0, "not the signature");
        Put("fake/kept.txt", 100);
        return source;
    }

    private static readonly string[] Outside = ["fake/CACHEDIR.TAG", "fake/kept.txt", "hub/CACHEDIR.TAG", "hub2/near.txt", "keep.txt"];
    private static readonly string[] InCaches = ["hub/deep/er/model.bin", "hub/inner/CACHEDIR.TAG", "hub/inner/model.bin", "hub/model.bin"];

    [Fact]
    public void Restic_gets_the_option_only_with_the_box_ticked()
    {
        foreach (var (filters, passed) in new[] { (Ticked(@"D:\x"), true), (Unticked(@"D:\x"), false), ("", false), ("*.tmp", false) })
        {
            var backup = new Backup { Id = "b", FiltersText = filters };
            Assert.Equal(passed, ResticEngine.BackupTrailing(backup, "p", null).Contains("--exclude-caches"));
            Assert.Equal(passed, ResticEngine.SetupLines(backup, @"D:\x", new Destination { Name = "d" }, null).Any(l => l.Contains("CACHEDIR.TAG")));
        }
        // As the group's own box: unticked and ticked again.
        var again = RecommendedFilters.WithGroup(Ticked(@"D:\x"), RecommendedFilters.Group.CachesAndJunk, false, [@"D:\x"]);
        Assert.False(MarkedCaches.AreLeftOut(again));
        Assert.DoesNotContain("CACHEDIR.TAG", again);
        // Rules saved by 1.28.8, without the line that names it, count as ticked.
        var earlier = Ticked(@"D:\x").Replace(RecommendedFilters.MarkedCachesNote + "\n", "");
        Assert.DoesNotContain("CACHEDIR.TAG", earlier);
        Assert.True(MarkedCaches.AreLeftOut(earlier));
    }

    [Fact]
    public async Task Every_figure_follows_the_box()
    {
        using var ws = new TempWorkspace("marked-caches");
        var source = Tree(ws.Sub("src"));
        var tags = 2 * Mark.Length + "not the signature".Length;
        foreach (var leftOut in new[] { true, false })
        {
            var filters = leftOut ? Ticked(source) : Unticked(source);
            var rules = new SourceSizeRules(filters, false);
            var kept = leftOut ? Outside : [.. Outside, .. InCaches];
            var bytes = 1_111 + tags - (leftOut ? Mark.Length : 0) + (leftOut ? 0 : 60_000);

            // What a backup is measured against as it runs.
            var listed = ChangePlan.List(source, rules, TimeSpan.FromMinutes(1), CancellationToken.None)!;
            Assert.Equal(kept.Order(StringComparer.Ordinal), listed.Select(f => f.Path).Order(StringComparer.Ordinal));
            // The size beside the source, in the app and in the background service.
            var size = await new SourceSizeProbe().GetOrComputeAsync(source, CancellationToken.None, rules: rules);
            Assert.Equal((bytes, kept.Length), (size.Bytes, (int)size.FileCount));
            var service = new SizeEstimateCache(ws.Sub("sizes")).CountOrReuse(source, rules, TimeSpan.Zero, TimeSpan.FromMinutes(1), CancellationToken.None)!;
            Assert.Equal((bytes, kept.Length), (service.Bytes, (int)service.Files));
            // "You're saving …" under the groups.
            var saving = await new SavingsEstimator().ComputeAsync([source], RecommendedFilters.BlockText(filters), CancellationToken.None);
            Assert.Equal(leftOut ? 60_000 + Mark.Length : 0, saving.ExcludedBytes);
            // A suggested rule's effect: nothing where its files are left out already.
            var effect = (await new SavingsEstimator().MeasureChangesAsync([source], filters, [("model.bin", true)], CancellationToken.None)).Changes.Single();
            Assert.Equal(leftOut ? (0L, 0L) : (3L, 60_000L), (effect.Files, effect.Bytes));
            // The restore check: what the backup leaves out isn't missing from it.
            var missing = BackupVerifier.FindMissingSnapshotFiles(new Backup { FiltersText = filters }, source, [], DateTime.UtcNow.AddMinutes(1), CancellationToken.None);
            Assert.Equal(kept.Order(StringComparer.Ordinal), missing.Select(m => m.Path).Order(StringComparer.Ordinal));
        }
        // A count made with one setting is never shown for the other, nor one made before it existed.
        Assert.StartsWith("am", new SourceSizeRules(Ticked(source), false).Key);
        Assert.StartsWith("at", new SourceSizeRules(Unticked(source), false).Key);
    }

    /// <summary>A backup made with the box ticked, then unticked: what that
    /// snapshot left out on purpose is not reported as missing from it; a file
    /// missing beside others of the folder is.</summary>
    [Fact]
    public void A_snapshot_made_before_the_box_was_unticked_is_not_incomplete()
    {
        using var ws = new TempWorkspace("marked-caches-before");
        var source = Tree(ws.Sub("src"));
        List<string> Missing(IEnumerable<string> held) => BackupVerifier.FindMissingSnapshotFiles(new Backup { FiltersText = Unticked(source) }, source,
            held.Select(p => new RevisionFile(p, 1, DateTime.UtcNow)).ToList(), DateTime.UtcNow.AddMinutes(1), CancellationToken.None).Select(m => m.Path).ToList();
        Assert.Empty(Missing(Outside));
        Assert.Equal(["hub/model.bin"], Missing(Outside.Concat(InCaches).Except(["hub/model.bin"])));
    }

    [Fact]
    public void Left_out_shows_a_marked_folder_as_one_row_and_compares_it_with_the_saved_rules()
    {
        using var ws = new TempWorkspace("marked-caches-left-out");
        var source = Tree(ws.Sub("src"));
        LeftOutResult Run(string filters, string? saved = null)
            => LeftOutAnalyzer.Analyze(new LeftOutRequest([source], filters, saved, false), new LeftOutCounters(), CancellationToken.None);

        var ticked = Run(Ticked(source), saved: Unticked(source));
        var row = Assert.Single(ticked.Items);
        Assert.Equal((Path.Combine(source, "hub"), 4L, 60_000L + Mark.Length), (row.Path, row.Files, row.Bytes));
        Assert.Equal(MarkedCaches.Rule, row.Rule);
        Assert.True(row.IsNew);
        Assert.Equal(MarkedCaches.Rule, Assert.Single(ticked.ByRule).Rule);
        var shown = new LeftOutRow(row, "hub");
        Assert.Equal("folders marked as caches (CACHEDIR.TAG)", shown.Rule.Shown);
        Assert.False(shown.CanKeep); // an exception could not bring it back

        var unticked = Run(Unticked(source), saved: Ticked(source));
        Assert.Empty(unticked.Items);
        var back = Assert.Single(unticked.BackIn);
        Assert.Equal((Path.Combine(source, "hub"), 4L, 60_000L + Mark.Length), (back.Path, back.Files, back.Bytes));
    }

    [Fact]
    public void Restics_own_cache_is_left_out_with_or_without_the_box()
    {
        using var ws = new TempWorkspace("restic-cache");
        var source = ws.Sub("src");
        var cache = Directory.CreateDirectory(Path.Combine(source, "restic")).FullName;
        File.WriteAllText(Path.Combine(cache, "CACHEDIR.TAG"), Mark);
        File.WriteAllText(Path.Combine(cache, "index"), "x");
        File.WriteAllText(Path.Combine(source, "keep.txt"), "x");
        var before = Environment.GetEnvironmentVariable("RESTIC_CACHE_DIR");
        try
        {
            Environment.SetEnvironmentVariable("RESTIC_CACHE_DIR", cache);
            foreach (var filters in new[] { Ticked(source), Unticked(source) })
                Assert.Equal("keep.txt", Assert.Single(ChangePlan.List(source, new SourceSizeRules(filters, false), TimeSpan.FromMinutes(1), CancellationToken.None)!).Path);
        }
        finally { Environment.SetEnvironmentVariable("RESTIC_CACHE_DIR", before); }
    }

    /// <summary>A restic upgrade can't go by without what it leaves out being
    /// compared with the release before (engine/restic/check-exclusions.ps1).</summary>
    [Fact]
    public void The_bundled_restics_exclusions_were_checked()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Backspace"))) dir = dir.Parent;
        JsonNode Read(params string[] path) => JsonNode.Parse(File.ReadAllText(Path.Combine([dir!.FullName, .. path])))!;
        var approved = Read("engine", "restic", "exclusions-approved.json");
        Assert.True((string?)approved["restic"] == (string?)Read("src", "Backspace", "engine-versions.json")["restic"],
            "restic was upgraded: run engine/restic/check-exclusions.ps1. If what it leaves out changed, the owner must approve it first.");
        Assert.Equal(5, approved["fingerprints"]!.AsObject().Count);
        Assert.False(string.IsNullOrWhiteSpace((string?)approved["approvedBy"]));
        Assert.Contains("check-exclusions.ps1", File.ReadAllText(Path.Combine(dir!.FullName, "engine", "restic", "build.ps1")));
    }
}
