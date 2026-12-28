using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U403 (owner, 14 December 2026): "Is there no way to store the list of
/// skipped files in the revision itself ... This would make it possible to
/// offer to restore them from an earlier revision that has them (optionally
/// only, not by default)." The revision names what its backup could not read
/// (restic's summary "error_items", patch 0010); Restore lists it, and can
/// look for it in earlier revisions. Runs on every system; E85 does it with
/// the real restic on Windows.
/// </summary>
public class BringBackMissingTests
{
    [Fact]
    public void The_items_are_read_from_the_snapshot_summary()
    {
        using var json = JsonDocument.Parse("""
            [
              {"id":"1111111111111111111111111111111111111111111111111111111111111111","time":"2026-12-14T10:00:00Z","paths":["/home/me/docs"],
               "summary":{"errors":3,"error_items":["/home/me/docs/a.txt","/home/me/docs/sub/","",7]}},
              {"id":"2222222222222222222222222222222222222222222222222222222222222222","time":"2026-12-14T11:00:00Z","paths":["/home/me/docs"],
               "summary":{"errors":2}},
              {"id":"3333333333333333333333333333333333333333333333333333333333333333","time":"2026-12-14T12:00:00Z","paths":["/home/me/docs"]}
            ]
            """);
        var listed = ResticEngine.ParsePlanSnapshots(json.RootElement);
        Assert.Equal(new[] { "/home/me/docs/a.txt", "/home/me/docs/sub/" }, listed[0].ErrorItems);
        Assert.Empty(listed[1].ErrorItems); // counted by an earlier build, not named
        Assert.Empty(listed[2].ErrorItems);
    }

    [Fact]
    public void Each_item_becomes_a_path_in_the_source()
    {
        // As restic names them on macOS and Linux: the path on disk, or in the
        // snapshot (with a final "/") for an error about the repository.
        Assert.Equal(new[] { "/a.txt", "/sub", "/" },
            ResticEngine.NotReadInSource("/home/me/docs", new[] { "/home/me/docs/a.txt", "/home/me/docs/sub/", "/home/me/docs/a.txt", "/home/me/docs",
                "/home/me/other/x.txt", "/home/me/docs-old/y.txt" }));
        Assert.Empty(ResticEngine.NotReadInSource("/home/me/docs", Array.Empty<string>()));
        if (OperatingSystem.IsWindows())
        {
            // The path on disk, the path in the snapshot, and another case.
            Assert.Equal(new[] { "/Searches", "/report.docx", "/Notes/x.txt" },
                ResticEngine.NotReadInSource(@"C:\Users\me", new[] { @"C:\Users\me\Searches", "/C/Users/me/report.docx/", @"c:\users\ME\Notes\x.txt", @"D:\Users\me\z.txt" }));
            Assert.Equal(new[] { "/share/x.txt" }, ResticEngine.NotReadInSource(@"\\server\files", new[] { @"\\server\files\share\x.txt" }));
        }
    }

