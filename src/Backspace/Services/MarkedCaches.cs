using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Backspace.Services;

/// <summary>
/// Folders the app that made them marked as caches, with a file
/// <c>CACHEDIR.TAG</c> starting with a standard signature
/// (https://bford.info/cachedir/). restic's <see cref="Flag"/> leaves out all
/// they hold but that file. It is no exclusion rule: a <c>!</c> exception
/// can't bring one back. It follows the App caches and temporary files box
/// (U468, owner 1 January 2027: "If ticked, we pass the flag (and whenever you
/// compute sizes, you make sure to follow the same behavior since it is not an
/// exclusion rule!), if not, we don't pass the flag").
///
/// <para>Everything that lists or measures a backup's folders asks here, so no
/// figure counts what restic never reads. With or without the box, restic also
/// leaves out its own cache, whole.</para>
/// </summary>
internal sealed class MarkedCaches
{
    internal const string Flag = "--exclude-caches";

    /// <summary>Names the special rule where Left out names a rule. Starts
    /// with #, so it can never be one of the person's own rules.</summary>
    internal const string Rule = "# CACHEDIR.TAG";
    /// <summary>The same for restic's own cache.</summary>
    internal const string ResticRule = "# restic";

    private readonly bool _leftOut;
    private readonly string _resticCache;

    private MarkedCaches(bool leftOut)
    {
        _leftOut = leftOut;
        _resticCache = Path.TrimEndingDirectorySeparator(LeftBehind.ResticCache);
    }

    /// <summary>What applies with this Filters text.</summary>
    internal static MarkedCaches For(string? filters) => new(AreLeftOut(filters));

    /// <summary>Whether a backup with this Filters text leaves marked folders
    /// out: App caches and temporary files is ticked.</summary>
    internal static bool AreLeftOut(string? filters) => RecommendedFilters.ReadChoice(filters)?.CachesAndJunk == true;

    /// <summary>Why restic leaves out what <paramref name="folder"/> holds
    /// (<see cref="Rule"/> or <see cref="ResticRule"/>), or null when it goes
    /// into it. The mark is looked for among the entries already listed, so an
    /// ordinary folder costs no extra call to the file system.</summary>
    internal string? Of(string folder, IReadOnlyList<TreeWalk.Entry> entries)
    {
        if (string.Equals(folder, _resticCache, DownloadsRelocation.PathComparison)) return ResticRule;
        if (!_leftOut) return null;
        foreach (var entry in entries)
            // One kept only in the cloud is not read: that would download it.
            if (!entry.IsDirectory && entry.FullPath.EndsWith(BackupVerifier.CacheTagName, DownloadsRelocation.PathComparison)
                && string.Equals(Path.GetFileName(entry.FullPath), BackupVerifier.CacheTagName, DownloadsRelocation.PathComparison)
                && !TreeWalk.IsCloudOnly(entry.Attributes))
                return BackupVerifier.IsTaggedCache(folder) ? Rule : null;
        return null;
    }

    /// <summary>The one entry of a marked folder restic still backs up: the
    /// mark, named in capitals exactly.</summary>
    internal static bool Keeps(string rule, TreeWalk.Entry entry)
        => rule == Rule && string.Equals(Path.GetFileName(entry.FullPath), BackupVerifier.CacheTagName, StringComparison.Ordinal);
}
