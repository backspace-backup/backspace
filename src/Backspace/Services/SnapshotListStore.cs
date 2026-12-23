using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>
/// What each destination held when it was last reached (U367, owner, 23
/// December 2026): its backups' dates, sizes and computers, without a file's
/// name. Restore files shows it at once, instead of an empty page, while the
/// destination answers or when it is away (a drive not connected, no network).
/// Nothing is restored from it: the destination must be there for that.
/// <para>Written after each reading of a destination, and kept up to date by
/// this computer's own backups and cleanups. A cache like the change lists
/// beside it (<see cref="ChangePlanStore"/>), in the owner's local folder:
/// losing it costs one reading. A service on Windows writes there too, and
/// the window reads it (the folder's own rights are inherited).</para>
/// </summary>
internal sealed class SnapshotListStore(string directory)
{
    /// <summary>What a destination held, as of <paramref name="AsOfUtc"/>.</summary>
    internal sealed record Saved(DateTime AsOfUtc, IReadOnlyList<ResticEngine.PlanSnapshot> Snapshots);

    private sealed record FileContent(int Version, string Place, DateTime AsOfUtc, List<Entry> Snapshots);
    private sealed record Entry(string Id, long Time, long Files, long Bytes, long Errors, string? Host, string[] Tags);

    private const int CurrentVersion = 1;
    private static readonly object Gate = new();

    internal static SnapshotListStore ForOwner() => new(ChangePlanStore.LocalFolder("snapshot-lists"));

