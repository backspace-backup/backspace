using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>
/// A backup never backs up its own storage. A destination folder inside one
/// of the backup's folders (a drive backed up to a folder on that drive) made
/// every run read the storage it was writing and store it again, so the
/// storage grew by about its own size each time, without end (review,
/// 28 December 2026, U463). The folder of each of the backup's destinations
/// that lies inside one of its sources is left out, by an option of its own
/// beside the exclude file, which stays as written (U151). restic reads it
/// before the file: an exception there that names the storage still decides. Only its own: another
/// backup's storage is backed up like any other folder, for a copy of it
/// elsewhere.
/// </summary>
internal static class OwnStorage
{
    /// <summary>restic's options that leave out this backup's own storage; none
    /// nearly always. No `$` is doubled: only a file's rules are expanded.</summary>
    internal static IEnumerable<string> Arguments(Backup backup, Destination? running)
        => Rules(backup.SourcePaths, Destinations(backup.Targets, running))
            .SelectMany(rule => new[] { FilterTranslator.IgnoresCase ? "--iexclude" : "--exclude", rule.Replace("$$", "$") });

    /// <summary>What the backup leaves out, for the size estimates, the change
    /// listing and the restore checks: the rules for its own storage, when there
    /// are any, then its Filters text. Never what restic's file holds.</summary>
    internal static string Filters(Backup backup, Destination? running = null)
        => With(backup.FiltersText, backup.SourcePaths, backup.Targets, running);

    internal static string With(string? filters, IEnumerable<string> sources, IEnumerable<BackupTarget> targets, Destination? running = null)
        => Rules(sources, Destinations(targets, running)) is { Count: > 0 } rules
            ? string.Join("\n", rules) + "\n" + filters : filters ?? "";

    /// <summary>The storage folders of this backup that lie in one of its folders.</summary>
    internal static IReadOnlyList<string> Folders(Backup backup, Destination? running = null)
        => Inside(backup.SourcePaths, Destinations(backup.Targets, running)).ToList();

    private static List<string> Rules(IEnumerable<string> sources, IEnumerable<Destination> destinations)
        => Inside(sources, destinations).Select(Rule).OfType<string>().Distinct(StringComparer.Ordinal).ToList();

    private static IEnumerable<Destination> Destinations(IEnumerable<BackupTarget> targets, Destination? running)
    {
        var configured = ServiceLocator.Initialized ? ServiceLocator.Config.Current.Destinations : [];
        foreach (var id in targets.Select(t => t.DestinationId).Distinct(StringComparer.Ordinal))
            if ((running?.Id == id ? running : configured.FirstOrDefault(d => d.Id == id)) is { } destination) yield return destination;
    }

    // From the settings alone, without looking at any drive: the size estimate
    // asks on the window's thread.
    private static IEnumerable<string> Inside(IEnumerable<string> sources, IEnumerable<Destination> destinations)
    {
        var folders = sources.Where(s => !string.IsNullOrWhiteSpace(s)).Select(Full).OfType<string>().ToList();
        return destinations.Where(d => d.IsLocalLike && !string.IsNullOrWhiteSpace(d.PathOrSubpath)).Select(d => Full(d.PathOrSubpath!)).OfType<string>()
            .Where(storage => folders.Any(source => PickerExclusions.IsStrictlyUnder(storage, source)))
            .Distinct(DownloadsRelocation.PathComparer);
    }

    private static string? Full(string path)
    {
        try { return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : null; }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    /// <summary>The rule for exactly that folder. On a network share, restic
    /// reads no rule that starts with <c>//</c>: named from the computer's
    /// name on, which only that share has.</summary>
    private static string? Rule(string folder)
        => PickerExclusions.Rule(folder) ?? (folder.StartsWith(@"\\", StringComparison.Ordinal)
            ? (FilterTranslator.EscapeNames(folder.Replace('\\', '/').Trim('/')) + "/").Replace("$", "$$") : null);
}
