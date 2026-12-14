using System;
using System.Collections.Generic;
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
        await _engine.EnsureInitializedAsync(backup, sourcePath, destination, storageName, ct);
        var revisions = await _engine.ListSnapshotsAsync(backup, sourcePath, destination, storageName, ct);
        _log.Information("Listed {Count} revisions for {Backup} at {Dest}",
            revisions.Count, backup.Name, destination.Name);
        return revisions;
    }

    public async Task<IReadOnlyList<RevisionFile>> ListFilesAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        int revision, CancellationToken ct, string? expectedSnapshotId = null)
    {
        await _engine.EnsureInitializedAsync(backup, sourcePath, destination, storageName, ct);
        var files = await _engine.ListSnapshotFilesAsync(
            backup, sourcePath, destination, storageName, revision, ct, expectedSnapshotId);
        _log.Information("Listed {Count} files for {Backup} revision {Rev}",
            files.Count, backup.Name, revision);
        return files;
    }
}

public readonly record struct RevisionSummary(int Number, DateTime CreatedUtc, int FileCount, long TotalBytes)
{
    /// <summary>Immutable engine identity. Number is only a display position and can change after retention.</summary>
    public string? SnapshotId { get; init; }
    /// <summary>The computer the backup was made on (U217).</summary>
    public string? Hostname { get; init; }
    /// <summary>The files and folders the backup that made this revision
    /// could not read, or not completely (U403): missing from it, or saved
    /// without part of their contents. Recorded in the revision itself, so
    /// any computer sees it; 0 for a revision made before 1.12.1.</summary>
    public int NotRead { get; init; }
    /// <summary>When it was made, in this computer's time, as Restore lists it.</summary>
    public DateTime CreatedLocal => CreatedUtc.ToLocalTime();
    /// <summary>Some files or folders could not be read for this revision.</summary>
    public bool IsIncomplete => NotRead > 0;
    /// <summary>"12 not read", beside the revision's date.</summary>
    public string IncompleteLabel => IsIncomplete ? Backspace.Localization.Tr.Plural("Code_Restore_NotRead", NotRead) : "";
    /// <summary>What an incomplete revision means, on hover and below the list.</summary>
    public string IncompleteHelp => IsIncomplete
        ? Backspace.Localization.Tr.Plural("Code_Restore_RevisionIncomplete", NotRead, Number, CreatedUtc.ToLocalTime())
        : "";
}
public readonly record struct RevisionFile(string Path, long SizeBytes, DateTime ModifiedUtc)
{
    /// <summary>restic's type when the backup holds this entry as something
    /// other than a file or a folder ("chardev", "fifo"…): no contents were
    /// saved for it (U368). Null for a file.</summary>
    public string? Special { get; init; }
}
