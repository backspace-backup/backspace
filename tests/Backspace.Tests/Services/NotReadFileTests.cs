using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U421 (owner, 19 December 2026): what a backup could not read is
/// no longer listed in the snapshot's record, which every listing of the
/// destination reads, but in a file at the top of the revision,
/// <c>.backspace-not-read.txt</c>, read only when the revision is picked. The
/// file is not one of the source's files: it is never listed, counted as a
/// change, or restored with a whole disk.</summary>
public sealed class NotReadFileTests
{
    private const string Snapshot = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public void The_file_is_read_as_restic_writes_it()
    {
        // restic's errorItemsText: a # header, one item per line, an item with
        // a line break or starting with " or # as a JSON string. Windows line
        // ends are read too.
        var text = "# Written by Backspace: the files and folders this backup could not read.\n"
            + "# This is not one of your files. You can ignore it, or delete it after a restore.\n"
            + "# One per line; a name with a line break, or starting with \" or #, is written as a JSON string.\n"
            + "C:\\Users\\me\\accounts.xlsx\r\n"
            + "/home/me/notes\n"
            + JsonSerializer.Serialize("line\nbreak") + "\n"
            + JsonSerializer.Serialize("#hash") + "\n"
            + JsonSerializer.Serialize("\"quoted") + "\n"
            + "\n";
        Assert.Equal(new[] { "C:\\Users\\me\\accounts.xlsx", "/home/me/notes", "line\nbreak", "#hash", "\"quoted" },
            ResticEngine.ParseNotReadFile(text));
        Assert.Empty(ResticEngine.ParseNotReadFile("# only the header\n"));
        Assert.Equal(".backspace-not-read.txt", ResticEngine.NotReadFileName);
        Assert.Equal("/.backspace-not-read.txt", ResticEngine.NotReadFilePath);
    }

    [Fact]
    public void A_whole_disk_listing_leaves_the_file_out()
    {
        // A source that is the whole disk on Linux or macOS ("/") lists the
        // top of the revision, where the file is.
        var listing = new ResticEngine.SnapshotTreeListing("/", Snapshot);
        listing.Accept(JsonSerializer.Serialize(new { struct_type = "snapshot", id = Snapshot }));
        listing.Accept(Node("/", "dir"));
        listing.Accept(Node("/.backspace-not-read.txt", "file", 300));
        listing.Accept(Node("/etc", "dir"));
        listing.Accept(Node("/etc/hosts", "file", 10));
        // A file of that name below the top is the user's.
        listing.Accept(Node("/etc/.backspace-not-read.txt", "file", 20));
        Assert.True(listing.IsComplete);
        Assert.Equal(new[] { "", "etc", "etc/hosts", "etc/.backspace-not-read.txt" }, listing.Nodes.Select(n => n.Path));
    }

    [Fact]
    public void The_file_is_not_a_change_of_the_backup()
    {
        Assert.Null(BackupLiveProgress.FileLine("+    /.backspace-not-read.txt"));
        Assert.Null(BackupLiveProgress.FileLine("-    /.backspace-not-read.txt"));
        Assert.Null(BackupLiveProgress.FileLine("M    /.backspace-not-read.txt"));
        Assert.Null(BackupLiveProgress.ListedFileLine(Node("/.backspace-not-read.txt", "file", 300)));
        // The user's own file of that name, in a folder, still is.
        Assert.NotNull(BackupLiveProgress.FileLine("+    /home/me/.backspace-not-read.txt"));
        Assert.NotNull(BackupLiveProgress.FileLine("+    /home/me/report.txt"));
    }

    [Fact]
    public void Restoring_a_whole_disk_leaves_the_file_out()
    {
        var repository = new ResticRepository("C:/repo", "password", [], []);
        string[] Arguments(string snapshot, string? includeFile)
            => ResticEngine.BuildStreamingRestoreStartInfo("restic", repository, snapshot, "C:/target", includeFile).ArgumentList.ToArray();

        var whole = Arguments(Snapshot + ":/", null);
        Assert.Equal("/.backspace-not-read.txt", whole[Array.IndexOf(whole, "--exclude") + 1]);
        // A source below the top doesn't hold the file: nothing to leave out.
        Assert.DoesNotContain("--exclude", Arguments(Snapshot + ":/C/Users/me", null));
        // Files picked one by one: only those are restored, and restic takes
        // either includes or excludes.
        var picked = Arguments(Snapshot + ":/", "C:/include.txt");
        Assert.Contains("--include-file", picked);
        Assert.DoesNotContain("--exclude", picked);
    }

    [Fact]
    public async Task A_revision_reads_its_list_once_when_asked()
    {
        var reads = 0;
        var source = new NotReadItemsSource(async ct =>
        {
            Interlocked.Increment(ref reads);
            await Task.Yield();
            return new[] { "/accounts.xlsx" };
        });
        var revision = new RevisionSummary(2, DateTime.UtcNow, 10, 100) { SnapshotId = Snapshot, NotRead = 1, NotReadSource = source };
        Assert.Empty(revision.NotReadItems);   // not read yet
        Assert.Equal(new[] { "/accounts.xlsx" }, await revision.NotReadItemsAsync(CancellationToken.None));
        // A copy of the revision (the window keeps several) shares what was read.
        var copy = revision with { Number = 3 };
        Assert.Equal(new[] { "/accounts.xlsx" }, copy.NotReadItems);
        Assert.Equal(new[] { "/accounts.xlsx" }, await copy.NotReadItemsAsync(CancellationToken.None));
        Assert.Equal(1, reads);
        // Listed in the record (a revision made by restic 0.19.1-backspace.19
        // or earlier): nothing to read.
        var older = new RevisionSummary(1, DateTime.UtcNow, 10, 100) { NotRead = 1, NotReadItems = new[] { "/old.txt" } };
        Assert.Equal(new[] { "/old.txt" }, await older.NotReadItemsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_list_that_cannot_be_read_is_empty_and_read_again_later()
    {
        var reads = 0;
        var source = new NotReadItemsSource(ct => ++reads == 1
            ? Task.FromException<IReadOnlyList<string>>(new System.IO.IOException("destination out of reach"))
            : Task.FromResult<IReadOnlyList<string>>(new[] { "/accounts.xlsx" }));
        var revision = new RevisionSummary(2, DateTime.UtcNow, 10, 100) { NotRead = 1, NotReadSource = source };
        // The revision is still shown as incomplete, with its count.
        Assert.Empty(await revision.NotReadItemsAsync(CancellationToken.None));
        Assert.True(revision.IsIncomplete);
        Assert.Equal(new[] { "/accounts.xlsx" }, await revision.NotReadItemsAsync(CancellationToken.None));
        Assert.Equal(2, reads);
        // Cancelled: said so, not taken for an empty list.
        var cancelled = new RevisionSummary(2, DateTime.UtcNow, 10, 100)
            { NotRead = 1, NotReadSource = new NotReadItemsSource(ct => Task.FromCanceled<IReadOnlyList<string>>(new CancellationToken(true))) };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.NotReadItemsAsync(CancellationToken.None));
    }

    private static string Node(string path, string type, long size = 0) => JsonSerializer.Serialize(new { struct_type = "node", path, type, size });
}
