using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>
/// A backup's snapshots at one destination, matched to its source folders
/// (owner, 2 December 2026, U292: "if we remove a source, at the next backup
/// run it should detect a source is orphan and just clean up everything (no
/// revision of this source should remain, as this is always a user requested
/// change)"). Each source's snapshots carry a label made from the folder's
/// path as written, so:
/// <list type="bullet">
/// <item>A folder re-added with another spelling of the same path
/// (<c>D:\photos</c> for <c>D:\Photos</c>, on Windows) is the same folder: its
/// earlier snapshots get the new label, and Restore and cleanup see one history.</item>
/// <item>A folder no longer in the backup: its snapshots are removed.</item>
/// </list>
/// Done when the source list changed since it was last done here, by the
/// backup's cleanup or the scheduled cleanup.
/// </summary>
public sealed partial class ResticEngine
{
    /// <summary>One label of this backup at this destination and what its snapshots hold.</summary>
    internal sealed record SourceLabel(string PlanId, string? Path, IReadOnlyList<string> SnapshotIds);

    /// <summary>What to do with the labels found: relabel to a current
    /// source's, or remove; the current sources' own labels are left alone.</summary>
    internal sealed record SourcePlan(IReadOnlyList<(SourceLabel From, string ToPlanId)> Relabel, IReadOnlyList<SourceLabel> Remove);

    /// <summary>A snapshot <c>restic forget --dry-run --json</c> lists: kept or removed, and when it was made.</summary>
    internal sealed record ForgetSnapshot(string Id, DateTime TimeUtc, bool Removed, string Plan = "");

