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
/// 28 December 2026, U463). What restic and Backspace store in the folder of
/// each of the backup's destinations is left out, by options of its own beside
/// the exclude file, which stays as written (U151). restic reads them before
/// the file: an exception there that names the storage still decides. Never
/// the folder as a whole: the person's own files beside the storage (photos
/// in the same folder, or the whole drive given as the destination) are
/// backed up like any others. Only its own: another backup's storage is
/// backed up too, for a copy of it elsewhere.
/// </summary>
internal static class OwnStorage
{
    /// <summary>restic's options that leave out this backup's own storage; none
    /// nearly always. No `$` is doubled: only a file's rules are expanded.</summary>
    internal static IEnumerable<string> Arguments(Backup backup, Destination? running)
        => Rules(backup.SourcePaths, Destinations(backup.Targets, running).Concat(WhereItIsNow(running)))
            .SelectMany(rule => AccentedNames.OtherWays(rule).Prepend(rule))
            .SelectMany(rule => new[] { FilterTranslator.IgnoresCase ? "--iexclude" : "--exclude", rule.Replace("$$", "$") });

    /// <summary>What the backup leaves out of <paramref name="source"/>, for the
    /// size estimates, the change listing and the restore checks: the rules for
    /// its own storage, when there are any, then its Filters text as that source
    /// has it (<see cref="PickerExclusions.For"/>).</summary>
    internal static string Filters(Backup backup, string source, Destination? running = null)
        => With(PickerExclusions.For(backup.FiltersText, source), backup.SourcePaths, backup.Targets, running);

    internal static string With(string? filters, IEnumerable<string> sources, IEnumerable<BackupTarget> targets, Destination? running = null)
        => Rules(sources, Destinations(targets, running)) is { Count: > 0 } rules
            ? string.Join("\n", rules) + "\n" + filters : filters ?? "";

    /// <summary>The storage folders of this backup that lie in one of its folders, or are one.</summary>
    internal static IReadOnlyList<string> Folders(Backup backup, Destination? running = null)
        => Inside(backup.SourcePaths, Destinations(backup.Targets, running).Concat(WhereItIsNow(running))).ToList();

    /// <summary>The destination being written to, at the letter or folder its
    /// drive has now: found by its name, that may not be the one saved. Only
    /// when a backup runs; its drive is looked at then anyway.</summary>
    private static IEnumerable<Destination> WhereItIsNow(Destination? running)
    {
        if (running is not { IsLocalLike: true }) yield break;
        string now;
        try { now = ResticUriResolver.LocalFolder(running); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { yield break; }
        if (now != running.PathOrSubpath) yield return new Destination { Id = running.Id, Kind = running.Kind, PathOrSubpath = now };
    }

    private static List<string> Rules(IEnumerable<string> sources, IEnumerable<Destination> destinations)
        => Inside(sources, destinations).Select(Base).OfType<string>().SelectMany(folder => Stored.Select(item => folder + item))
            .Distinct(StringComparer.Ordinal).ToList();

    /// <summary>restic's repository files (every one but config is named by
    /// 64 hexadecimal digits, the packs in folders 00 to ff), what a stopped
    /// write left of one (<c>-tmp-</c> after its name), and the settings copy.
    /// By their names, never a folder: Data\01 may hold January's photos.</summary>
    private static readonly string[] Stored =
        ["/config", .. new[] { "data/[0-9a-f][0-9a-f]", "index", "keys", "locks", "snapshots" }.Select(f => "/" + f + "/"
             + string.Concat(Enumerable.Repeat("[0-9a-f]", 16)) + new string('?', 48) + "*"),
         "/" + SettingsRecoveryCopy.FilePattern];

    private static readonly string[] StorageFolders = ["data", "index", "keys", "locks", "snapshots"];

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
            .Where(storage => folders.Any(source => Within(storage, source)))
            .Distinct(DownloadsRelocation.PathComparer);
    }

    /// <summary>Whether a backup of <paramref name="source"/> meets what is
    /// stored in <paramref name="storage"/>: inside it, the same folder, or
    /// restic's own folders there (D:\Data backed up to D:\).</summary>
    internal static bool Within(string storage, string source)
        => PickerExclusions.IsStrictlyUnder(storage, source)
            || StorageFolders.Any(f => Path.Combine(storage, f) is var own
                && (DownloadsRelocation.PathComparer.Equals(own, Path.TrimEndingDirectorySeparator(source)) || PickerExclusions.IsStrictlyUnder(source, own)))
            || DownloadsRelocation.PathComparer.Equals(Path.TrimEndingDirectorySeparator(storage), Path.TrimEndingDirectorySeparator(source));

    private static string? Full(string path)
    {
        try { return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : null; }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    /// <summary>How the rules name that folder, without a slash at the end. On
    /// a network share, restic reads no rule that starts with <c>//</c>: named
    /// from the computer's name on, which only that share has. A drive as a
    /// whole is <c>D:</c>, or nothing on macOS and Linux.</summary>
    private static string? Base(string folder)
    {
        if (PickerExclusions.Rule(folder) is { } rule) return rule.TrimEnd('/');
        if (folder.StartsWith(@"\\", StringComparison.Ordinal))
            return FilterTranslator.EscapeNames(folder.Replace('\\', '/').Trim('/')).Replace("$", "$$");
        return Path.GetPathRoot(folder) == folder ? folder.TrimEnd('/', '\\').ToUpperInvariant() : null;
    }
}
