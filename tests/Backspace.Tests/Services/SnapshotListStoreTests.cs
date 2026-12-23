using System;
using System.IO;
using System.Linq;
using Backspace.Models;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U367: what a destination held when it was last reached, shown
/// while it answers or when it is away.</summary>
public sealed class SnapshotListStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "backspace-lists-" + Guid.NewGuid().ToString("N"));
    private readonly SnapshotListStore _store;
    private readonly Destination _disk = new() { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = "/backups/disk" };
    public SnapshotListStoreTests() => _store = new(_folder);
    public void Dispose() { if (Directory.Exists(_folder)) Directory.Delete(_folder, true); }

    private static readonly DateTime Listed = new(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc);
    private static string Id(char c) => new(c, 64);
    private static ResticEngine.PlanSnapshot Snap(char id, int day, string plan = "plan:docs", long errors = 0)
        => new(Id(id), new DateTimeOffset(2026, 12, day, 6, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), 12, 3_400, ["/home/me/docs"], "LAPTOP")
            { Errors = errors, Tags = [plan, "created-by:backspace"] };

    [Fact]
    public void What_was_read_is_given_back_without_a_folders_name()
    {
        _store.Write("repo", _disk, [Snap('a', 18, errors: 2), Snap('b', 19)], Listed);
        var saved = _store.Read("repo", _disk)!;
        Assert.Equal(Listed, saved.AsOfUtc);
        Assert.Equal(new[] { Id('a'), Id('b') }, saved.Snapshots.Select(s => s.Id));
        var first = saved.Snapshots[0];
        Assert.Equal((12, 3_400, 2, "LAPTOP"), (first.TotalFiles, first.TotalBytes, first.Errors, first.Hostname));
        Assert.Equal(new[] { "plan:docs" }, first.Tags);
        Assert.Empty(first.Paths);
        Assert.Null(_store.Read("another", _disk));
    }

    [Fact]
    public void A_destination_pointed_elsewhere_has_no_saved_list_but_a_drive_with_another_letter_has()
    {
        _store.Write("repo", _disk, [Snap('a', 18)], Listed);
        Assert.Null(_store.Read("repo", new() { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = "/backups/other" }));
        Destination Drive(string path, string label) => new() { Name = "USB", Kind = DestinationKind.ExternalDrive, PathOrSubpath = path, ExpectedVolumeLabel = label };
        _store.Write("usb", Drive(@"E:\Backups", "BACKUP"), [Snap('c', 18)], Listed);
        Assert.NotNull(_store.Read("usb", Drive(@"F:\Backups", "BACKUP")));
        Assert.Null(_store.Read("usb", Drive(@"E:\Backups", "OTHER")));
    }

    [Fact]
    public void This_computers_own_backups_and_cleanups_keep_it_up_to_date()
    {
        _store.Added("repo", Snap('z', 20)); // nothing read yet: nothing to add to
        Assert.False(_store.Has("repo", _disk));
        _store.Write("repo", _disk, [Snap('a', 17), Snap('b', 18), Snap('c', 19, "plan:old")], Listed);
        _store.Added("repo", Snap('d', 20));
        _store.Added("repo", Snap('d', 20)); // once
        _store.Removed("repo", [Id('a'), Id('b')[..8]]);
        _store.Relabelled("repo", "plan:docs", "plan:old", [Id('c')]);
        var saved = _store.Read("repo", _disk)!;
        Assert.Equal(new[] { Id('c'), Id('d') }, saved.Snapshots.Select(s => s.Id));
        Assert.All(saved.Snapshots, s => Assert.Equal(new[] { "plan:docs" }, s.Tags));
        Assert.True(saved.AsOfUtc > Listed);

        // A reading begun before those changes is older: it doesn't undo them.
        _store.Write("repo", _disk, [Snap('a', 17)], Listed);
        Assert.Equal(2, _store.Read("repo", _disk)!.Snapshots.Count);
        _store.Write("repo", _disk, [Snap('a', 17)], DateTime.UtcNow.AddSeconds(1));
        Assert.Single(_store.Read("repo", _disk)!.Snapshots);
        _store.Forget("repo");
        Assert.Null(_store.Read("repo", _disk));
    }

    [Fact]
    public void A_damaged_file_is_no_list_and_is_written_again()
    {
        _store.Write("repo", _disk, [Snap('a', 18)], Listed);
        var file = Assert.Single(Directory.GetFiles(_folder));
        foreach (var damage in new[] { Array.Empty<byte>(), "not a list"u8.ToArray(), File.ReadAllBytes(file)[..20] })
        {
            File.WriteAllBytes(file, damage);
            Assert.Null(_store.Read("repo", _disk));
            _store.Added("repo", Snap('b', 19));
            Assert.Null(_store.Read("repo", _disk));
        }
        _store.Write("repo", _disk, [Snap('a', 18)], Listed);
        Assert.NotNull(_store.Read("repo", _disk));
        Assert.Single(Directory.GetFiles(_folder)); // no write left half done
    }

    [Fact]
    public void Restics_own_words_tell_which_backups_a_cleanup_removed()
    {
        var reader = new SnapshotListStore.ForgetReader();
        foreach (var line in new[]
        {
            "Applying Policy: keep 2 latest snapshots",
            "keep 2 snapshots:",
            "ID        Time                 Host        Tags        Reasons        Paths",
            "---------------------------------------------------------------",
            "aaaaaaaa  2026-12-19 08:00:00  LAPTOP      plan:x      last snapshot  /docs",
            "bbbbbbbb  2026-12-20 08:00:00  LAPTOP      plan:x      last snapshot  /docs",
            "---------------------------------------------------------------",
            "2 snapshots", "",
            "remove 2 snapshots:",
            "ID        Time                 Host        Tags        Paths  Size",
            "---------------------------------------------------------------",
            "cccccccc  2026-12-17 08:00:00  LAPTOP      plan:x      /docs",
            "                                           created-by",
            "dddddddd  2026-12-18 08:00:00  LAPTOP      plan:x      /docs",
            "---------------------------------------------------------------",
            "2 snapshots", "",
            "eeeeeeee  not in the table",
        }) reader.Accept(line);
        Assert.Equal(new[] { "cccccccc", "dddddddd" }, reader.Ids);

        // A table that doesn't hold what it announces is not guessed at.
        var cut = new SnapshotListStore.ForgetReader();
        foreach (var line in new[] { "remove 3 snapshots:", "cccccccc  2026-12-17", "3 snapshots" }) cut.Accept(line);
        Assert.Null(cut.Ids);
        Assert.Empty(new SnapshotListStore.ForgetReader().Ids!); // nothing removed
    }
}