    /// <summary>U438: a shadow copy Windows deleted left 192,849 files unread;
    /// each name was compared with all those before it.</summary>
    [Fact]
    public void Two_hundred_thousand_unread_files_are_listed_at_once()
    {
        var items = Enumerable.Range(0, 200_000).Select(i => "/home/me/docs/folder/file" + i + ".txt").ToArray();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(200_000, ResticEngine.NotReadInSource("/home/me/docs", [.. items, .. items]).Count);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), clock.Elapsed.ToString());
    }

    [Fact]
    public void The_note_lists_what_the_revision_lacks()
    {
        var when = new DateTime(2026, 12, 14, 9, 30, 0, DateTimeKind.Utc);
        var listed = new RevisionSummary(3, when, 10, 100) { NotRead = 2, NotReadItems = new[] { "/Documents/report.docx", "/Searches" } };
        var sep = System.IO.Path.DirectorySeparatorChar;
        Assert.Contains("an earlier revision may have them whole:\n• Documents" + sep + "report.docx\n• Searches", listed.IncompleteHelp);
        Assert.DoesNotContain("log names", listed.IncompleteHelp);
        // Before 1.14.0 a revision gave only the count: the log names them.
        var counted = new RevisionSummary(3, when, 10, 100) { NotRead = 2 };
        Assert.Contains("That backup's log names them.", counted.IncompleteHelp);
        Assert.DoesNotContain("•", counted.IncompleteHelp);
        // Eight shown, then how many more.
        var many = new RevisionSummary(3, when, 10, 100) { NotRead = 30, NotReadItems = Enumerable.Range(1, 30).Select(i => "/f" + i).ToArray() };
        Assert.Equal(9, many.NotReadList.Split('\n').Length);
        Assert.EndsWith("…and 22 more", many.IncompleteHelp);
        Assert.Empty(default(RevisionSummary).NotReadItems);
    }

    [Fact]
    public void What_the_revision_does_not_hold_is_offered()
    {
        var all = new[] { "docs/a.txt", "docs/b.txt", "photos/x.jpg", "top.txt" };
        var notRead = new[] { "/docs/locked.xlsx", "/photos/locked.jpg", "/docs/a.txt", "/gone/deep/z.txt", "/", "/docs", "/docs/locked.xlsx/" };
        // All but what the revision holds (docs/a.txt and the docs folder were
        // saved without part of their contents) and the source itself; each once.
        Assert.Equal(new[] { "/docs/locked.xlsx", "/photos/locked.jpg", "/gone/deep/z.txt" }, RestoreEngine.MissingFrom(all, notRead));
        Assert.Empty(RestoreEngine.MissingFrom(all, Array.Empty<string>()));
        // A revision that holds nothing lacks all of it.
        Assert.Equal(new[] { "/docs/a.txt" }, RestoreEngine.MissingFrom(Array.Empty<string>(), new[] { "/docs/a.txt" }));
    }

    [Fact]
    public async Task Each_item_comes_from_the_newest_earlier_revision_that_has_it_and_never_over_a_file()
    {
        var engine = DispatchProxy.Create<IBackupEngine, Earlier>();
        var fake = (Earlier)(object)engine;
        // Revision 5 is restored; 6 is newer and never looked at.
        fake.Folders[(4, "docs")] = new[] { new RevisionDirEntry("b.txt", false, 1, DateTime.UtcNow), new RevisionDirEntry("c", true, 0, DateTime.UtcNow) };
        fake.Folders[(6, "docs")] = new[] { new RevisionDirEntry("a.txt", false, 1, DateTime.UtcNow) };
        fake.Folders[(3, "docs")] = new[] { new RevisionDirEntry("a.txt", false, 1, DateTime.UtcNow), new RevisionDirEntry("b.txt", false, 1, DateTime.UtcNow) };
        fake.Folders[(2, "")] = new[] { new RevisionDirEntry("top.txt", false, 1, DateTime.UtcNow) };
        fake.AlreadyThere.Add("/top.txt");
        var request = Request(5, new[] { "/docs/a.txt", "/docs/b.txt", "/docs/c", "/gone.txt", "/top.txt" },
            Enumerable.Range(1, 6).Select(n => new RevisionSummary(n, new DateTime(2026, 12, n, 12, 0, 0, DateTimeKind.Utc), 1, 1) { SnapshotId = "s" + n }).ToArray());
        var outcome = new RestoreOutcome();
        var restore = new RestoreEngine(null!, engine, null!);
        var log = new List<string>();
        restore.Log += log.Add;
        await restore.BringBackMissingAsync(request, outcome, CancellationToken.None);

        Assert.Equal(5, outcome.BringBackAsked);
        Assert.Equal(3, outcome.BroughtBack);
        // Counted with the restore: 5 more in all, 3 restored, 2 not (gone.txt
        // in no revision, top.txt already there), so the restore has a warning.
        Assert.Equal((5, 3, 2), (outcome.TotalFiles, outcome.RestoredCount, outcome.FailedCount));
        Assert.Equal(RestoreTerminalStatus.Warning, outcome.TerminalStatus);
        Assert.DoesNotContain(fake.Listed, l => l.Revision >= 5);
        Assert.Equal(3, fake.Restores.Count);
        var (rev4, rev3, rev2) = (fake.Restores[0], fake.Restores[1], fake.Restores[2]);
        Assert.Equal((4, "s4"), (rev4.Revision, rev4.SnapshotId));
        Assert.Equal(new[] { "/docs/b.txt", "/docs/c" }, rev4.Patterns);
        Assert.Null(rev4.Leaves); // a folder among them
        Assert.Equal((3, "s3"), (rev3.Revision, rev3.SnapshotId));
        Assert.Equal(new[] { "/docs/a.txt" }, rev3.Patterns); // b.txt came from 4 already
        Assert.Equal(new[] { "docs/a.txt" }, rev3.Leaves);
        Assert.Equal(new[] { "/top.txt" }, rev2.Patterns);
        Assert.All(fake.Restores, r => Assert.False(r.Overwrite));
        Assert.All(fake.Restores, r => Assert.Equal(@"T:\target", r.Target));
        Assert.Contains("[restore] docs/a.txt: brought back from revision #3 (3 Dec 2026, ", string.Join("\n", log));
        Assert.Contains("[restore] top.txt: in revision #2, but already there: left as it is", log);
        Assert.Contains("[restore] gone.txt: not in the 4 revision(s) before #5", log);
        // Each is the newest copy there is: no older version than expected.
        Assert.Empty(outcome.OlderCopies);
        Assert.Equal(new NotBroughtBack[] { new("gone.txt", NotBackReason.NotFound), new("top.txt", NotBackReason.AlreadyThere) }, outcome.NotBroughtBack);
        Assert.Equal("Not brought back from earlier revisions: gone.txt, top.txt.", outcome.ResultMessage);
    }

    /// <summary>U452 and U453 (GitHub issue #4, findings 1 and 2): of ten
    /// files found in revision 4, three could not be read there. Ten were
    /// counted as brought back, and none was looked for in older revisions.</summary>
    [Fact]
    public async Task Only_what_came_back_is_counted_and_a_copy_that_cannot_be_read_is_looked_for_in_older_revisions()
    {
        var engine = DispatchProxy.Create<IBackupEngine, Earlier>();
        var fake = (Earlier)(object)engine;
        var names = Enumerable.Range(0, 10).Select(i => "f" + i + ".txt").ToArray();
        fake.Folders[(4, "")] = names.Select(n => new RevisionDirEntry(n, false, 1, DateTime.UtcNow)).ToArray();
        fake.Damaged[4] = ["f7.txt", "f8.txt", "f9.txt"];
        // Revision 3 lacks them, 2 has two of them and one is damaged there
        // too, 1 has that one whole. f9.txt is nowhere else.
        fake.Folders[(2, "")] = names[7..9].Select(n => new RevisionDirEntry(n, false, 1, DateTime.UtcNow)).ToArray();
        fake.Damaged[2] = ["f8.txt"];
        fake.Folders[(1, "")] = names[7..9].Select(n => new RevisionDirEntry(n, false, 1, DateTime.UtcNow)).ToArray();
        var outcome = new RestoreOutcome();
        var restore = new RestoreEngine(null!, engine, null!);
        var log = new List<string>();
        var back = new List<int>();
        restore.Log += log.Add;
        restore.Progress += p => back.Add(p.Restored);
        await restore.BringBackMissingAsync(Request(5, names.Select(n => "/" + n).ToArray(), Revisions(5)), outcome, CancellationToken.None);

        Assert.Equal((10, 9), (outcome.BringBackAsked, outcome.BroughtBack));
        Assert.Equal((10, 9, 1), (outcome.TotalFiles, outcome.RestoredCount, outcome.FailedCount));
        Assert.Equal(RestoreTerminalStatus.Warning, outcome.TerminalStatus);
        Assert.Contains(7, back); // after revision 4, seven, never ten
        Assert.DoesNotContain(10, back);
        Assert.Equal(new[] { "/f7.txt", "/f8.txt" }, fake.Restores[1].Patterns);
        Assert.Equal((1, "/f8.txt"), (fake.Restores[2].Revision, Assert.Single(fake.Restores[2].Patterns)));
        Assert.Contains("[restore] f8.txt: in revision #4, but its copy could not be read there; looking in the revisions before it", log);
        Assert.Contains("[restore] f8.txt: brought back from revision #1 (", string.Join("\n", log));
        Assert.Contains("), an older version than expected: it could not be read in revision #4", string.Join("\n", log));
        Assert.Contains("[restore] f9.txt: no copy of it in the 4 revision(s) before #5 could be read", log);
        // U460: both are named as older than expected, against the newest
        // revision that has them (f8 is damaged in #2 too); f0 to f6 are not.
        Assert.Equal(new[] { ("f7.txt", 2, 4), ("f8.txt", 1, 4) }, outcome.OlderCopies.Select(c => (c.Path, c.Revision, c.Newer)));
        Assert.Equal(new NotBroughtBack("f9.txt", NotBackReason.Unreadable), Assert.Single(outcome.NotBroughtBack));
    }

    [Fact]
    public async Task What_a_folder_lacks_comes_from_an_older_revision()
    {
        var engine = DispatchProxy.Create<IBackupEngine, Earlier>();
        var fake = (Earlier)(object)engine;
        fake.Folders[(2, "")] = new[] { new RevisionDirEntry("photos", true, 0, DateTime.UtcNow) };
        fake.Damaged[2] = ["photos/may/a.jpg", "photos/b.jpg"];
        fake.Folders[(1, "photos/may")] = new[] { new RevisionDirEntry("a.jpg", false, 1, DateTime.UtcNow) };
        fake.Folders[(1, "photos")] = new[] { new RevisionDirEntry("b.jpg", false, 1, DateTime.UtcNow) };
        var outcome = new RestoreOutcome();
        await new RestoreEngine(null!, engine, null!).BringBackMissingAsync(Request(3, ["/photos"], Revisions(3)), outcome, CancellationToken.None);
        Assert.Equal(new[] { "/photos/b.jpg", "/photos/may/a.jpg" }, fake.Restores[1].Patterns.Order());
        // Whole again, and still a warning: two of its files are older (U460).
        Assert.Equal((1, 1, RestoreTerminalStatus.Warning), (outcome.BringBackAsked, outcome.BroughtBack, outcome.TerminalStatus));
        Assert.Equal(0, outcome.FailedCount);
        Assert.Equal(new[] { ("photos/b.jpg", 1, 2), ("photos/may/a.jpg", 1, 2) }, outcome.OlderCopies.Select(c => (c.Path, c.Revision, c.Newer)));
        Assert.Empty(outcome.NotBroughtBack);

        // One of them is in no older revision: the folder is not back whole.
        fake.Folders.Remove((1, "photos"));
        outcome = new RestoreOutcome();
        await new RestoreEngine(null!, engine, null!).BringBackMissingAsync(Request(3, ["/photos"], Revisions(3)), outcome, CancellationToken.None);
        Assert.Equal((1, 0, RestoreTerminalStatus.Warning), (outcome.BringBackAsked, outcome.BroughtBack, outcome.TerminalStatus));

        // The folder and a file of it both asked for.
        outcome = new RestoreOutcome();
        fake.Folders[(2, "photos/may")] = new[] { new RevisionDirEntry("a.jpg", false, 1, DateTime.UtcNow) };
        fake.Damaged[2] = ["photos/may/a.jpg"];
        await new RestoreEngine(null!, engine, null!).BringBackMissingAsync(Request(3, ["/photos", "/photos/may/a.jpg"], Revisions(3)), outcome, CancellationToken.None);
        Assert.Equal((2, 2), (outcome.BringBackAsked, outcome.BroughtBack));
    }

    /// <summary>A place that takes no files refuses an older copy too: the
    /// newest one is not replaced by an older one for that. And what the
    /// restore already did stays (U459).</summary>
    [Fact]
    public async Task A_refusing_place_ends_the_search_for_the_item_and_leaves_the_restore()
    {
        var engine = DispatchProxy.Create<IBackupEngine, Earlier>();
        var fake = (Earlier)(object)engine;
        fake.Folders[(2, "")] = fake.Folders[(1, "")] = new[] { new RevisionDirEntry("a.txt", false, 1, DateTime.UtcNow) };
        fake.Refused = "The disk is full.";
        var control = new RestoreControl();
        var outcome = new RestoreOutcome { TotalFiles = 3, RestoredCount = 3 };
        await new RestoreEngine(null!, engine, null!).BringBackMissingAsync(Request(3, ["/a.txt"], Revisions(3), control), outcome, CancellationToken.None);
        Assert.Single(fake.Restores);
        Assert.Equal((4, 3, 1, RestoreTerminalStatus.Warning), (outcome.TotalFiles, outcome.RestoredCount, outcome.FailedCount, outcome.TerminalStatus));
        Assert.False(control.RollbackRequired);
        Assert.Equal(new NotBroughtBack("a.txt", NotBackReason.Refused, "The disk is full."), Assert.Single(outcome.NotBroughtBack));
        // Outside that part, a failure still takes everything back.
        control.Failed();
        Assert.True(control.RollbackRequired);
    }

    /// <summary>U460: the folder can't be read in revision 3, which was taken
    /// for not having the file: an older one came back without a word.</summary>
    [Fact]
    public async Task A_copy_from_before_a_revision_that_cannot_be_read_is_a_warning()
    {
        var engine = DispatchProxy.Create<IBackupEngine, Earlier>();
        var fake = (Earlier)(object)engine;
        fake.Unlisted.Add((3, "docs"));
        fake.Folders[(2, "docs")] = new[] { new RevisionDirEntry("a.txt", false, 1, DateTime.UtcNow) };
        var outcome = new RestoreOutcome();
        await new RestoreEngine(null!, engine, null!).BringBackMissingAsync(Request(4, ["/docs/a.txt", "/docs/b.txt"], Revisions(4)), outcome, CancellationToken.None);
        Assert.Equal(("docs/a.txt", 2, 3), outcome.OlderCopies.Select(c => (c.Path, c.Revision, c.Newer)).Single());
        Assert.Equal(new NotBroughtBack("docs/b.txt", NotBackReason.Unreadable), Assert.Single(outcome.NotBroughtBack));
        Assert.Equal(RestoreTerminalStatus.Warning, outcome.TerminalStatus);

        // The search itself stops: what was not settled is named, with why.
        fake.Fails = "The network name is no longer available.";
        outcome = new RestoreOutcome { ErrorMessage = "Restored 3 files." };
        await new RestoreEngine(null!, engine, null!).BringBackMissingAsync(Request(3, ["/docs/a.txt"], Revisions(3)), outcome, CancellationToken.None);
        Assert.Equal(new NotBroughtBack("docs/a.txt", NotBackReason.Stopped, fake.Fails), Assert.Single(outcome.NotBroughtBack));
        Assert.Equal("Restored 3 files.\nNot brought back from earlier revisions: docs" + System.IO.Path.DirectorySeparatorChar + "a.txt.", outcome.ResultMessage);
        // Taken back whole: only why, not what no longer matters.
        outcome.TerminalStatus = RestoreTerminalStatus.Error;
        Assert.Equal("Restored 3 files.", outcome.ResultMessage);
    }

    /// <summary>U460: the window's warning, in every language, with a source's
    /// path when several are restored, and eight names at most.</summary>
    [AvaloniaTheory]
    [InlineData("en")] [InlineData("fr")] [InlineData("es")] [InlineData("it")] [InlineData("pt-BR")] [InlineData("de")]
    public void The_warning_names_each_file_and_why(string language)
    {
        var was = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(language);
            var outcome = new RestoreOutcome { TerminalStatus = RestoreTerminalStatus.Warning };
            Assert.Equal("", RestoreViewModel.BringBackWarning(outcome));
            for (var i = 0; i < 10; i++) outcome.OlderCopies.Add(new("docs/f" + i + ".txt", 2, DateTime.UtcNow, 3, i == 0 ? @"C:\Users\me" : i == 1 ? "/home/me/" : null));
            foreach (var reason in Enum.GetValues<NotBackReason>()) outcome.NotBroughtBack.Add(new(reason + ".txt", reason, "ENOSPC"));
            var lines = RestoreViewModel.BringBackWarning(outcome).Split('\n');
            Assert.Equal(1 + 8 + 1 + 1 + 1 + 5, lines.Length); // title, eight, more, blank, title, five
            Assert.StartsWith(@"• C:\Users\me\docs\f0.txt", lines[1]);
            Assert.StartsWith("• /home/me/docs/f1.txt", lines[2]);
            Assert.All(lines[1..9], l => { Assert.Contains("#2 (", l); Assert.EndsWith("#3", l); });
            Assert.Contains("2", lines[9]);
            Assert.Equal(2, lines[12..].Count(l => l.EndsWith("ENOSPC"))); // refused and stopped say why
            Assert.Equal(5, lines[12..].Select(l => l[(l.IndexOf(".txt") + 4)..]).Distinct().Count());
            if (language == "en") return;
            // The card's and the history's English is shown translated.
            foreach (var english in new[] { outcome.ResultMessage!.Split('\n')[0], outcome.ResultMessage!.Split('\n')[1], "3 older than expected",
                "Restored 1 file. 1 could not be restored: budget.xlsx. Anything already there was left as it is.",
                "Restored 12 files. 7 could not be restored: a, b, c, d, e and 2 more. Anything already there was left as it is." })
            {
                var shown = Backspace.Localization.Tr.Shown(english);
                Assert.NotEqual(english, shown);
                Assert.DoesNotContain("restored", shown);
                Assert.DoesNotContain(" more", shown);
            }
        }
        finally { System.Globalization.CultureInfo.CurrentUICulture = was; }
    }

    private static RevisionSummary[] Revisions(int count) => Enumerable.Range(1, count)
        .Select(n => new RevisionSummary(n, DateTime.UtcNow.AddDays(n - count), 1, 1) { SnapshotId = "s" + n }).ToArray();

    [Fact]
    public async Task Every_earlier_revision_is_searched_and_progress_says_how_far()
    {
        // U403 (owner, 15 December 2026): a partial backup without clear
        // knowledge of what was missed is an integrity risk; a file asked
        // for is looked for in every revision before, not the newest 20.
        var engine = DispatchProxy.Create<IBackupEngine, Earlier>();
        var fake = (Earlier)(object)engine;
        fake.Folders[(1, "")] = new[] { new RevisionDirEntry("old.txt", false, 1, DateTime.UtcNow) };
        var request = Request(40, new[] { "/never.txt", "/old.txt" },
            Enumerable.Range(1, 40).Select(n => new RevisionSummary(n, DateTime.UtcNow.AddDays(n - 40), 1, 1) { SnapshotId = "s" + n }).ToArray());
        var outcome = new RestoreOutcome();
        var restore = new RestoreEngine(null!, engine, null!);
        var log = new List<string>();
        var progress = new List<(int, int)>();
        restore.Log += log.Add;
        restore.Progress += p => progress.Add((p.RevisionsSearched, p.RevisionsToSearch));
        await restore.BringBackMissingAsync(request, outcome, CancellationToken.None);
        Assert.Equal(Enumerable.Range(1, 39).Reverse(), fake.Listed.Select(l => l.Revision));
        Assert.Equal(1, outcome.BroughtBack);
        Assert.Contains("[restore] never.txt: not in the 39 revision(s) before #40", log);
        Assert.Contains("[restore] old.txt: brought back from revision #1 (", string.Join("\n", log));
        Assert.Equal((0, 39), progress[0]);
        Assert.Equal((39, 39), progress[^1]);
    }

    /// <summary>U438: 27,000 files not read, in hundreds of folders, took one
    /// restic run per folder and revision, and comparing every file with every
    /// other.</summary>
    [Fact]
    public async Task Many_folders_are_looked_for_in_the_revision_s_list_read_once()
    {
        var engine = DispatchProxy.Create<IBackupEngine, Earlier>();
        var fake = (Earlier)(object)engine;
        var files = Enumerable.Range(0, 60_000).Select(i => "folder" + i % 300 + "/file" + i + ".txt").ToArray();
        fake.Trees[2] = files.Where((_, i) => i % 2 == 0).Append("folder1").Append("other/x.txt")
            .Select(p => new RevisionTreeNode(p, !p.Contains('.'), 1, DateTime.UtcNow)).ToArray();
        fake.Trees[1] = files.Select(p => new RevisionTreeNode(p, false, 1, DateTime.UtcNow)).ToArray();
        var request = Request(3, files.Select(f => "/" + f).Append("/folder1").ToArray(),
            Enumerable.Range(1, 3).Select(n => new RevisionSummary(n, DateTime.UtcNow.AddDays(n - 3), 1, 1) { SnapshotId = "s" + n }).ToArray());
        var outcome = new RestoreOutcome();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await new RestoreEngine(null!, engine, null!).BringBackMissingAsync(request, outcome, CancellationToken.None);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), clock.Elapsed.ToString());
        Assert.Empty(fake.Listed); // no folder on its own
        Assert.Equal(60_001, outcome.BroughtBack);
        Assert.Equal((2, 30_001), (fake.Restores[0].Revision, fake.Restores[0].Patterns.Length));
        Assert.Null(fake.Restores[0].Leaves); // folder1, a folder
        Assert.Equal((1, 30_000), (fake.Restores[1].Revision, fake.Restores[1].Patterns.Length));
        Assert.DoesNotContain("/other/x.txt", fake.Restores[0].Patterns);
    }

    [Fact]
    public async Task Pause_holds_the_search_between_revisions()
    {
        var engine = DispatchProxy.Create<IBackupEngine, Earlier>();
        var fake = (Earlier)(object)engine;
        fake.Folders[(1, "")] = new[] { new RevisionDirEntry("a.txt", false, 1, DateTime.UtcNow) };
        var control = new RestoreControl();
        control.Pause();
        var request = Request(3, new[] { "/a.txt" },
            Enumerable.Range(1, 3).Select(n => new RevisionSummary(n, DateTime.UtcNow.AddDays(n - 3), 1, 1) { SnapshotId = "s" + n }).ToArray(), control);
        var outcome = new RestoreOutcome();
        var search = new RestoreEngine(null!, engine, null!).BringBackMissingAsync(request, outcome, CancellationToken.None);
        await Task.Delay(300);
        Assert.False(search.IsCompleted);
        Assert.Empty(fake.Listed);                 // nothing read while paused
        Assert.Equal(RestoreControlState.Paused, control.State);
        control.Resume();
        await search.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, outcome.BroughtBack);
        Assert.Same(control, fake.Controls.Single()); // the copy's restore pauses too
    }

    [AvaloniaFact]
    public void The_note_points_to_the_next_step_only_with_an_earlier_revision()
    {
        using var vm = new RestoreViewModel { CurrentStep = RestoreViewModel.Step.PickRevision };
        var lacking = new RevisionSummary(2, DateTime.UtcNow, 10, 100) { SnapshotId = "b", NotRead = 1, NotReadItems = new[] { "/a.txt" } };
        var oldest = new RevisionSummary(1, DateTime.UtcNow.AddDays(-1), 10, 100) { SnapshotId = "a", NotRead = 1, NotReadItems = new[] { "/b.txt" } };
        vm.Revisions.Add(lacking);
        vm.Revisions.Add(oldest);
        vm.SelectedRevision = lacking;
        Assert.EndsWith("• a.txt\nIn the next step each is shown in its folder, marked Not saved: tick those you want back from an earlier revision.", vm.SelectedRevisionIncompleteHelp);
        vm.SelectedRevision = oldest;                // nothing before #1 to look in
        Assert.EndsWith("• b.txt", vm.SelectedRevisionIncompleteHelp);
        vm.SelectedRevision = new RevisionSummary(3, DateTime.UtcNow, 10, 100) { NotRead = 4 }; // counted, not named
        Assert.DoesNotContain("next step", vm.SelectedRevisionIncompleteHelp);
    }

    private static RestoreRequest Request(int revision, string[] bringBack, RevisionSummary[] revisions, RestoreControl? control = null) => new()
    {
        Backup = new Backup { Name = "Docs" },
        SourcePath = "/home/me/docs",
        Destination = new Destination { Name = "Local" },
        StorageName = "default",
        Revision = revision,
        TargetPath = @"T:\target",
        BringBack = bringBack,
        EarlierRevisions = revisions,
        Control = control,
    };

    public class Earlier : DispatchProxy
    {
        public Dictionary<(int, string), RevisionDirEntry[]> Folders = new();
        public Dictionary<int, RevisionTreeNode[]> Trees = new();
        public HashSet<string> AlreadyThere = new();
        /// <summary>What a revision has and can't give: files, also in folders asked for.</summary>
        public Dictionary<int, string[]> Damaged = new();
        /// <summary>Folders that can't be read there.</summary>
        public HashSet<(int, string)> Unlisted = new();
        /// <summary>Listing throws this.</summary>
        public string? Fails;
        /// <summary>The place restored to refuses everything.</summary>
        public string? Refused;
        public List<(int Revision, string Folder)> Listed = new();
        public List<(int Revision, string? SnapshotId, string[] Patterns, string[]? Leaves, bool Overwrite, string Target)> Restores = new();
        public List<RestoreControl?> Controls = new();

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IBackupEngine.ListSnapshotDirectoryAsync))
            {
                var (revision, folder) = ((int)args![4]!, (string)args[5]!);
                Listed.Add((revision, folder));
                if (Fails is { } why) throw new System.IO.IOException(why);
                if (Unlisted.Contains((revision, folder))) ((Action?)args[8])?.Invoke();
                return Task.FromResult<IReadOnlyList<RevisionDirEntry>?>(Folders.TryGetValue((revision, folder), out var entries) ? entries : null);
            }
            if (method.Name == nameof(IBackupEngine.ListSnapshotTreeAsync))
                return Task.FromResult<IReadOnlyList<RevisionTreeNode>?>(Trees.GetValueOrDefault((int)args![4]!));
            if (method.Name == nameof(IBackupEngine.RestoreFilesAsync))
            {
                var patterns = ((IReadOnlyList<string>)args![5]!).ToArray();
                Restores.Add(((int)args[4]!, (string?)args[10], patterns, ((IReadOnlyList<string>?)args[9])?.ToArray(), (bool)args[11]!, (string)args[6]!));
                Controls.Add(args.OfType<RestoreControl>().FirstOrDefault());
                if (Refused is { } reason)
                {
                    Controls[^1]?.Failed();
                    return Task.FromResult(new RestoreOpResult(patterns.Length, 0, 0, 0, RestoreTerminalStatus.Error, reason));
                }
                var damaged = Damaged.GetValueOrDefault((int)args[4]!, []);
                // As the engine: a folder's damaged files are named, the folder is restored.
                var names = patterns.Select(p => p.Trim('/')).ToArray();
                var putBack = names.Where(p => !AlreadyThere.Contains("/" + p) && !damaged.Contains(p)).ToHashSet();
                return Task.FromResult(new RestoreOpResult(patterns.Length, putBack.Count, 0, 0,
                    putBack.Count == 0 && damaged.Length > 0 ? RestoreTerminalStatus.Error
                    : putBack.Count == patterns.Length && damaged.Length == 0 ? RestoreTerminalStatus.Success : RestoreTerminalStatus.Warning, null)
                    { NotRestored = damaged, PutBack = putBack });
            }
            throw new InvalidOperationException("Unexpected engine operation: " + method.Name);
        }
    }
}
