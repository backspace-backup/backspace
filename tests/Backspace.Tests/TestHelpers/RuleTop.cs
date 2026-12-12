using Backspace.Services;

namespace Backspace.Tests.TestHelpers;

/// <summary>A backed-up folder as the start of a restic rule: <c>?:/Users/me/x</c>
/// on Windows (any drive), the full path on Linux and macOS, with glob
/// characters in the names escaped.</summary>
internal static class RuleTop
{
    public static string Of(string folder)
    {
        var path = folder.Replace('\\', '/').TrimEnd('/');
        if (path.Length >= 2 && path[1] == ':' && char.IsLetter(path[0]))
            return "?:" + FilterTranslator.EscapeNames(path[2..]);
        if (path.StartsWith("//", System.StringComparison.Ordinal))
            return "//" + FilterTranslator.EscapeNames(path[2..]);
        return FilterTranslator.EscapeNames(path);
    }
}