    /// <summary>Every snapshot <c>restic forget --dry-run --json</c> lists, kept or removed.</summary>
    internal static List<ForgetSnapshot> ForgetSnapshots(JsonElement groups)
    {
        var all = new List<ForgetSnapshot>();
        foreach (var group in groups.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object) continue;
            foreach (var (list, removed) in new[] { ("keep", false), ("remove", true) })
                if (group.TryGetProperty(list, out var items) && items.ValueKind == JsonValueKind.Array)
                    foreach (var snapshot in items.EnumerateArray())
                        if (snapshot.ValueKind == JsonValueKind.Object && Text(snapshot, "id") is { } id && IsValidSnapshotId(id))
                            all.Add(new(id, Text(snapshot, "time") is { } t && DateTimeOffset.TryParse(t, System.Globalization.CultureInfo.InvariantCulture,
                                System.Globalization.DateTimeStyles.None, out var when) ? when.UtcDateTime : DateTime.MaxValue, removed,
                                Strings(snapshot, "tags").FirstOrDefault(tag => tag.StartsWith("plan:", StringComparison.Ordinal)) ?? ""));
        }
        return all;
    }

    /// <summary>The snapshots <c>restic forget --dry-run --json</c> would remove.</summary>
    internal static List<string> ForgetRemoves(JsonElement groups)
    {
        var ids = new List<string>();
        foreach (var group in groups.EnumerateArray())
            if (group.ValueKind == JsonValueKind.Object && group.TryGetProperty("remove", out var remove) && remove.ValueKind == JsonValueKind.Array)
                foreach (var snapshot in remove.EnumerateArray())
                    if (snapshot.ValueKind == JsonValueKind.Object && Text(snapshot, "id") is { } id && IsValidSnapshotId(id)) ids.Add(id);
        return ids;
    }

    /// <summary>The fingerprint of a backup's source list, as compared.</summary>
    internal static string SourcesFingerprint(Backup backup)
        // As written: another spelling of a folder is a change to act on.
        => string.Join("|", backup.SourcePaths.Order(StringComparer.Ordinal)) + EarlierComputers.FingerprintPart(backup, DateTime.UtcNow);

    /// <summary>The labels of <paramref name="backup"/> at this destination
    /// and storage among restic's snapshot list.</summary>
    internal static List<SourceLabel> SourceLabels(JsonElement list, string planPrefix)
    {
        var byPlan = new Dictionary<string, (HashSet<string> Paths, List<string> Ids)>(StringComparer.Ordinal);
        foreach (var snapshot in list.EnumerateArray())
        {
            if (snapshot.ValueKind != JsonValueKind.Object || Text(snapshot, "id") is not { } id || !IsValidSnapshotId(id)) continue;
            var tags = Strings(snapshot, "tags");
            if (!tags.Contains("created-by:" + InstanceTag, StringComparer.Ordinal)) continue;
            foreach (var tag in tags.Where(t => t.StartsWith("plan:" + planPrefix, StringComparison.Ordinal)
                && t.Length == "plan:".Length + planPrefix.Length + 8))
            {
                if (!byPlan.TryGetValue(tag[5..], out var entry)) byPlan[tag[5..]] = entry = (new(StringComparer.Ordinal), new());
                var paths = Strings(snapshot, "paths");
                entry.Paths.Add(paths.Count == 1 ? paths[0] : "");
                entry.Ids.Add(id);
            }
        }
        // A label whose snapshots don't all hold one folder is left alone.
        return byPlan.Select(p => new SourceLabel(p.Key, p.Value.Paths.Count == 1 && p.Value.Paths.First().Length > 0 ? p.Value.Paths.First() : null, p.Value.Ids)).ToList();
    }

    /// <summary>The labels to relabel or remove for this backup's current sources.</summary>
    internal static SourcePlan PlanSources(IReadOnlyList<SourceLabel> labels, Backup backup, Destination destination, string storageName)
    {
        var relabel = new List<(SourceLabel, string)>();
        var remove = new List<SourceLabel>();
        // Never with no source: nothing tells what the backup holds.
        if (backup.SourcePaths.Count == 0) return new(relabel, remove);
        var own = backup.SourcePaths.ToDictionary(p => MakePlanId(backup, p, destination, storageName), p => p, StringComparer.Ordinal);
        foreach (var label in labels)
        {
            if (own.ContainsKey(label.PlanId) || label.Path is null) continue;
            // An earlier computer's folder not on this one (U367): one said to
            // be a current folder is that folder's history, the keep settings
            // thin it; another stays while kept, then goes like any folder's.
            if (EarlierComputers.OldFolderAt(backup, label.Path, DateTime.UtcNow) is not null) continue;
            if (backup.SourcePaths.FirstOrDefault(s => SamePath(label.Path, s)) is { } same)
                relabel.Add((label, MakePlanId(backup, same, destination, storageName)));
            else remove.Add(label);
        }
        return new(relabel, remove);
    }

    /// <summary>Every folder this backup has backups of here, from the labels
    /// of restic's snapshot list (each holding one folder), with the current
    /// folders and the earlier computers' (U367): erasing the backup erases them all.</summary>
    public async Task<IReadOnlyList<string>> FoldersWithBackupsAsync(Backup backup, Destination destination, string storageName, CancellationToken ct)
    {
        var (restic, repoId, repository) = await PrepareDirectAsync(backup, destination, storageName,
            checkConnection: true, create: false, ct, null).ConfigureAwait(false);
        var planPrefix = MakePlanId(backup, "folder", destination, storageName)[..^8];
        List<SourceLabel>? labels = null;
        var list = new ResticCommand(restic, repository, ["snapshots", "--json", "--no-lock"], ["--tag", "created-by:" + InstanceTag]) { MaximumLine = 64 << 20 };
        var listed = await RunResticAsync(repoId, list, null, ct, onLine: line =>
        {
            if (!line.StandardError && line.Json.ValueKind == JsonValueKind.Array) labels = SourceLabels(line.Json, planPrefix);
        }, gated: false).ConfigureAwait(false);
        if (listed.Cancelled) throw new OperationCanceledException(ct);
        // A listing failure must remain a failure, never "nothing else here".
        if (!listed.Succeeded || labels is null)
            throw ResticFailure("The backup engine could not list this backup's snapshots to find every folder it holds.", listed);
        var folders = backup.SourcePaths.Concat(backup.EarlierComputers.SelectMany(e => e.Folders).Select(f => f.Path)).ToList();
        foreach (var label in labels)
        {
            if (folders.Any(f => MakePlanId(backup, f, destination, storageName) == label.PlanId)) continue;
            // The label is made from the folder's path as restic recorded it.
            if (label.Path is { } path && MakePlanId(backup, path, destination, storageName) == label.PlanId) folders.Add(path);
            else _log.Warning("Backup {Backup}: {Count} snapshots at {Destination} hold no single folder Backspace can name; left in place",
                backup.Name, label.SnapshotIds.Count, destination.Name);
        }
        return folders.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Relabels and removes as <see cref="PlanSources"/> says; the
    /// caller has the repository alone. Returns the snapshots removed.</summary>
    /// <param name="acting">Called only when there is something to change,
    /// before changing it: the backup then takes the repository alone. Its
    /// result is disposed of afterwards; null skips the change for now.</param>
    private async Task<int> ReconcileSourcesAsync(string restic, string repoId, ResticRepository repository, Backup backup,
        Destination destination, string storageName, CancellationToken ct, Action<string>? lineSink,
        Func<Task<IDisposable?>>? acting = null)
    {
        var key = repoId + "|" + backup.Id;
        var fingerprint = SourcesFingerprint(backup);
        if (backup.SourcePaths.Count == 0 || MaintenanceRecords.SourcesReconciled(key, fingerprint, ct)) return 0;
        var planPrefix = MakePlanId(backup, backup.SourcePaths[0], destination, storageName)[..^8];
        List<SourceLabel>? labels = null;
        var list = new ResticCommand(restic, repository, ["snapshots", "--json", "--no-lock"], ["--tag", "created-by:" + InstanceTag]) { MaximumLine = 64 << 20 };
        var listed = await RunResticAsync(repoId, list, lineSink, ct, onLine: line =>
        {
            if (!line.StandardError && line.Json.ValueKind == JsonValueKind.Array) labels = SourceLabels(line.Json, planPrefix);
        }, gated: false).ConfigureAwait(false);
        if (listed.Cancelled) throw new OperationCanceledException(ct);
        if (!listed.Succeeded || labels is null)
            throw ResticFailure("The backup engine could not list this backup's snapshots to match them to its folders.", listed);
        var plan = PlanSources(labels, backup, destination, storageName);
        // Nothing to change (as after most changes of the list, or a first
        // backup): the repository is not taken alone (E64).
        IDisposable? turn = null;
        if ((plan.Relabel.Count > 0 || plan.Remove.Count > 0) && acting is not null && (turn = await acting().ConfigureAwait(false)) is null) return 0;
        using var held = turn;
        foreach (var (from, to) in plan.Relabel)
        {
            Announce($"[backspace] The folder {from.Path} is in this backup as {backup.SourcePaths.First(s => MakePlanId(backup, s, destination, storageName) == to)}: its {from.SnapshotIds.Count} earlier backups are kept with it.", lineSink);
            foreach (var batch in from.SnapshotIds.Chunk(100))
            {
                var tag = await RunResticAsync(repoId, new ResticCommand(restic, repository,
                    ["tag", "--add", "plan:" + to, "--remove", "plan:" + from.PlanId, .. batch]) { OutputToTranscript = true }, lineSink, ct).ConfigureAwait(false);
                if (tag.Cancelled) throw new OperationCanceledException(ct);
                if (!tag.Succeeded) throw ResticFailure("The backup engine could not move the earlier backups of " + from.Path + ".", tag);
            }
        }
        var removed = 0;
        foreach (var gone in plan.Remove)
        {
            Announce($"[backspace] {gone.Path ?? "A folder"} is no longer in this backup: removing its {gone.SnapshotIds.Count} backups here.", lineSink);
            foreach (var batch in gone.SnapshotIds.Chunk(100))
            {
                var forget = await RunResticAsync(repoId, new ResticCommand(restic, repository, ["forget", .. batch]) { OutputToTranscript = true },
                    lineSink, ct).ConfigureAwait(false);
                if (forget.Cancelled) throw new OperationCanceledException(ct);
                if (!forget.Succeeded) throw ResticFailure("The backup engine could not remove the backups of " + gone.Path + ".", forget);
                removed += batch.Length;
            }
        }
        MaintenanceRecords.SourcesReconcile(key, fingerprint, ct);
        return removed;
    }
}
