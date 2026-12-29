using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>Bounded, read-only activity of the background service, on every
/// system: the Windows service's workers and the macOS and Linux service host
/// (U332) write it; desktop requests cannot supply progress, file paths or
/// execution arguments.</summary>
internal static partial class ServiceActivity
{
    // Several runs at once (U156), each with its transcript tail.
    internal const int MaximumBytes = 2 * 1024 * 1024;
    internal sealed record Source(string Path, double Percent, bool Running, string Detail, string Phase);
    internal sealed record Destination(string Name, double Percent);
    internal sealed record Progress(string BackupId, double Percent, string Queued,
        Source[] Sources, Destination[] Destinations, RunRecord? Result = null, string TranscriptTail = "", string? LogRunId = null, long TranscriptEnd = 0,
        double QueuedSeconds = 0, string Activity = "", string ActivityStep = "", string ActivityWhere = "", double ActivityPercent = -1,
        string? Whole = null);
    internal const int TranscriptCharacters = 32768;
    internal sealed record Snapshot(int Version, string? RunId, string State, string? BackupId,
        string? Operation, DateTime? StartedUtc, Progress? Progress, string? Error = null, Snapshot[]? Runs = null, long Sequence = 0,
        long StateSequence = 0);

    /// <summary>Ended a moment ago: its last lines still come with it, for a
    /// command line waiting for them (U463).</summary>
    internal static bool JustEnded(RunRecord? result) => result?.EndedUtc is { } ended && DateTime.UtcNow - ended < TailKeptFor;
    internal static TimeSpan TailKeptFor = TimeSpan.FromMinutes(1);

    /// <summary>The run of one backup in an activity report: the service runs
    /// several at once (U156). <see cref="Snapshot.Runs"/> lists each one
    /// running and the last one finished for each backup; the report itself
    /// is the run started last. Without one for this backup, the report
    /// itself, so a card can tell its own run has gone.</summary>
    internal static Snapshot? ForBackup(Snapshot? activity, string backupId)
    {
        if (activity?.Runs is not { Length: > 0 } runs) return activity;
        return runs.Where(r => r.BackupId == backupId)
            .OrderByDescending(r => ServiceRunPhases.MayBeGoing(r.State))
            .ThenByDescending(r => r.StartedUtc).FirstOrDefault() ?? activity;
    }

    /// <summary>The backups with a run going or waiting its turn in the report.</summary>
    internal static IEnumerable<string> RunningBackups(Snapshot? activity)
        => activity is null ? [] : (activity.Runs ?? [activity])
            .Where(r => r.BackupId is not null && ServiceRunPhases.IsGoing(r.State)).Select(r => r.BackupId!);

    /// <summary>True while any run of the report is going.</summary>
    internal static bool AnyRunning(Snapshot? activity) => activity is not null
        && (ServiceRunPhases.IsGoing(activity.State) || activity.Runs?.Any(r => ServiceRunPhases.IsGoing(r.State)) == true);

    internal static Progress Capture(string backupId, BackupProgressService progress, string queued, RunRecord? result = null)
    {
        var current = progress.Snapshot(backupId);
        return new(backupId, current?.OverallPercent ?? 0, queued,
            current?.Sources.Values.Select(s => new Source(s.SourcePath, s.PercentComplete, s.IsRunning, s.Detail, s.Phase)).ToArray() ?? [],
            current?.Destinations.Values.Select(d => new Destination(d.Name, d.PercentComplete)).ToArray() ?? [],
            result is null ? null : Metadata(result), Activity: current?.Activity ?? "",
            ActivityStep: current?.ActivityStep ?? "", ActivityWhere: current?.ActivityWhere ?? "", ActivityPercent: current?.ActivityPercent ?? -1, Whole: current?.Whole ?? "");
    }

    /// <summary>A result without its log paths, as the desktop accepts it.</summary>
    internal static RunRecord Metadata(RunRecord result)
    {
        var copy = JsonSerializer.Deserialize<RunRecord>(JsonSerializer.SerializeToUtf8Bytes(result, ServiceJson.Strict), ServiceJson.Strict)!;
        copy.LogPath = "";
        foreach (var cell in copy.Cells) cell.LogPath = "";
        return copy;
    }

