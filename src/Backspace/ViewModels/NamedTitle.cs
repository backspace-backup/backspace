using System;
using Backspace.Localization;

namespace Backspace.ViewModels;

/// <summary>A window's heading with the backup's name in a pill (U437), as in
/// "Edit [local_c]": the text before and after the name, which each language
/// places where it wants. A plain heading has no name.</summary>
public sealed record NamedTitle(string Before, string Name = "", string After = "")
{
    /// <param name="key">A text with the name's place as {0}, without quotes.</param>
    internal static NamedTitle For(string key, string name)
    {
        var text = Tr.Get(key);
        var at = text.IndexOf("{0}", StringComparison.Ordinal);
        return at < 0 ? new(text, name) : new(text[..at].Trim(), name, text[(at + 3)..].Trim());
    }

    public bool HasBefore => Before.Length > 0;
    public bool HasName => Name.Length > 0;
    public bool HasAfter => After.Length > 0;
    /// <summary>As read aloud.</summary>
    public string Text => string.Join(" ", new[] { Before, Name, After }).Trim();
    public override string ToString() => Text;
}
