using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U175 step 3: snapshot lists, folder listings, the mounted drive's reads and
/// every restore run restic directly. Real restic, a real repository. It guarantees: newest first,
/// source-relative paths, only the requested files promoted, an original kept
/// through an error or a cancel, and nothing restored is an error.
/// </summary>
public sealed class DirectReadAndRestoreTests(ITestOutputHelper output)
{
    /// <summary>Four files, one with brackets, one with an accent in a
    /// folder beside an empty folder, and the name the pattern
    /// <c>selected[draft].txt</c> matches unless its bracket is escaped.</summary>
    private static void Files(string source, int bigMiB = 0)
    {
        File.WriteAllText(Path.Combine(source, "kept.txt"), "kept");
        Directory.CreateDirectory(Path.Combine(source, "nested", "empty"));
        File.WriteAllText(Path.Combine(source, "nested", "café [1].txt"), "unicode and brackets");
        File.WriteAllText(Path.Combine(source, "selected[draft].txt"), "selected snapshot");
        File.WriteAllText(Path.Combine(source, "selectedd.txt"), "overmatch in the snapshot");
        if (bigMiB > 0) File.WriteAllBytes(Path.Combine(source, "big.bin"), RandomNumberGenerator.GetBytes(bigMiB << 20));
    }

    private static readonly string[] AllFiles = ["kept.txt", "nested/café [1].txt", "selected[draft].txt", "selectedd.txt"];

    private static Task<IReadOnlyList<RevisionSummary>> List(ResticRig rig) =>
        rig.Engine.ListSnapshotsAsync(rig.Backup, rig.Source, rig.Destination, "default", TestContext.Current.CancellationToken);

    private static Task<ResticEngine.ResolvedSnapshot> Resolve(ResticRig rig, string? id) =>
        rig.Engine.ResolveSnapshotIdAsync(rig.Backup, rig.Source, rig.Destination, "default", 1, TestContext.Current.CancellationToken, id);

    private static Task<RestoreOpResult> Restore(ResticRig rig, string target, string[] includes, string[]? leaves = null,
        string? snapshot = null, CancellationToken ct = default, Action<RestoreProgressUpdate>? progress = null) =>
        rig.Engine.RestoreFilesAsync(rig.Backup, rig.Source, rig.Destination, "default", 1, includes, target, progress, ct,
            expectedLeaves: leaves, expectedSnapshotId: snapshot);

    private static bool IsList((ResticCommand Command, ResticResult Result) c) =>
        c.Command.Arguments.SequenceEqual(["snapshots", "--json", "--no-lock"]);

