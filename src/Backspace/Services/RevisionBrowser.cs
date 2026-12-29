using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Serilog;

namespace Backspace.Services;

/// <summary>
/// Reads revision lists and file lists for a backup's destination.
/// Engine-agnostic: every call routes through
/// <see cref="IBackupEngine.ListSnapshotsAsync"/> /
/// <see cref="IBackupEngine.ListSnapshotFilesAsync"/>. The browser keeps
/// the destination-paired ergonomic API the UI was built against and
/// adds nothing of its own beyond log statements — the engine owns
/// the storage-format details.
/// </summary>
public sealed class RevisionBrowser
{
    private static ILogger _log => AppLogger.For<RevisionBrowser>();

    private readonly IBackupEngine _engine;
    private readonly SecretsStore _secrets;

    public RevisionBrowser(IBackupEngine engine, SecretsStore secrets)
    {
        _engine = engine;
        _secrets = secrets;
    }

    public async Task<IReadOnlyList<RevisionSummary>> ListRevisionsAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        CancellationToken ct)
    {
        var revisions = await _engine.ListSnapshotsAsync(backup, sourcePath, destination, storageName, ct);
        _log.Information("Listed {Count} revisions for {Backup} at {Dest}",
            revisions.Count, backup.Name, destination.Name);
        return revisions;
    }

    /// <summary>A folder's whole history (<see cref="IBackupEngine.ListHistoryAsync"/>).</summary>
    public async Task<IReadOnlyList<RevisionSummary>> ListHistoryAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        CancellationToken ct)
    {
        var revisions = await _engine.ListHistoryAsync(backup, sourcePath, destination, storageName, ct);
        _log.Information("Listed {Count} revisions for {Backup} at {Dest}",
            revisions.Count, backup.Name, destination.Name);
        return revisions;
    }

    /// <summary>What the destination held when it was last reached (U367).</summary>
    public SavedHistory? SavedHistoryOf(Backup backup, string sourcePath, Destination destination, string storageName)
        => _engine.SavedHistoryOf(backup, sourcePath, destination, storageName);

    public async Task<IReadOnlyList<RevisionFile>> ListFilesAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        int revision, CancellationToken ct, string? expectedSnapshotId = null)
    {
        var files = await _engine.ListSnapshotFilesAsync(
            backup, sourcePath, destination, storageName, revision, ct, expectedSnapshotId);
        _log.Information("Listed {Count} files for {Backup} revision {Rev}",
            files.Count, backup.Name, revision);
        return files;
    }

    /// <summary>The revision's whole tree, shared between several listings,
    /// its entries heard as they come (U405).</summary>
    public async Task<IReadOnlyList<RevisionTreeNode>> ListTreeAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        int revision, string? expectedSnapshotId, Action<IReadOnlyList<RevisionTreeNode>> onNodes, CancellationToken ct)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var tree = await _engine.ListSnapshotTreeAsync(backup, sourcePath, destination, storageName, revision, ct,
                expectedSnapshotId, progress: null, onNodes: onNodes)
            ?? throw new System.IO.IOException("The backup engine could not list this snapshot's files. Open Activity & logs for details.");
        _log.Information("Read the tree of {Backup} revision {Rev}: {Count} entries in {Ms} ms",
            backup.Name, revision, tree.Count, clock.ElapsedMilliseconds);
        return tree;
    }

    /// <summary>One folder's items in a revision ("" for the source itself),
    /// to show it before the whole tree is read (U405).</summary>
    public async Task<IReadOnlyList<RevisionDirEntry>> ListFolderAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        int revision, string? expectedSnapshotId, string folder, CancellationToken ct)
    {
        return await _engine.ListSnapshotDirectoryAsync(backup, sourcePath, destination, storageName, revision, folder, ct, expectedSnapshotId)
            ?? throw new System.IO.IOException("The backup engine could not list this folder. Open Activity & logs for details.");
    }
}

/// <summary>A folder's history as its destination held it at <paramref name="AsOfUtc"/>.</summary>
public sealed record SavedHistory(DateTime AsOfUtc, IReadOnlyList<RevisionSummary> Revisions);

