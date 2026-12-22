using System;
using System.IO;

namespace Backspace.Services;

/// <summary>
/// Paths the way a snapshot writes them: forward slashes. On Windows a
/// backslash separates folders. On macOS and Linux it is an ordinary character
/// in a name (systemd names units <c>dev-disk-by\x2duuid.swap</c>): taken for
/// a separator, such a file could be backed up but not restored, and a
/// restore check reported it as lost (U438).
/// </summary>
internal static class SnapshotPaths
{
    /// <summary>A path below a source or a restored folder, from this system.</summary>
    internal static string Slashes(string path)
        => Path.DirectorySeparatorChar == '\\' ? path.Replace('\\', '/') : path;

    /// <summary>A full path from settings. One written on Windows (<c>C:\Users</c>,
    /// <c>\\server\share</c>) keeps its meaning on another system.</summary>
    internal static string FullWithSlashes(string path)
        => Path.DirectorySeparatorChar != '\\' && path.StartsWith('/') ? path : path.Replace('\\', '/');
}