    /// <summary>U463: files of a Mac's backup chosen one by one on Windows,
    /// one with a name Windows can't have: it stopped the whole restore.</summary>
    [Fact]
    public async Task A_name_Windows_cannot_have_does_not_stop_the_other_files_chosen()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Such names are ordinary elsewhere.");
        await using var rig = new ResticRig("impossible-name", source => Files(source));
        await rig.BackUpAsync(TestContext.Current.CancellationToken);
        var target = rig.Workspace.Sub("target");
        var some = await Restore(rig, target, ["/kept.txt", "/Meeting 10:30.txt", "/Art/Icon\r"], ["kept.txt", "Meeting 10:30.txt", "Art/Icon\r"]);
        Assert.Equal(RestoreTerminalStatus.Warning, some.Status);
        Assert.Equal((3, 1), (some.TotalFiles, some.FilesRestored));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(target, "kept.txt")));
        Assert.Equal(["Art/Icon\r", "Meeting 10:30.txt"], some.NotWritten.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(@"Restored 1 file. 2 could not be restored: Meeting 10:30.txt, Art\Icon. Reason: Windows does not allow a colon, a backslash or a line break in a name. Anything already there was left as it is.", some.ErrorMessage);
        output.WriteLine(some.ErrorMessage);
        // Without the list of files, as a choice of folders is restored.
        Assert.Equal(1, (await Restore(rig, rig.Workspace.Sub("folders"), ["/nested", "/Notes: old"])).FilesRestored);
        // Nothing else was chosen: an error that says why.
        var none = await Restore(rig, rig.Workspace.Sub("none"), ["/Meeting 10:30.txt"]);
        Assert.Equal((RestoreTerminalStatus.Error, 0), (none.Status, none.FilesRestored));
        Assert.Contains(ResticEngine.NameNotHere, none.ErrorMessage);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Restore(rig, rig.Workspace.Sub("out"), ["/kept.txt", "/../a:b.txt"]));
    }

    /// <summary>U463: the folder of a Mac's backup restored on Windows.
    /// Windows takes "Meeting 10:30.txt" for a hidden stream of "Meeting 10":
    /// an empty file of that name replaced a real one, and it said Success.</summary>
    [Theory]
    [InlineData("", "Meeting 10:30.txt")]
    [InlineData("/Docs", "Meeting 10:30.txt")]
    [InlineData("/Docs", ":minutes.txt")] // restic refuses it, naming only its folder
    public async Task A_name_with_a_colon_in_a_restored_folder_replaces_no_other_file(string include, string name)
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Such names are ordinary elsewhere.");
        await using var rig = new ResticRig("colon", source => Files(source));
        await rig.BackUpAsync(TestContext.Current.CancellationToken); // makes the repository
        const string mac = "/Users/ann";
        rig.Backup.SourcePaths = [mac];
        await rig.ResticAsync("backup", "--stdin-from-command", "--stdin-filename", mac + "/Docs/" + name,
            "--tag", "plan:" + ResticEngine.MakePlanId(rig.Backup, mac, rig.Destination, "default"), "--tag", "created-by:" + ResticEngine.InstanceTag,
            "--", "cmd.exe", "/c", "echo minutes of the meeting");
        var target = rig.Workspace.Sub("target");
        var own = Path.Combine(Directory.CreateDirectory(Path.Combine(target, "Docs")).FullName, "Meeting 10");
        File.WriteAllText(own, "another file of the person's");
        var result = await rig.Engine.RestoreFilesAsync(rig.Backup, mac, rig.Destination, "default", 1, [include], target, null, TestContext.Current.CancellationToken);
        output.WriteLine($"{result.Status}: {result.ErrorMessage}");
        Assert.Equal("another file of the person's", File.ReadAllText(own));
        Assert.Equal(["Meeting 10"], Directory.GetFiles(Path.Combine(target, "Docs")).Select(Path.GetFileName));
        Assert.Equal((RestoreTerminalStatus.Error, 1, 0), (result.Status, result.TotalFiles, result.FilesRestored));
        Assert.Equal(("Docs/" + name, ResticEngine.NameNotHere), (Assert.Single(result.NotWritten).Key, result.NotWritten.Values.Single()));
        Assert.Contains($@"1 could not be restored: Docs\{name}.", result.ErrorMessage);
    }

    /// <summary>U463: a folder of a Mac or Linux backup with everything
    /// Windows can't have, beside ordinary files, restored whole: the others
    /// come back as they were, each of those is named with the reason, and a
    /// read-only one doesn't stop the restore.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Macs_folder_comes_back_on_Windows_without_the_names_it_cannot_have(bool streams)
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Such names are ordinary elsewhere.");
        await using var rig = new ResticRig("forged", source =>
        {
            Directory.CreateDirectory(Path.Combine(source, "Docs", "folder"));
            foreach (var name in new[] { "plain.txt", "Invoice 12", "invoice.pdf", "second.pdf", "alone.txt", "swap", "first.txt", "folder\\in.txt" })
                File.WriteAllText(Path.Combine(source, "Docs", name), "contents of " + name);
            File.SetLastWriteTimeUtc(Path.Combine(source, "Docs", "Invoice 12"), new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc));
        });
        var id = await rig.BackUpAsync(TestContext.Current.CancellationToken);
        const string mac = "/Users/ann";
        const int readOnly = 292; // 0444
        var changes = new Dictionary<string, (string, int?)>
        {
            ["Docs/swap"] = (@"dev\x2d.swap", null),
            ["Docs/first.txt"] = (":first.txt", null),
            ["Docs/folder"] = ("10:30", null),
        };
        if (streams)
        {
            changes["Docs/Invoice 12"] = ("Invoice 12", readOnly);
            changes["Docs/invoice.pdf"] = ("Invoice 12:2026.pdf", readOnly);
            changes["Docs/second.pdf"] = ("Invoice 12:2027.pdf", readOnly);
            changes["Docs/alone.txt"] = ("Notes 9:15.txt", readOnly);
        }
        await ForgedSnapshot.MakeAsync(rig, id, mac, changes);
        rig.Backup.SourcePaths = [mac];
        var refused = changes.Where(c => c.Value.Item1 != "Invoice 12").Select(c => "Docs/" + c.Value.Item1).Append("Docs/10:30/in.txt").Order(StringComparer.Ordinal).ToArray();
        string[] whole = streams ? ["Invoice 12", "plain.txt"] : ["Invoice 12", "alone.txt", "invoice.pdf", "plain.txt", "second.pdf"];
        foreach (var include in new[] { "", "/Docs" })
        {
            var target = rig.Workspace.Sub("target" + include.Length);
            var result = await rig.Engine.RestoreFilesAsync(rig.Backup, mac, rig.Destination, "default", 1, [include], target, null, TestContext.Current.CancellationToken);
            output.WriteLine($"{result.Status} {result.FilesRestored}/{result.TotalFiles}: {result.ErrorMessage}");
            var docs = Path.Combine(target, "Docs");
            Assert.Equal(whole, Directory.GetFiles(docs).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            foreach (var name in whole) Assert.Equal("contents of " + name, File.ReadAllText(Path.Combine(docs, name)));
            Assert.Equal(new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc), File.GetLastWriteTimeUtc(Path.Combine(docs, "Invoice 12")));
            Assert.Equal(streams, (File.GetAttributes(Path.Combine(docs, "Invoice 12")) & FileAttributes.ReadOnly) != 0);
            Assert.Equal((RestoreTerminalStatus.Warning, whole.Length), (result.Status, result.FilesRestored));
            Assert.Equal(refused, result.NotWritten.Keys.Order(StringComparer.Ordinal));
            Assert.All(result.NotWritten.Values, reason => Assert.Equal(ResticEngine.NameNotHere, reason));
            Assert.Contains($"{refused.Length} could not be restored: ", result.ErrorMessage);
            File.SetAttributes(Path.Combine(docs, "Invoice 12"), FileAttributes.Normal);
        }
    }

    /// <summary>U463: --restore with one --path mistyped answered success and
    /// named nothing.</summary>
    [Fact]
    public async Task A_path_the_revision_does_not_have_is_said()
    {
        await using var rig = new ResticRig("typo", source => Files(source));
        await rig.BackUpAsync(TestContext.Current.CancellationToken);
        var result = await Restore(rig, rig.Workspace.Sub("target"), ["/kept.txt", "/typo.txt", "/nested"]);
        Assert.Equal((RestoreTerminalStatus.Warning, 3, 2), (result.Status, result.TotalFiles, result.FilesRestored));
        Assert.Equal("Restored 2 files. 1 could not be restored: typo.txt. Reason: not in this revision. Anything already there was left as it is.", result.ErrorMessage);
        Assert.Equal(["typo.txt"], result.NotRestored);
        // All there: success, and nothing said.
        var all = await Restore(rig, rig.Workspace.Sub("all"), ["/kept.txt", "/nested"]);
        Assert.Equal((RestoreTerminalStatus.Success, 2, 2, (string?)null), (all.Status, all.TotalFiles, all.FilesRestored, all.ErrorMessage));
    }

    [Fact]
    public async Task Snapshots_files_folders_and_a_files_bytes_are_read_by_restic_alone()
    {
        await using var rig = new ResticRig("reads", source => Files(source));
        var first = await rig.BackUpAsync();
        File.WriteAllText(Path.Combine(rig.Source, "second.txt"), "added later");
        var second = await rig.BackUpAsync();
        rig.Commands.Clear();

        // Newest first, numbered from the oldest, with restic's file counts.
        var snapshots = await List(rig);
        Assert.Equal(new[] { second, first }, snapshots.Select(s => s.SnapshotId));
        Assert.Equal(new[] { 2, 1 }, snapshots.Select(s => s.Number));
        Assert.Equal(new[] { 5, 4 }, snapshots.Select(s => s.FileCount));
        // Backspace's snapshots, every plan's (U426), without a lock.
        var listing = Assert.Single(rig.Commands);
        Assert.True(IsList(listing));
        Assert.Equal(new[] { "--tag", "created-by:backspace" }, listing.Command.Trailing!);

        // The older snapshot's files: relative to the source, sorted, no
        // folders, not the later file.
        var files = await rig.Engine.ListSnapshotFilesAsync(rig.Backup, rig.Source, rig.Destination, "default", 1, default, first);
        Assert.Equal(AllFiles, files.Select(f => f.Path));
        Assert.Equal(4, files.Single(f => f.Path == "kept.txt").SizeBytes);
        Assert.Contains(await rig.Engine.ListSnapshotFilesAsync(rig.Backup, rig.Source, rig.Destination, "default", 2, default, second),
            f => f.Path == "second.txt");

        // One folder at a time (the mounted drive's fallback): its children only.
        var unreadable = 0;
        Task<IReadOnlyList<RevisionDirEntry>?> Folder(string path) =>
            rig.Engine.ListSnapshotDirectoryAsync(rig.Backup, rig.Source, rig.Destination, "default", 1, path, default, first, () => unreadable++);
        // Sorted as Explorer-like listings were, ignoring case ("D" before "[").
        var top = await Folder("");
        Assert.Equal(new[] { ("kept.txt", false), ("nested", true), ("selectedd.txt", false), ("selected[draft].txt", false) },
            top!.Select(e => (e.Name, e.IsDirectory)));
        Assert.Equal(new[] { ("café [1].txt", false), ("empty", true) }, (await Folder("nested"))!.Select(e => (e.Name, e.IsDirectory)));
        Assert.Empty((await Folder("nested/empty"))!);
        // Not there, or not a folder: "no such folder", never a guess.
        Assert.Null(await Folder("missing"));
        Assert.Null(await Folder("kept.txt"));
        Assert.Equal(0, unreadable);

        // One file's bytes, as the mounted drive copies it out.
        using var bytes = new MemoryStream();
        Assert.True(await rig.Engine.DumpSnapshotFileAsync(rig.Backup, rig.Source, rig.Destination, "default", 1, "nested/café [1].txt",
            bytes, default, first));
        Assert.Equal("unicode and brackets", Encoding.UTF8.GetString(bytes.ToArray()));
        // Everything after the first list read the snapshot it knew.
        Assert.Single(rig.Commands, IsList);

        // A folder that can't be read is said, never taken for a missing one (U460).
        var config = Path.Combine(rig.Repository.Uri, "config");
        File.Move(config, config + ".away");
        Assert.Null(await Folder("nested"));
        Assert.Equal(1, unreadable);
    }

    [Fact]
    public async Task A_snapshot_listed_once_is_read_without_listing_again_but_an_unknown_id_lists_again()
    {
        await using var rig = new ResticRig("known", source => Files(source));
        var id = await rig.BackUpAsync();
        rig.Commands.Clear();
        await List(rig);
        Assert.Equal(id, (await Resolve(rig, id)).SnapshotId);
        Assert.Equal(id, (await Resolve(rig, id)).SnapshotId);
        Assert.Single(rig.Commands, IsList);
        // A position: the listing just made (U426).
        Assert.Equal(id, (await Resolve(rig, null)).SnapshotId);
        Assert.Single(rig.Commands, IsList);
        // An id not in it: only a new listing can say it is gone.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Resolve(rig, new string('b', 64)));
        Assert.Contains("no other version was substituted", error.Message);
        Assert.Equal(2, rig.Commands.Count(IsList));
    }

    /// <summary>U426: Restore with several sources, a restore check of each
    /// source and the storage cleanup listed the same repository again for
    /// each, a new restic each time. One listing now serves every plan in the
    /// repository for a few seconds, and never once Backspace or anyone else
    /// has changed it since.</summary>
    [Fact]
    public async Task One_listing_serves_every_plan_until_the_repository_changes()
    {
        await using var rig = new ResticRig("shared-listing", source => Files(source));
        var first = await rig.BackUpAsync();
        rig.Commands.Clear();
        // Asked at once, as Restore does for each source: one restic.
        var lists = await Task.WhenAll(List(rig), List(rig), List(rig));
        Assert.All(lists, l => Assert.Equal(first, Assert.Single(l).SnapshotId));
        Assert.Single(rig.Commands, IsList);
        // Another plan in the same repository: the same listing, its own snapshots.
        var plan = rig.Backup.Id;
        rig.Backup.Id = "another-backup";
        Assert.Empty(await List(rig));
        rig.Backup.Id = plan;
        Assert.Single(rig.Commands, IsList);

        // Backspace backs up: listed again, the new revision shown.
        var second = await rig.BackUpAsync();
        rig.Commands.Clear(); // (the backup's own reads)
        Assert.Equal(new[] { second, first }, (await List(rig)).Select(s => s.SnapshotId));
        Assert.Single(rig.Commands, IsList);
        // Another program (here restic itself) forgets one: the snapshots
        // folder changed, listed again.
        await rig.ResticAsync("forget", second);
        Assert.Equal(first, Assert.Single(await List(rig)).SnapshotId);
        Assert.Equal(2, rig.Commands.Count(IsList));
        Assert.Single(await List(rig));
        Assert.Equal(2, rig.Commands.Count(IsList));
        // Once it is older than that, listed again whatever happened.
        rig.Engine.ListingKept = TimeSpan.Zero;
        Assert.Single(await List(rig));
        Assert.Equal(3, rig.Commands.Count(IsList));
        // The erase tools ask for a new one before removing what it names.
        rig.Engine.ListingKept = TimeSpan.FromMinutes(5);
        Assert.Single(await List(rig));
        Assert.Equal(3, rig.Commands.Count(IsList));
        rig.Engine.ForgetListings();
        Assert.Single(await List(rig));
        Assert.Equal(4, rig.Commands.Count(IsList));
    }

    [Theory]
    [InlineData("address")]
    [InlineData("plan")]
    [InlineData("source")]
    public async Task Another_address_plan_or_source_cannot_reuse_a_known_snapshot(string change)
    {
        await using var rig = new ResticRig("known-" + change, source => Files(source));
        var id = await rig.BackUpAsync();
        await List(rig);
        rig.Commands.Clear();
        var source = rig.Source;
        switch (change)
        {
            case "address": rig.Destination.PathOrSubpath = rig.Workspace.Sub("another-repository"); break;
            case "plan": rig.Backup.Id = "another-backup"; break;
            case "source": source = rig.Workspace.Sub("another-source"); break;
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rig.Engine.ResolveSnapshotIdAsync(rig.Backup, source, rig.Destination, "default", 1, default, id));
        Assert.Single(rig.Commands, IsList);
    }

    [Fact]
    public async Task A_new_list_forgets_a_removed_snapshot()
    {
        await using var rig = new ResticRig("known-removed", source => Files(source));
        var id = await rig.BackUpAsync();
        Assert.Single(await List(rig));
        await rig.ResticAsync("forget", id);
        Assert.Empty(await List(rig));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Resolve(rig, id));
    }

    /// <summary>Nothing backed up there yet is no snapshot, and looking creates
    /// no repository; a local destination whose folder is missing (a drive
    /// not connected) is an error, never an empty history.</summary>
    [Fact]
    public async Task No_repository_yet_is_no_snapshot_but_a_missing_folder_is_an_error()
    {
        await using var rig = new ResticRig("no-repository", source => Files(source));
        Assert.Empty(await List(rig));
        Assert.Empty(Directory.EnumerateFileSystemEntries(rig.Destination.PathOrSubpath));
        rig.Destination.PathOrSubpath = Path.Combine(rig.Workspace.Root, "unplugged");
        var error = await Assert.ThrowsAnyAsync<IOException>(() => List(rig));
        Assert.Contains("could not list", error.Message);
        Assert.False(Directory.Exists(rig.Destination.PathOrSubpath));
    }

    [Fact]
    public async Task A_restore_promotes_only_the_files_asked_for_and_keeps_everything_else()
    {
        await using var rig = new ResticRig("restore-selected", source => Files(source));
        var id = await rig.BackUpAsync();
        var target = rig.Workspace.Sub("target");
        File.WriteAllText(Path.Combine(target, "unrelated.txt"), "keep original");
        File.WriteAllText(Path.Combine(target, "selectedd.txt"), "keep sibling");
        string[] picked = ["selected[draft].txt", "nested/café [1].txt"];
        var result = await Restore(rig, target, picked, picked, id);
        Assert.True(result.Status == RestoreTerminalStatus.Success, result.ErrorMessage);
        Assert.Equal(2, result.FilesRestored);
        Assert.Equal(2, result.TotalFiles);
        Assert.Equal("selected snapshot", File.ReadAllText(Path.Combine(target, "selected[draft].txt")));
        Assert.Equal("unicode and brackets", File.ReadAllText(Path.Combine(target, "nested", "café [1].txt")));
        Assert.Equal("keep original", File.ReadAllText(Path.Combine(target, "unrelated.txt")));
        Assert.Equal("keep sibling", File.ReadAllText(Path.Combine(target, "selectedd.txt")));
        Assert.False(File.Exists(Path.Combine(target, "kept.txt")));
        Assert.False(Directory.Exists(Path.Combine(target, "nested", "empty")));
        Assert.Empty(Directory.GetDirectories(target, ".backspace-restore-*"));
    }

    /// <summary>U405: a folder of 1,500 files with one left out is 1,499
    /// paths chosen. Restic is asked for the folder (comparing every item
    /// with thousands of paths would take hours on a large folder), and only
    /// the 1,499 leave the staging folder.</summary>
    [Fact]
    public async Task Many_paths_chosen_are_asked_one_by_one_and_restic_restores_only_those()
    {
        await using var rig = new ResticRig("restore-many", source =>
        {
            Files(source);
            Directory.CreateDirectory(Path.Combine(source, "many"));
            for (var i = 0; i < 1500; i++) File.WriteAllText(Path.Combine(source, "many", $"f{i:D4}.txt"), $"file {i}");
        });
        await rig.BackUpAsync();
        var target = rig.Workspace.Sub("target");
        var picked = Enumerable.Range(0, 1500).Where(i => i != 42).Select(i => $"/many/f{i:D4}.txt").Append("/kept.txt").ToArray();
        IReadOnlyList<string>? lines = null;
        void Seen(IReadOnlyList<string> _, IReadOnlyList<string>? include) => lines ??= include; // the first restore's
        // Restic's own count of what it restores: with every file of the
        // folder asked, one more than with f0042 left out. Asking for the
        // folder (before patch 0011, U405) gave the same count twice.
        long resticTotal = 0, resticTotalAll = 0;
        rig.Engine.RestoreStarted += Seen;
        try
        {
            var result = await Restore(rig, target, picked, progress: p => resticTotal = Math.Max(resticTotal, p.TotalFiles));
            Assert.True(result.Status == RestoreTerminalStatus.Success, result.ErrorMessage);
            Assert.Equal(1500, result.FilesRestored);
            var all = rig.Workspace.Sub("target-all");
            var everything = await Restore(rig, all, picked.Append("/many/f0042.txt").ToArray(),
                progress: p => resticTotalAll = Math.Max(resticTotalAll, p.TotalFiles));
            Assert.True(everything.Status == RestoreTerminalStatus.Success, everything.ErrorMessage);
        }
        finally { rig.Engine.RestoreStarted -= Seen; }
        Assert.True(resticTotal > 1000, $"restic counted {resticTotal}");
        Assert.Equal(resticTotalAll - 1, resticTotal);
        Assert.Equal(1499, lines!.Count(line => line.StartsWith("/many/", StringComparison.Ordinal)));
        Assert.DoesNotContain("/many", lines!);
        Assert.Equal(1499, Directory.GetFiles(Path.Combine(target, "many")).Length);
        Assert.False(File.Exists(Path.Combine(target, "many", "f0042.txt")));
        Assert.Equal("file 1499", File.ReadAllText(Path.Combine(target, "many", "f1499.txt")));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(target, "kept.txt")));
        Assert.False(File.Exists(Path.Combine(target, "selectedd.txt")));
        Assert.Empty(Directory.GetDirectories(target, ".backspace-restore-*"));
    }

    /// <summary>U407 (owner, 17 December 2026: a restored link must never
    /// lead to the original folder). Restored somewhere else, a link to a
    /// place outside the folder restored to is left out and named; a link
    /// inside it (a project's relative link) is restored. Restored to the
    /// original place, a link comes back as it was.</summary>
    [Fact]
    public async Task A_link_is_restored_as_it_was_elsewhere_and_in_place()
    {
        string? outside = null;
        var made = true;
        await using var rig = new ResticRig("restore-links", source =>
        {
            Files(source);
            outside = Path.Combine(Path.GetDirectoryName(source)!, "elsewhere");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "today.txt"), "today's file");
            Directory.CreateDirectory(Path.Combine(source, "project", "lib"));
            File.WriteAllText(Path.Combine(source, "project", "lib", "code.txt"), "code");
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(source, "project", "current"), "lib");
                Directory.CreateSymbolicLink(Path.Combine(source, "My Music"), outside);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { made = false; }
        });
        // Windows makes links only for administrators or in Developer Mode;
        // GitHub's runners, Linux and macOS make them.
        if (!made) return;
        await rig.BackUpAsync();
        var target = rig.Workspace.Sub("target");
        // Restored elsewhere, both links come back as they were (U407): the
        // standard, as restic, Borg, tar and Time Machine do.
        var result = await Restore(rig, target, [""]);
        Assert.True(result.Status == RestoreTerminalStatus.Success, result.ErrorMessage);
        Assert.Equal(outside, new DirectoryInfo(Path.Combine(target, "My Music")).LinkTarget);
        Assert.Equal("lib", new DirectoryInfo(Path.Combine(target, "project", "current")).LinkTarget);
        Assert.Equal("code", File.ReadAllText(Path.Combine(target, "project", "current", "code.txt")));
        Assert.Equal("today's file", File.ReadAllText(Path.Combine(outside!, "today.txt")));
        // Deleting the restored link removes the link, never what it leads to.
        Directory.Delete(Path.Combine(target, "My Music"));
        Assert.Equal("today's file", File.ReadAllText(Path.Combine(outside!, "today.txt")));

        // To the original place: the link comes back as it was.
        Directory.Delete(Path.Combine(rig.Source, "My Music"));
        var inPlace = await Restore(rig, rig.Source, ["/My Music"]);
        Assert.True(inPlace.Status == RestoreTerminalStatus.Success, inPlace.ErrorMessage);
        Assert.Equal(outside, new DirectoryInfo(Path.Combine(rig.Source, "My Music")).LinkTarget);
        Assert.Equal("today's file", File.ReadAllText(Path.Combine(outside!, "today.txt")));
    }

    [Fact]
    public async Task A_whole_source_restore_brings_back_every_file_and_empty_folder()
    {
        await using var rig = new ResticRig("restore-whole", source => Files(source));
        await rig.BackUpAsync();
        var target = rig.Workspace.Sub("target");
        File.WriteAllText(Path.Combine(target, "existing.txt"), "keep original");
        var result = await Restore(rig, target, [""]);
        Assert.True(result.Status == RestoreTerminalStatus.Success, result.ErrorMessage);
        Assert.Equal(4, result.FilesRestored);
        foreach (var file in AllFiles)
            Assert.Equal(File.ReadAllText(Path.Combine(rig.Source, file)), File.ReadAllText(Path.Combine(target, file)));
        Assert.True(Directory.Exists(Path.Combine(target, "nested", "empty")));
        Assert.Equal("keep original", File.ReadAllText(Path.Combine(target, "existing.txt")));
        Assert.Empty(Directory.GetDirectories(target, ".backspace-restore-*"));
    }

    /// <summary>A restored file gets back its exact dates, to the finest step
    /// the system shows (100 ns), with nothing rounded on the way. Odd sub-second
    /// digits, so a rounding to milliseconds or seconds would show.</summary>
    [Fact]
    public async Task A_restore_brings_back_each_files_exact_dates()
    {
        var modified = new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc).AddTicks(1234567);
        var created = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(7654321);
        await using var rig = new ResticRig("restore-dates", source =>
        {
            Files(source);
            foreach (var file in AllFiles)
            {
                var path = Path.Combine(source, file);
                if (OperatingSystem.IsWindows()) File.SetCreationTimeUtc(path, created);
                File.SetLastWriteTimeUtc(path, modified);
            }
        });
        await rig.BackUpAsync();
        var inPlace = rig.Workspace.Sub("in-place");
        var elsewhere = rig.Workspace.Sub("elsewhere");
        foreach (var target in new[] { elsewhere, inPlace })
        {
            // One target already holds a newer copy of a file, replaced by the restore.
            if (target == inPlace) File.WriteAllText(Path.Combine(target, "kept.txt"), "newer");
            var result = await Restore(rig, target, [""]);
            Assert.True(result.Status == RestoreTerminalStatus.Success, result.ErrorMessage);
            foreach (var file in AllFiles)
            {
                var path = Path.Combine(target, file);
                Assert.Equal(File.ReadAllText(Path.Combine(rig.Source, file)), File.ReadAllText(path));
                Assert.Equal(modified, File.GetLastWriteTimeUtc(path));
                if (OperatingSystem.IsWindows()) Assert.Equal(created, File.GetCreationTimeUtc(path));
                output.WriteLine($"{file}: modified {File.GetLastWriteTimeUtc(path):o}" +
                    (OperatingSystem.IsWindows() ? $", created {File.GetCreationTimeUtc(path):o}" : ""));
            }
        }
    }

    [Fact]
    public async Task A_restore_that_brings_nothing_back_is_an_error_and_part_of_it_a_warning()
    {
        await using var rig = new ResticRig("restore-missing", source => Files(source));
        var id = await rig.BackUpAsync();
        var none = await Restore(rig, rig.Workspace.Sub("none"), ["missing.txt"], ["missing.txt"], id);
        Assert.Equal(RestoreTerminalStatus.Error, none.Status);
        Assert.Equal(0, none.FilesRestored);
        Assert.NotNull(none.ErrorMessage);
        Assert.Empty(Directory.EnumerateFileSystemEntries(rig.Workspace.Sub("none")));
        var part = await Restore(rig, rig.Workspace.Sub("part"), ["kept.txt", "missing.txt"], ["kept.txt", "missing.txt"], id);
        Assert.Equal(RestoreTerminalStatus.Warning, part.Status);
        Assert.Equal((1, 2, 4L), (part.FilesRestored, part.TotalFiles, part.BytesRestored));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(rig.Workspace.Root, "part", "kept.txt")));
    }

    /// <summary>A real restic error (the file's data damaged in this test's
    /// own repository) never turns staged output into recovered data.</summary>
    [Fact]
    public async Task A_damaged_repository_leaves_the_original_in_place()
    {
        await using var rig = new ResticRig("restore-damaged", source => Files(source, bigMiB: 4));
        var id = await rig.BackUpAsync();
        var packs = Directory.GetFiles(Path.Combine(rig.Destination.PathOrSubpath, "data"), "*", SearchOption.AllDirectories)
            .Where(p => new FileInfo(p).Length > 1024 * 1024).ToArray();
        Assert.NotEmpty(packs);
        foreach (var pack in packs) PlatformTest.Overwrite(pack, [1, 2, 3]);
        var target = rig.Workspace.Sub("target");
        File.WriteAllText(Path.Combine(target, "big.bin"), "original survives");
        var result = await Restore(rig, target, ["big.bin"], ["big.bin"], id);
        Assert.Equal(RestoreTerminalStatus.Error, result.Status);
        Assert.Equal(0, result.FilesRestored);
        Assert.Equal("original survives", File.ReadAllText(Path.Combine(target, "big.bin")));
        Assert.Empty(Directory.GetDirectories(target, ".backspace-restore-*"));
    }

    /// <summary>Cancel stops restic before the staging folder goes; the
    /// original stays. The cleanup right after it still runs: a lock the
    /// stopped restore left is a stale one, which the cleanup's unlock
    /// removes.</summary>
    [Fact]
    public async Task Cancelling_a_restore_stops_restic_and_keeps_the_original()
    {
        await using var rig = new ResticRig("restore-cancel", source => Files(source, bigMiB: 8));
        var id = await rig.BackUpAsync();
        rig.Backup.BandwidthLimitKBps = 256; // about 32 s for the file: stopped long before
        var target = rig.Workspace.Sub("target");
        File.WriteAllText(Path.Combine(target, "big.bin"), "original survives a cancel");
        using var stop = new CancellationTokenSource();
        long moved = 0;
        var result = await Restore(rig, target, ["big.bin"], ["big.bin"], id, stop.Token, progress =>
        {
            if (progress.BytesRestored > 0 && Interlocked.Exchange(ref moved, progress.BytesRestored) == 0) stop.Cancel();
        }).WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);
        output.WriteLine($"Cancelled after {Interlocked.Read(ref moved):N0} bytes: {result.Status}, {result.ErrorMessage}");
        Assert.Equal(RestoreTerminalStatus.Cancelled, result.Status);
        Assert.True(Interlocked.Read(ref moved) > 0);
        Assert.Equal("original survives a cancel", File.ReadAllText(Path.Combine(target, "big.bin")));
        Assert.Empty(Directory.GetDirectories(target, ".backspace-restore-*"));
        rig.Backup.BandwidthLimitKBps = 0;
        await rig.Engine.PruneExhaustiveAsync(rig.Backup, rig.Destination, "default", TestContext.Current.CancellationToken);
        Assert.True(rig.Ran("prune").Last().Result.Succeeded);
    }

    /// <summary>U392: a cancelled restore ends restic at once, which leaves its lock, and
    /// Windows keeps an ended process while any program (an antivirus scan)
    /// holds a handle to it. restic counted such a process as running, so the
    /// unlock before the cleanup kept the lock and the cleanup was refused.
    /// Backspace's restic (patch 0009) asks for the exit code.</summary>
    [Fact]
    public async Task A_lock_left_by_a_restic_ended_by_force_is_removed_while_another_program_holds_it()
    {
        PlatformTest.WindowsOnly("Windows keeps an ended process while a handle to it is open");
        await using var rig = new ResticRig("restore-forced", source => Files(source, bigMiB: 8));
        var id = await rig.BackUpAsync();
        rig.Backup.BandwidthLimitKBps = 256;
        var target = rig.Workspace.Sub("target");
        // Handles to the restore's restic, as an antivirus scan would hold.
        var held = new System.Collections.Concurrent.ConcurrentBag<System.Diagnostics.Process>();
        using var stop = new CancellationTokenSource();
        ResticRunner.StartedForTests = (arguments, pid) =>
        {
            if (!arguments.Contains("restore")) return;
            var process = System.Diagnostics.Process.GetProcessById(pid);
            _ = process.Handle; // opened now, kept until the test ends
            held.Add(process);
            stop.CancelAfter(TimeSpan.FromSeconds(3)); // its lock is made by then
        };
        try
        {
            var result = await Restore(rig, target, ["big.bin"], ["big.bin"], id, stop.Token)
                .WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);
            ResticRunner.StartedForTests = null;
            Assert.Equal(RestoreTerminalStatus.Cancelled, result.Status);
            Assert.Single(held);
            Assert.All(held, process => Assert.True(process.HasExited));
            rig.Backup.BandwidthLimitKBps = 0;
            await rig.Engine.PruneExhaustiveAsync(rig.Backup, rig.Destination, "default", TestContext.Current.CancellationToken);
            Assert.True(rig.Ran("prune").Last().Result.Succeeded);
        }
        finally
        {
            ResticRunner.StartedForTests = null;
            foreach (var process in held) process.Dispose();
        }
    }
}