public readonly record struct RevisionSummary(int Number, DateTime CreatedUtc, int FileCount, long TotalBytes)
{
    /// <summary>Immutable engine identity. Number is only a display position and can change after retention.</summary>
    public string? SnapshotId { get; init; }
    /// <summary>The computer the backup was made on (U217).</summary>
    public string? Hostname { get; init; }
    /// <summary>The earlier computer's folder it was backed up from, when the
    /// history starts with that computer's (U367); null for the folder's own.</summary>
    public string? EarlierFolder { get; init; }
    /// <summary>The computer it was made on, when that is another one than
    /// this and the history holds more than one computer's (U367).</summary>
    public string? MadeOn { get; init; }
    /// <summary>"on OLD-PC", beside the revision's date.</summary>
    public string MadeOnLabel => MadeOn is null ? "" : Backspace.Localization.Tr.Format("Code_Restore_MadeOn", MadeOn);
    /// <summary>That name after the revision's date, in the same line.</summary>
    public string MadeOnSuffix => MadeOn is null ? "" : "    " + MadeOnLabel;
    /// <summary>The files and folders the backup that made this revision
    /// could not read, or not completely (U403): missing from it, or saved
    /// without part of their contents. Recorded in the revision itself, so
    /// any computer sees it; 0 for a revision made before 1.13.0.</summary>
    public int NotRead { get; init; }
    /// <summary>It names every item its backup could not read: any other
    /// that it lacks was not there. False for a revision made before 1.15.0.</summary>
    public bool NamesNotRead { get; init; }
    /// <summary>Which they are, as paths in the source ("/Documents/report.docx",
    /// "/" for the source itself), each once, every one since restic
    /// 0.19.1-backspace.16, the first 1000 before (U403). Empty for
    /// a revision made before 1.14.0, and for one made since 1.23.0 until
    /// <see cref="NotReadItemsAsync"/> has read them (U421).</summary>
    public IReadOnlyList<string> NotReadItems { get => _notReadItems is { Count: > 0 } listed ? listed : NotReadSource?.Items ?? []; init => _notReadItems = value; }
    private readonly IReadOnlyList<string>? _notReadItems;
    /// <summary>Where they are read from when the revision keeps them in a
    /// file of its own rather than in its record (U421); null otherwise.</summary>
    // A way to read them, not data: a restore check's saved record keeps the
    // revision without it (it could not be read back).
    [System.Text.Json.Serialization.JsonIgnore] public NotReadItemsSource? NotReadSource { get; init; }
    /// <summary><see cref="NotReadItems"/>, read first when the revision keeps
    /// them in a file. A list that can't be read is empty: the revision is
    /// still shown as incomplete, with its count.</summary>
    public async Task<IReadOnlyList<string>> NotReadItemsAsync(CancellationToken ct)
    {
        if (_notReadItems is { Count: > 0 } || NotReadSource is null) return NotReadItems;
        try { return await NotReadSource.ReadAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.For<RevisionSummary>().Warning(ex, "Could not read which files revision {Number} lacks", Number);
            return [];
        }
    }
    /// <summary>The first of them, one per line, below the list of revisions;
    /// "and 12 more" after the eighth.</summary>
    public string NotReadList
    {
        get
        {
            var items = NotReadItems;
            if (items.Count == 0) return "";
            var lines = items.Take(NotReadListShown).Select(item => "• " + (item == "/" ? item : item.Trim('/').Replace('/', System.IO.Path.DirectorySeparatorChar))).ToList();
            if (items.Count > NotReadListShown)
                lines.Add(Backspace.Localization.Tr.Format("Code_Restore_AndMoreNotRead", items.Count - NotReadListShown));
            return string.Join("\n", lines);
        }
    }
    internal const int NotReadListShown = 8;
    /// <summary>When it was made, in this computer's time, as Restore lists it.</summary>
    public DateTime CreatedLocal => CreatedUtc.ToLocalTime();
    /// <summary>Some files or folders could not be read for this revision.</summary>
    public bool IsIncomplete => NotRead > 0;
    /// <summary>"12 not read", beside the revision's date.</summary>
    public string IncompleteLabel => IsIncomplete ? Backspace.Localization.Tr.Plural("Code_Restore_NotRead", NotRead) : "";
    /// <summary>What an incomplete revision means, on hover and below the
    /// list, with the items it lacks when the revision names them.</summary>
    public string IncompleteHelp => !IsIncomplete ? ""
        : NotReadItems.Count > 0
            ? Backspace.Localization.Tr.Plural("Code_Restore_RevisionIncompleteListed", NotRead, Number, CreatedUtc.ToLocalTime()) + "\n" + NotReadList
            : Backspace.Localization.Tr.Plural("Code_Restore_RevisionIncomplete", NotRead, Number, CreatedUtc.ToLocalTime());
}
public readonly record struct RevisionFile(string Path, long SizeBytes, DateTime ModifiedUtc)
{
    /// <summary>restic's type when the backup holds this entry as something
    /// other than a file or a folder ("chardev", "fifo"…): no contents were
    /// saved for it (U368). Null for a file.</summary>
    public string? Special { get; init; }
}

/// <summary>Reads, once, which items a revision's backup could not read,
/// when the revision keeps them in a file of its own (U421). A read that
/// failed or was cancelled is tried again at the next ask.</summary>
public sealed class NotReadItemsSource(Func<CancellationToken, Task<IReadOnlyList<string>>> read)
{
    private readonly object _gate = new();
    private Task<IReadOnlyList<string>>? _reading;
    /// <summary>The items once read; null before.</summary>
    public IReadOnlyList<string>? Items { get; private set; }

    public Task<IReadOnlyList<string>> ReadAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            if (_reading is null || _reading.IsFaulted || _reading.IsCanceled) _reading = ReadOnceAsync(ct);
            return _reading;
        }
    }

    private async Task<IReadOnlyList<string>> ReadOnceAsync(CancellationToken ct)
    {
        var items = await read(ct).ConfigureAwait(false);
        Items = items;
        return items;
    }
}
