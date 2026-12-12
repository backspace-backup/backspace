using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Backspace.Services;

/// <summary>Where a backup gets a shadow copy made for it and the backups
/// that start with it (U382). On Windows, the background service gives one to
/// each of its backups (<c>SharedShadowCopies</c>); without the service each
/// backup has restic make its own (<c>--use-fs-snapshot</c>).</summary>
internal interface ISharedShadowCopies
{
    /// <summary>Throws <see cref="System.IO.IOException"/> when none could be
    /// made; the backup then has restic make its own.</summary>
    Task<SharedShadowCopy> OpenAsync(string sourcePath, CancellationToken ct);
}

/// <summary>A shadow copy a backup reads from, kept until disposed.</summary>
internal sealed class SharedShadowCopy(IReadOnlyList<(string Source, string Target)> maps, DateTime madeUtc, bool shared, IDisposable? hold) : IDisposable
{
    private IDisposable? _hold = hold;

    /// <summary>Each source folder and where it is in the shadow copy.</summary>
    internal IReadOnlyList<(string Source, string Target)> Maps { get; } = maps;
    internal DateTime MadeUtc { get; } = madeUtc;
    /// <summary>Made for an earlier backup that started with this one.</summary>
    internal bool Shared { get; } = shared;

    /// <summary>restic's options: the files read from the shadow copy under
    /// their own paths (restic patch 0005), and the snapshot dated when the
    /// shadow copy was made, which is when its files were as saved.</summary>
    internal IEnumerable<string> Flags
    {
        get
        {
            foreach (var (source, target) in Maps)
            {
                yield return "--snapshot-map";
                yield return Platform.Unix.UnixFileSnapshots.Escape(source) + "=" + Platform.Unix.UnixFileSnapshots.Escape(target);
            }
            yield return "--time";
            yield return MadeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>The line the run's log shows.</summary>
    internal string Describe(string sourcePath)
    {
        var drive = System.IO.Path.GetPathRoot(sourcePath)?.TrimEnd('\\') ?? sourcePath;
        var at = MadeUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        return Shared
            ? $"[setup] Shadow copy of {drive} made at {at} for a backup that started just before this one: this one reads it too, so Windows makes no other."
            : $"[setup] Shadow copy of {drive} made at {at}; backups starting in the next {SharingWindowText} read it too.";
    }

    /// <summary>How long after it is made a shadow copy serves backups that start.</summary>
    internal static TimeSpan SharingWindow = TimeSpan.FromMinutes(5);
    internal static string SharingWindowText => SharingWindow.TotalMinutes.ToString("0", CultureInfo.InvariantCulture) + " minutes";

    public void Dispose() => Interlocked.Exchange(ref _hold, null)?.Dispose();
}