    private string PathFor(string repoId)
        => Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(repoId)))[..24].ToLowerInvariant() + ".json.br");

    /// <summary>Where the destination keeps its backups, so a list read before
    /// it was pointed elsewhere is not taken for the new place's. A drive's
    /// letter is left out: the same drive may get another.</summary>
    internal static string PlaceOf(Destination destination)
    {
        var path = (destination.PathOrSubpath ?? "").Trim().Replace('\\', '/').Trim('/');
        if (destination.Kind == DestinationKind.ExternalDrive && path.Length > 1 && path[1] == ':') path = path[2..].Trim('/');
        var place = string.Join('\n', destination.Kind, path, destination.S3Endpoint is { Length: > 0 } ? destination.S3Address : "",
            destination.S3Bucket, destination.CloudAccountId, destination.ExpectedVolumeLabel);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(place)))[..24];
    }

    /// <summary>The list saved for this destination, or null when there is
    /// none, or only one of another place.</summary>
    internal Saved? Read(string repoId, Destination destination)
    {
        var content = Load(repoId);
        return content is null || content.Place != PlaceOf(destination) ? null
            : new(content.AsOfUtc, content.Snapshots.Select(s => new ResticEngine.PlanSnapshot(s.Id, s.Time, s.Files, s.Bytes, [], s.Host)
                { Errors = s.Errors, Tags = s.Tags }).ToList());
    }

    /// <summary>Saves a complete list read from the destination, begun at
    /// <paramref name="listedUtc"/>. Skipped when a backup or cleanup has
    /// changed the saved one since: that one is newer.</summary>
    internal void Write(string repoId, Destination destination, IEnumerable<ResticEngine.PlanSnapshot> snapshots, DateTime listedUtc)
    {
        lock (Gate)
        {
            var place = PlaceOf(destination);
            if (Load(repoId) is { } newer && newer.Place == place && newer.AsOfUtc > listedUtc) return;
            Store(repoId, new(CurrentVersion, place, listedUtc, snapshots.Select(Of).ToList()));
        }
    }

    /// <summary>Whether a backup can be added to the saved list; without one,
    /// the destination is read once after the backup.</summary>
    internal bool Has(string repoId, Destination destination) => Read(repoId, destination) is not null;

    internal void Added(string repoId, ResticEngine.PlanSnapshot snapshot)
        => Change(repoId, list => { list.RemoveAll(s => s.Id == snapshot.Id); list.Add(Of(snapshot)); return true; });

    /// <summary>These backups were removed: whole ids, or the first
    /// characters restic prints.</summary>
    internal void Removed(string repoId, IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0) return;
        var whole = ids.Where(ResticEngine.IsValidSnapshotId).ToHashSet(StringComparer.Ordinal);
        var starts = ids.Where(id => id.Length is >= 8 and < 64).ToList();
        Change(repoId, list => { list.RemoveAll(s => whole.Contains(s.Id) || starts.Any(start => s.Id.StartsWith(start, StringComparison.Ordinal))); return true; });
    }

    /// <summary>Backups moved from one plan's label to another's.</summary>
    internal void Relabelled(string repoId, string added, string removed, IReadOnlyCollection<string> ids)
    {
        var moved = ids.ToHashSet(StringComparer.Ordinal);
        Change(repoId, list =>
        {
            for (var i = 0; i < list.Count; i++)
                if (moved.Contains(list[i].Id)) list[i] = list[i] with { Tags = [.. list[i].Tags.Where(t => t != removed && t != added), added] };
            return true;
        });
    }

    /// <summary>The saved list no longer says what the destination holds.</summary>
    internal void Forget(string repoId)
    {
        lock (Gate)
            try { File.Delete(PathFor(repoId)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Change(string repoId, Func<List<Entry>, bool> change)
    {
        lock (Gate)
            if (Load(repoId) is { } content && change(content.Snapshots)) Store(repoId, content with { AsOfUtc = DateTime.UtcNow });
    }

    private static Entry Of(ResticEngine.PlanSnapshot s) => new(s.Id, s.UnixTimeMs, s.TotalFiles, s.TotalBytes, s.Errors, s.Hostname,
        s.Tags.Where(t => t.StartsWith("plan:", StringComparison.Ordinal)).ToArray());

    private FileContent? Load(string repoId)
    {
        try
        {
            var path = PathFor(repoId);
            if (!File.Exists(path)) return null;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new BrotliStream(file, CompressionMode.Decompress);
            var content = JsonSerializer.Deserialize<FileContent>(reader);
            return content is { Version: CurrentVersion, Place: not null, Snapshots: not null }
                && content.Snapshots.All(s => ResticEngine.IsValidSnapshotId(s?.Id) && s!.Tags is not null
                    && s.Time is > -62_135_596_800_000 and < 253_402_300_800_000) ? content : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException) { return null; }
    }

    private void Store(string repoId, FileContent content)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var path = PathFor(repoId);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new BrotliStream(file, CompressionLevel.Fastest))
                JsonSerializer.Serialize(writer, content);
            File.Move(temporary, path, overwrite: true);
            // Destinations removed long ago, and writes cut short.
            foreach (var old in Directory.EnumerateFiles(directory, "*.json.br"))
                if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-400)) File.Delete(old);
            foreach (var old in Directory.EnumerateFiles(directory, "*.tmp"))
                if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-1)) File.Delete(old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLogger.For(nameof(SnapshotListStore)).Debug(ex, "The list of a destination's backups could not be saved"); }
    }

    /// <summary>The backups <c>restic forget</c> says it removes, read from its
    /// output: after "remove 3 snapshots:", a table whose lines start with
    /// each one's first characters, then "3 snapshots".</summary>
    internal sealed class ForgetReader
    {
        private readonly List<string> _ids = new();
        private int _expected;
        private bool _reading;
        /// <summary>The ids, or null when the table wasn't read as expected.</summary>
        internal IReadOnlyList<string>? Ids => _ids.Count == _expected ? _ids : null;

        internal void Accept(string line)
        {
            if (line.StartsWith("remove ", StringComparison.Ordinal) && line.EndsWith(" snapshots:", StringComparison.Ordinal)
                && int.TryParse(line.AsSpan(7, line.Length - 7 - 11), out var count)) { _expected += count; _reading = true; return; }
            if (!_reading) return;
            var end = line.IndexOf(' ');
            if (end == 8 && line.AsSpan(0, 8).IndexOfAnyExcept("0123456789abcdef") < 0) _ids.Add(line[..8]);
            else if (line.EndsWith(" snapshots", StringComparison.Ordinal) && char.IsAsciiDigit(line[0])) _reading = false;
        }
    }
}