    internal static byte[] Encode<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, ServiceJson.Strict);
        if (bytes.Length > MaximumBytes) throw new InvalidDataException("Background activity is too large to display.");
        return bytes;
    }

    internal static Progress ParseProgress(byte[] bytes, string backupId)
    {
        if (bytes.Length > MaximumBytes) throw new InvalidDataException();
        var progress = JsonSerializer.Deserialize<Progress>(bytes, ServiceJson.Tolerant) ?? throw new InvalidDataException();
        Validate(progress, backupId);
        return progress;
    }

    private static void Validate(Progress p, string backupId)
    {
        if (p.BackupId != backupId || !Percent(p.Percent) || p.Queued is null || p.Queued.Length > 4096
            || !double.IsFinite(p.QueuedSeconds) || p.QueuedSeconds < 0
            || p.Activity is null || p.Activity.Length > 4096 || p.ActivityStep is null || p.ActivityStep.Length > 4096
            || p.ActivityWhere is null || p.ActivityWhere.Length > 4096 || !(p.ActivityPercent == -1 || Percent(p.ActivityPercent))
            || p.Whole is { Length: > 4096 }
            || p.TranscriptTail is null || p.TranscriptTail.Length > TranscriptCharacters
            || p.TranscriptEnd < (p.TranscriptTail?.Length ?? 0)
            || (p.LogRunId is not null && !Guid.TryParseExact(p.LogRunId, "N", out _))
            || p.Sources is null || p.Destinations is null || p.Sources.Length > 4096 || p.Destinations.Length > 4096
            || p.Sources.Any(s => s is null || string.IsNullOrEmpty(s.Path) || !Percent(s.Percent) || s.Detail is null || s.Phase is null)
            || p.Destinations.Any(d => d is null || string.IsNullOrEmpty(d.Name) || !Percent(d.Percent))
            || p.Sources.Select(s => s.Path).Distinct(PathComparer).Count() != p.Sources.Length
            || p.Destinations.Select(s => s.Name).Distinct(PathComparer).Count() != p.Destinations.Length
            || (p.Result is { } r && (r.BackupId != backupId || !Guid.TryParseExact(r.Id, "N", out _)
                || r.EndedUtc is null || r.EndedUtc < r.StartedUtc || r.LogPath != ""
                || r.Status is BackupRunStatus.NeverRun or BackupRunStatus.Running
                || r.Cells is null || r.Cells.Any(c => c is null || c.LogPath != ""))))
            throw new InvalidDataException("The background activity response is inconsistent.");
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static bool Percent(double value) => double.IsFinite(value) && value is >= 0 and <= 100;

    internal static Snapshot Parse(byte[] bytes)
    {
        if (bytes.Length > MaximumBytes) throw new InvalidDataException();
        var value = JsonSerializer.Deserialize<Snapshot>(bytes, ServiceJson.Tolerant) ?? throw new InvalidDataException();
        Check(value);
        if (value.Runs is { } runs)
        {
            if (runs.Length > 256) throw new InvalidDataException("The background service could not report its activity.");
            foreach (var run in runs)
            {
                if (run is null || run.Runs is not null) throw new InvalidDataException("The background service could not report its activity.");
                Check(run);
            }
        }
        return value;
    }

    private static void Check(Snapshot value)
    {
        if (value.Version != 1 || value.Error is not null
            || ServiceRunPhases.Parse(value.State) is null
            || (value.RunId is not null && !Guid.TryParseExact(value.RunId, "N", out _))
            || (value.BackupId is not null && (value.RunId is null || value.StartedUtc is null || string.IsNullOrWhiteSpace(value.BackupId)
                || value.Operation is not ("backup" or "check" or "prune"))))
            throw new InvalidDataException("The background service could not report its activity.");
        if (value.Progress is not null) Validate(value.Progress, value.BackupId ?? "");
    }
}
