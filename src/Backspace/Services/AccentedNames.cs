using System;
using System.IO;
using System.Linq;
using System.Text;

namespace Backspace.Services;

/// <summary>"é" is written as one character (Windows, Linux, most programs) or
/// as "e" and its accent (Finder and many Mac programs, in the paths they ask
/// for). macOS takes the two for the same name; Backspace compared them letter
/// by letter, so a file listed in a mounted snapshot could not be opened
/// (review, 29 December 2026, U463). Only asked when the exact name isn't there.</summary>
internal static class AccentedNames
{
    /// <summary>The system takes both ways for the same name. Set by tests.</summary>
    internal static bool Joined = OperatingSystem.IsMacOS();

    /// <summary>The name may be written another way.</summary>
    internal static bool MayDiffer(string name) => Joined && !Ascii.IsValid(name);

    internal static bool Same(string a, string b) => MayDiffer(b) && string.Equals(OneWay(a), OneWay(b), StringComparison.OrdinalIgnoreCase);

    internal static string OneWay(string name)
    {
        try { return name.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return name; } // Not valid text: only itself.
    }

    /// <summary>A path as its folders list it, which is how the backup holds it.</summary>
    internal static string AsListed(string path)
    {
        if (!MayDiffer(path) || !Path.IsPathFullyQualified(path)) return path;
        try
        {
            var root = Path.GetPathRoot(path)!;
            var at = root;
            foreach (var name in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                if (MayDiffer(name))
                {
                    var listed = new DirectoryInfo(at).EnumerateFileSystemInfos().Select(e => e.Name).Where(n => Same(n, name)).ToList();
                    at = Path.Combine(at, listed.Contains(name) ? name : listed.FirstOrDefault() ?? name);
                }
                else at = Path.Combine(at, name);
            }
            return at;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return path; }
    }
}
